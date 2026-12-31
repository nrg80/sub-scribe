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
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Qa;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// Resolves an IMDb ID from a TMDB id via the TMDB REST API (user decision 08.09.2026).
/// REQUIRED component (TM-01, 01.10.2026): with no key configured a run does not start
/// at all — both pipelines refuse it up front and name the missing field (TM-03). The
/// reason it is not optional: id resolution is TMDb-authoritative in both directions, so
/// without it an episode id could reach SubDL where a show id belongs.
/// Results are cached per (tmdbId, isSeries, year, season, episode) for the process
/// lifetime (negative results too — avoids hammering TMDB while polling).
/// </summary>
public sealed class TmdbImdbResolver
{
    private readonly HttpClient _http;
    private readonly string? _apiKey;
    private static readonly System.Collections.Generic.Dictionary<(string, bool), string?> _cache = new();

    /// <summary>QA-05: cap for the title search — beyond it the store is emptied, not discarded.</summary>
    private const int CacheCeiling = 20000;

    /// <summary>
    /// TM-16: a TRAILING bracketed year on the title — <c>(2023)</c>, <c>(2019–2023)</c>,
    /// <c>[2023]</c>. It is the spelling in which a file or folder name carries its year
    /// (<c>Sample Film (2023).mkv</c>), and it does NOT belong to the title: TMDb searches it as
    /// "Sample Film" and for "Sample Film (2023)" returns no hit with the year 2023 — measured
    /// 15.11.2026 in the first movie run on jf-test (HTTP 200, no hit, "id test: keeping Jellyfin's
    /// ids").
    /// <para>
    /// Only a TRAILING bracketed year counts. A title that BEGINS with a bracket or carries a bracket
    /// in its middle stays untouched: <c>(Ghost) Riders In the Sky (American
    /// Outlaws_ Live …)</c> is a title, not a year, and must not become "Riders In the Sky".
    /// <c>Blade Runner 2049</c> carries its year without brackets and likewise stays as it is.
    /// </para>
    /// </summary>
    private static readonly Regex TrailingYearPattern = new(
        @"\s*[\(\[]\s*(?:19|20)\d{2}\s*(?:[-\u2013\u2014]\s*(?:19|20)\d{2})?\s*[\)\]]\s*$",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// TM-16: the title TMDb should COMPARE — without a trailing bracketed year.
    /// <para>
    /// This form exists ONLY for the comparison (search query, year match, cache key). The
    /// display name, the file name, the sidecar name and every pack formation still read the raw name
    /// unchanged — nothing is renamed here, only the question to TMDb is asked correctly.
    /// </para>
    /// </summary>
    /// <param name="title">The raw title (e.g. from the item name).</param>
    /// <returns>The title without a trailing bracketed year; unchanged when there is none.</returns>
    public static string ComparisonTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return title ?? string.Empty;
        }

        var trimmed = title.Trim();
        var cleaned = TrailingYearPattern.Replace(trimmed, string.Empty).TrimEnd();

        // A title that consisted ONLY of "(2023)" is not an empty title — then the raw text stays.
        return cleaned.Length == 0 ? trimmed : cleaned;
    }

    /// <summary>
    /// LG-01 (user decision 09.09.2026): per-call trace for TMDB requests — the
    /// pipelines forward these at VERBOSE level (SubDL API calls are Debug, TMDB
    /// is Verbose per user decision). api_key redacted before logging.
    /// </summary>
    public event Action<string>? Trace;

    /// <summary>
    /// RS-04 (user decision 09.09.2026): set when TMDB answers 401 — the API key
    /// is wrong. Reported ONCE via <see cref="AuthError"/> (Normal level); further
    /// calls are suppressed until restart (no pointless retry hammering).
    /// </summary>
    public bool AuthBroken { get; private set; }

    /// <summary>Raised once when TMDB rejects the key (401) — pipelines log it at Error/Normal.</summary>
    public event Action<string>? AuthError;

    /// <summary>
    /// Initializes a new instance of the <see cref="TmdbImdbResolver"/> class.
    /// </summary>
    /// <param name="http">Shared HttpClient.</param>
    /// <param name="apiKey">TMDB API key (v3) or null when not configured.</param>
    public TmdbImdbResolver(HttpClient http, string? apiKey)
    {
        _http = http;
        _apiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
    }

    /// <summary>Gets a value indicating whether a TMDB key is configured at all.</summary>
    public bool IsConfigured => _apiKey != null;

    /// <summary>
    /// TMDB v4 tokens (JWT, start with "eyJ") authenticate via the Authorization: Bearer
    /// header; classic v3 keys go into the api_key query parameter. This helper builds the
    /// request for whichever format is configured (user decision 09.09.2026: the existing
    /// v4 account token from movies2-nfo-generator.py is the source of truth; no extra v3 key).
    /// </summary>
    private HttpRequestMessage BuildTmdbRequest(string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (_apiKey!.StartsWith("eyJ", StringComparison.Ordinal))
        {
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiKey);
        }

        return req;
    }

    private string TmdbUrl(string pathAndQuery)
    {
        // v4 JWT tokens do not work as api_key query parameter — strip it for Bearer auth.
        if (_apiKey!.StartsWith("eyJ", StringComparison.Ordinal))
        {
            return $"https://api.themoviedb.org/3/{pathAndQuery}";
        }

        var sep = pathAndQuery.Contains("?", StringComparison.Ordinal) ? "&" : "?";
        return $"https://api.themoviedb.org/3/{pathAndQuery}{sep}api_key={Uri.EscapeDataString(_apiKey)}";
    }


    /// <summary>Traces one TMDB round-trip with the api_key redacted (TM-02).</summary>
    private void TraceCall(string method, string url, int status)
    {
        var clean = url;
        var keyIdx = clean.IndexOf("api_key=", StringComparison.OrdinalIgnoreCase);
        if (keyIdx >= 0)
        {
            var end = clean.IndexOf('&', keyIdx);
            clean = end < 0 ? clean[..keyIdx] + "api_key=[REDACTED]" : clean[..keyIdx] + "api_key=[REDACTED]" + clean[end..];
        }

        Trace?.Invoke($"TMDb {method} {clean} → {status}");
    }

    /// <summary>Raised when Jellyfin's id and TMDB's id disagree (user wants a report).</summary>
    public event Action<string>? IdMismatch;


    /// <summary>
    /// TM-05 (24.09.2026): resolves a title WITHOUT assuming the media type —
    /// TMDB's own answer decides whether it is a film or a series, and the
    /// season/episode numbers come from the file name. This is the watchdog's
    /// proven approach and the only one that works when an episode sits in a
    /// library typed "movies" (Jellyfin then reports it as a Movie and a
    /// film-only search finds nothing).
    /// </summary>
    /// <param name="title">Title or series name from the file NAME.</param>
    /// <param name="year">Production year or null.</param>
    /// <param name="preferSeries">True when the name carried a series marker.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Ids plus the type TMDB actually returned, or nulls.</returns>
    public Task<(string? Imdb, string? Tmdb, bool Found, bool IsSeries)> ResolveByMultiSearchAsync(string title, int? year, bool preferSeries, CancellationToken ct)
        => ResolveByMultiSearchInternalAsync(title, year, preferSeries, strictYear: false, ct);

    /// <summary>
    /// TM-05 (27.09.2026, user decision "we always test Jellyfin's id against tmdb"): the STRICT
    /// twin of <see cref="ResolveByMultiSearchAsync"/> — it answers only when a hit's OWN
    /// year equals the year asked for. No year match means NOT FOUND, never a fallback to
    /// the most popular hit.
    /// <para>
    /// This is what tests a Jellyfin id against TMDb. The ordinary multi-search falls back
    /// to the first hit, so it cannot tell "TMDb agrees" from "TMDb found something else";
    /// against an item whose metadata pins the wrong title it silently confirms the pinned
    /// id. Measured 27.09.2026: a 110-minute 2026 film sitting in <c>Mayday/S01/</c> carries
    /// tmdb=90 (the 2003 documentary) in its tvshow.nfo, and the pair check passes because
    /// 90 really does resolve to that imdb id — the title and year were never asked. Used
    /// with the year from the FILE NAME it returns the 2026 film instead (tmdb=1137844).
    /// </para>
    /// </summary>
    public Task<(string? Imdb, string? Tmdb, bool Found, bool IsSeries)> ResolveByTitleYearAsync(string title, int? year, bool preferSeries, CancellationToken ct)
        => ResolveByMultiSearchInternalAsync(title, year, preferSeries, strictYear: true, ct);

    private async Task<(string? Imdb, string? Tmdb, bool Found, bool IsSeries)> ResolveByMultiSearchInternalAsync(string title, int? year, bool preferSeries, bool strictYear, CancellationToken ct)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(title) || AuthBroken)
        {
            return (null, null, false, preferSeries);
        }

        // TM-16 (measurement 15.11.2026, first movie run on jf-test): the comparison gets the title
        // WITHOUT a trailing bracketed year. "Sample Film (2023)" + 2023 found nothing, because both
        // the search query and the year match carry the name with the year attached — TMDb
        // carries the movie as "Sample Film". It is stripped ONLY for this question: the item's display
        // name, the file name and every sidecar name stay unchanged.
        var lookupTitle = ComparisonTitle(title);
        if (!string.Equals(lookupTitle, title.Trim(), StringComparison.Ordinal))
        {
            Trace?.Invoke($"[TMDB] title for the compare: \"{title.Trim()}\" → \"{lookupTitle}\" (trailing year marker removed)");
        }

        // Cached like the other lookups: the pipeline's later ladder stage asks
        // the same question when the gate already answered it, and a repeat
        // search must not cost a second API call. The strict twin shares the
        // cache entry (same HTTP call, different pick) but not the answer.
        var cacheKey = ("multi:" + lookupTitle.ToUpperInvariant() + "|" + (year?.ToString(CultureInfo.InvariantCulture) ?? string.Empty) + "|" + (strictYear ? "strict" : "loose"), preferSeries);
        lock (_cache)
        {
            if (TryCache(cacheKey, out var cachedHit))
            {
                // Hit stored as "imdb|tmdb|found|isSeries".
                var parts = cachedHit?.Split('|');
                if (parts is { Length: 4 })
                {
                    return (parts[0].Length > 0 ? parts[0] : null, parts[1].Length > 0 ? parts[1] : null,
                            parts[2] == "1", parts[3] == "1");
                }

                if (cachedHit == null)
                {
                    return (null, null, false, preferSeries);
                }
            }
        }

        string? imdb = null;
        string? tmdb = null;
        bool found = false;
        bool isSeries = preferSeries;

        try
        {
            // TM-05 (27.09.2026): NO year parameter here. Measured against TMDB on
            // 27.09.2026, search/multi IGNORES it completely — `year`, `first_air_date_year`
            // and `primary_release_year` all return the byte-identical list ("The Office"
            // with year=1996 still leads with the 2005 US show). The typed endpoints do
            // honour it (search/tv?first_air_date_year=2001 → exactly the 2001 UK show).
            // So the year is applied HERE, on the results, and the typed search stays the
            // precision tool for a single known type.
            string pathAndQuery = $"search/multi?query={Uri.EscapeDataString(lookupTitle)}";

            string url = TmdbUrl(pathAndQuery);
            using var req = BuildTmdbRequest(url);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            TraceCall("GET", url, (int)resp.StatusCode);
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                HandleAuthFailure();
            }
            else if (resp.IsSuccessStatusCode)
            {
                using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
                {
                    // TM-05: pick the hit whose OWN date agrees with the year we were given
                    // when one does, and fall back to the first film/series hit otherwise.
                    // Taking hits[0] blindly picks by popularity, not identity — "The Office"
                    // resolves to the 2005 US show even when the item is the 2001 UK one.
                    // A year is a Jellyfin value and may be the IMPORT year (TM-07), so a
                    // hit list with no year match is still used — that keeps the old
                    // behaviour for genuinely wrong years.
                    (string? Imdb, string? Tmdb, bool Found, bool IsSeries) first = (null, null, false, preferSeries);
                    (string? Imdb, string? Tmdb, bool Found, bool IsSeries) yearMatch = (null, null, false, preferSeries);
                    foreach (var hit in results.EnumerateArray())
                    {
                        // Only film/series hits carry usable ids; "person" hits are skipped.
                        if (!hit.TryGetProperty("media_type", out var mtEl) || mtEl.ValueKind != JsonValueKind.String)
                        {
                            continue;
                        }

                        var mt = mtEl.GetString();
                        if (mt is not ("movie" or "tv"))
                        {
                            continue;
                        }

                        if (!hit.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number)
                        {
                            continue;
                        }

                        // The date field differs by media type: tv uses first_air_date,
                        // movies release_date. Both are "YYYY-MM-DD".
                        bool hitIsSeries = mt == "tv";
                        int? hitYear = null;
                        var dateField = hitIsSeries ? "first_air_date" : "release_date";
                        if (hit.TryGetProperty(dateField, out var dateEl) && dateEl.ValueKind == JsonValueKind.String)
                        {
                            var raw = dateEl.GetString();
                            if (raw is { Length: >= 4 } && int.TryParse(raw.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var hy))
                            {
                                hitYear = hy;
                            }
                        }

                        var candidate = (imdb: (string?)null, tmdb: idEl.GetInt32().ToString(CultureInfo.InvariantCulture),
                                         found: true, isSeries: hitIsSeries);
                        if (!first.Found)
                        {
                            first = candidate;
                        }

                        if (year is int want && hitYear is int got && got == want)
                        {
                            // Exact identity: same title AND same year. This is the hit we
                            // want, so stop looking — it beats every later popularity match.
                            yearMatch = candidate;
                            break;
                        }
                    }

                    var chosen = yearMatch.Found ? yearMatch : first;

                    // TM-05: the strict twin refuses the fallback. Without a hit whose OWN
                    // year matches, the honest answer is "TMDb does not confirm this title at
                    // this year" — NOT the most popular hit of the same name. Returning the
                    // fallback here is what let a wrongly pinned item pass the id test.
                    if (strictYear && !yearMatch.Found)
                    {
                        Trace?.Invoke($"[TMDB] strict title+year test found no hit for \"{lookupTitle}\" ({year?.ToString(CultureInfo.InvariantCulture) ?? "no year"}) — not confirming");
                        chosen = (null, null, false, preferSeries);
                    }

                    if (chosen.Found)
                    {
                        isSeries = chosen.IsSeries;
                        tmdb = chosen.Tmdb;
                        found = true;
                        imdb = await ResolveImdbAsync(tmdb!, isSeries, ct).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Trace?.Invoke($"[TMDB] multi-search failed ({lookupTitle}): {ex.Message}");
        }

        lock (_cache)
        {
            SetCache(cacheKey, $"{(imdb ?? string.Empty)}|{(tmdb ?? string.Empty)}|{(found ? "1" : "0")}|{(isSeries ? "1" : "0")}");
        }

        return (imdb, tmdb, found, isSeries);
    }

    /// <summary>
    /// TM-05 (31.12.2026): all TMDb candidates that match the title AND the requested year.
    /// Used by the runtime-aware id check; the ordinary strict title+year path stops at the first
    /// match, but runtime disambiguation needs the full list.
    /// </summary>
    private async Task<System.Collections.Generic.List<(string? Imdb, string? Tmdb, bool Found, bool IsSeries)>> ResolveTitleYearCandidatesAsync(
        string title, int? year, bool preferSeries, CancellationToken ct)
    {
        var empty = new System.Collections.Generic.List<(string? Imdb, string? Tmdb, bool Found, bool IsSeries)>();
        if (!IsConfigured || string.IsNullOrWhiteSpace(title) || AuthBroken || year is not int wantYear)
        {
            return empty;
        }

        var lookupTitle = ComparisonTitle(title);
        var cacheKey = ("multi-candidates:" + lookupTitle.ToUpperInvariant() + "|" + wantYear.ToString(CultureInfo.InvariantCulture), preferSeries);
        lock (_cache)
        {
            if (TryCache(cacheKey, out var cached) && cached is not null)
            {
                var list = new System.Collections.Generic.List<(string? Imdb, string? Tmdb, bool Found, bool IsSeries)>();
                foreach (var segment in cached.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = segment.Split('|');
                    if (parts.Length >= 3
                        && bool.TryParse(parts[1], out var isSeriesCand)
                        && bool.TryParse(parts[2], out var foundCand))
                    {
                        list.Add((parts.Length >= 4 ? parts[3] : null, parts[0], foundCand, isSeriesCand));
                    }
                }

                if (list.Count > 0 || cached == string.Empty)
                {
                    return list;
                }
            }
        }

        var candidates = new System.Collections.Generic.List<(string? Imdb, string? Tmdb, bool Found, bool IsSeries)>();
        try
        {
            string pathAndQuery = $"search/multi?query={Uri.EscapeDataString(lookupTitle)}";
            string url = TmdbUrl(pathAndQuery);
            using var req = BuildTmdbRequest(url);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            TraceCall("GET", url, (int)resp.StatusCode);
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                HandleAuthFailure();
            }
            else if (resp.IsSuccessStatusCode)
            {
                using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
                {
                    foreach (var hit in results.EnumerateArray())
                    {
                        if (!hit.TryGetProperty("media_type", out var mtEl) || mtEl.ValueKind != JsonValueKind.String)
                        {
                            continue;
                        }

                        var mt = mtEl.GetString();
                        if (mt is not ("movie" or "tv"))
                        {
                            continue;
                        }

                        if (!hit.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number)
                        {
                            continue;
                        }

                        bool hitIsSeries = mt == "tv";
                        int? hitYear = null;
                        var dateField = hitIsSeries ? "first_air_date" : "release_date";
                        if (hit.TryGetProperty(dateField, out var dateEl) && dateEl.ValueKind == JsonValueKind.String)
                        {
                            var raw = dateEl.GetString();
                            if (raw is { Length: >= 4 } && int.TryParse(raw.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var hy))
                            {
                                hitYear = hy;
                            }
                        }

                        if (hitYear is int matchedHy && matchedHy == wantYear)
                        {
                            candidates.Add((null, idEl.GetInt32().ToString(CultureInfo.InvariantCulture), true, hitIsSeries));
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Trace?.Invoke($"[TMDB] candidate search failed ({lookupTitle}): {ex.Message}");
        }

        lock (_cache)
        {
            var cacheValue = candidates.Count == 0
                ? string.Empty
                : string.Join(";", candidates.Select(c =>
                    $"{c.Tmdb}|{c.IsSeries}|{c.Found}|{(c.Imdb ?? string.Empty)}"));
            SetCache(cacheKey, cacheValue);
        }

        return candidates;
    }

    /// <summary>
    /// TM-05 (31.12.2026): the runtime of a TMDb entity in seconds. Films use <c>runtime</c>
    /// (minutes); series use the runtime of the concrete episode when season and episode are known,
    /// otherwise the first value of <c>episode_run_time</c> (minutes) as the episode length.
    /// Null when TMDb has no runtime or the request fails.
    /// </summary>
    private async Task<long?> GetRuntimeSecondsAsync(string tmdbId, bool isSeries, int? season, int? episode, CancellationToken ct)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(tmdbId) || AuthBroken)
        {
            return null;
        }

        bool hasEpisode = isSeries && season.HasValue && episode.HasValue;
        var key = ("runtime:" + tmdbId + (hasEpisode ? $":{season.Value}x{episode.Value}" : string.Empty), isSeries);
        lock (_cache)
        {
            if (TryCache(key, out var cached))
            {
                return cached is null ? null
                    : (long.TryParse(cached, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : null);
            }
        }

        long? runtime = null;
        try
        {
            if (hasEpisode)
            {
                string epUrl = TmdbUrl($"tv/{Uri.EscapeDataString(tmdbId)}/season/{season.Value}/episode/{episode.Value}");
                using var epReq = BuildTmdbRequest(epUrl);
                using var epResp = await _http.SendAsync(epReq, ct).ConfigureAwait(false);
                TraceCall("GET", epUrl, (int)epResp.StatusCode);
                if (epResp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    HandleAuthFailure();
                }
                else if (epResp.IsSuccessStatusCode)
                {
                    using var doc = await JsonDocument.ParseAsync(await epResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                    if (doc.RootElement.TryGetProperty("runtime", out var rtEl) && rtEl.ValueKind == JsonValueKind.Number)
                    {
                        int v = rtEl.GetInt32();
                        if (v > 0)
                        {
                            runtime = v * 60L;
                        }
                    }
                }

                if (runtime.HasValue)
                {
                    lock (_cache)
                    {
                        SetCache(key, runtime.Value.ToString(CultureInfo.InvariantCulture));
                    }

                    return runtime;
                }
            }

            string kind = isSeries ? "tv" : "movie";
            string url = TmdbUrl($"{kind}/{Uri.EscapeDataString(tmdbId)}");
            using var req = BuildTmdbRequest(url);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            TraceCall("GET", url, (int)resp.StatusCode);
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                HandleAuthFailure();
            }
            else if (resp.IsSuccessStatusCode)
            {
                using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                if (isSeries)
                {
                    if (doc.RootElement.TryGetProperty("episode_run_time", out var ert) && ert.ValueKind == JsonValueKind.Array)
                    {
                        var values = new System.Collections.Generic.List<int>();
                        foreach (var el in ert.EnumerateArray())
                        {
                            if (el.ValueKind == JsonValueKind.Number)
                            {
                                int v = el.GetInt32();
                                if (v > 0)
                                {
                                    values.Add(v);
                                }
                            }
                        }

                        if (values.Count > 0)
                        {
                            runtime = (long)values.Average() * 60L;
                        }
                    }
                }
                else
                {
                    if (doc.RootElement.TryGetProperty("runtime", out var rtEl) && rtEl.ValueKind == JsonValueKind.Number)
                    {
                        int v = rtEl.GetInt32();
                        if (v > 0)
                        {
                            runtime = v * 60L;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Trace?.Invoke($"[TMDB] runtime lookup failed ({tmdbId}): {ex.Message}");
        }

        lock (_cache)
        {
            SetCache(key, runtime?.ToString(CultureInfo.InvariantCulture));
        }

        return runtime;
    }

    /// <summary>
    /// Handles the 401 case: report once (Normal level via event) and switch into
    /// AuthBroken mode — every further call short-circuits to null without a request.
    /// </summary>
    private void HandleAuthFailure()
    {
        if (AuthBroken)
        {
            return;
        }

        AuthBroken = true;
        AuthError?.Invoke("TMDb API key rejected (HTTP 401) — TMDB lookups are disabled until the key is fixed in the plugin config. SubDL runs continue without TMDB resolution.");
    }

    /// <summary>
    /// TM-05 (27.09.2026, user decision "we always test Jellyfin's id against tmdb"): tests
    /// Jellyfin's ids against TMDb by TITLE and YEAR, and corrects them only when TMDb
    /// answers with a hit whose own year matches exactly.
    /// <para>
    /// Why a separate step: <see cref="ResolveAndValidateIdsAsync"/> checks that the two ids
    /// belong to the same entity, which is tautological — a wrongly pinned pair passes it
    /// (tmdb 90 ⇄ tt0386950 both describe the same series, so "they agree"). Title and year
    /// were never asked, and that is what lets a 110-minute 2026 film sitting under
    /// <c>Mayday/S01/</c> keep the 2003 documentary's identity through a whole run.
    /// </para>
    /// <para>
    /// Conservative by construction: no exact year match ⇒ Jellyfin's ids are kept
    /// unchanged. The step only ever ADDS a correction, so a missing year or a title TMDb
    /// spells differently costs nothing.
    /// </para>
    /// </summary>
    /// <returns>Ids, the type TMDb reported, and whether a correction was applied.</returns>
    public async Task<(string? Imdb, string? Tmdb, bool IsSeries, bool Corrected)> VerifyIdsAgainstTmdbAsync(
        string? jfImdb, string? jfTmdb, string title, int? year, bool isSeries, long? runtimeSeconds, int sharePercent, int? season = null, int? episode = null, CancellationToken ct = default)
    {
        if (!IsConfigured || AuthBroken)
        {
            return (jfImdb, jfTmdb, isSeries, false);
        }

        // Without a year there is nothing to verify against — the strict test would find
        // no match for every title whose name TMDb carries more than once.
        if (year is not int wantYear || string.IsNullOrWhiteSpace(title))
        {
            return (jfImdb, jfTmdb, isSeries, false);
        }

        // TM-05 (31.12.2026): when no runtime is known on either side, keep the old
        // strict title+year behaviour — nothing to disambiguate, nothing to correct on
        // runtime grounds.
        if (runtimeSeconds is null or <= 0)
        {
            var strict = await ResolveByTitleYearAsync(title, wantYear, isSeries, ct).ConfigureAwait(false);
            if (!strict.Found || string.IsNullOrWhiteSpace(strict.Tmdb))
            {
                Trace?.Invoke($"[TMDB] id test: no exact title+year hit for \"{title}\" ({wantYear}) — keeping Jellyfin's ids");
                return (jfImdb, jfTmdb, isSeries, false);
            }

            var entschiedenOhneLaufzeit = MergeVerifiedIds(jfImdb, jfTmdb, strict.Imdb, strict.Tmdb, strict.IsSeries, isSeries);
            if (!entschiedenOhneLaufzeit.Corrected)
            {
                Trace?.Invoke($"[TMDB] id test: \"{title}\" ({wantYear}) confirms Jellyfin's tmdb {strict.Tmdb}");
                return entschiedenOhneLaufzeit;
            }

            IdMismatch?.Invoke($"ID conflict for \"{title}\" ({wantYear}): Jellyfin says tmdb={jfTmdb ?? "-"} imdb={jfImdb ?? "-"}, TMDb's title+year match says tmdb={strict.Tmdb} imdb={strict.Imdb ?? "-"} — using the TMDb id.");
            if (!string.Equals(strict.Tmdb, jfTmdb, StringComparison.Ordinal)
                && string.IsNullOrWhiteSpace(entschiedenOhneLaufzeit.Imdb)
                && !string.IsNullOrWhiteSpace(jfImdb))
            {
                Trace?.Invoke($"[TMDB] id test: \"{title}\" ({wantYear}) tmdb changed to {strict.Tmdb}, TMDb provides no IMDb id — dropping Jellyfin's imdb {jfImdb}");
            }

            Trace?.Invoke($"[TMDB] id test: \"{title}\" ({wantYear}) → tmdb {entschiedenOhneLaufzeit.Tmdb} imdb {entschiedenOhneLaufzeit.Imdb ?? "-"} (Jellyfin had tmdb {jfTmdb ?? "-"} imdb {jfImdb ?? "-"}) — correcting");
            return entschiedenOhneLaufzeit;
        }

        // Runtime-aware path: collect every title+year candidate and pick the one whose
        // runtime covers the file, using the same window the download QA already uses.
        var candidates = await ResolveTitleYearCandidatesAsync(title, wantYear, isSeries, ct).ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            Trace?.Invoke($"[TMDB] id test: no exact title+year hit for \"{title}\" ({wantYear}) — keeping Jellyfin's ids");
            return (jfImdb, jfTmdb, isSeries, false);
        }

        // Only one candidate and it already matches Jellyfin's id: no detail query is
        // needed (operator instruction: do not pay a runtime lookup for every film).
        if (candidates.Count == 1
            && string.Equals(candidates[0].Tmdb, jfTmdb, StringComparison.Ordinal)
            && candidates[0].IsSeries == isSeries)
        {
            var bestaetigt = candidates[0];
            bestaetigt.Imdb ??= await ResolveImdbAsync(bestaetigt.Tmdb!, bestaetigt.IsSeries, ct).ConfigureAwait(false);
            var entschieden = MergeVerifiedIds(jfImdb, jfTmdb, bestaetigt.Imdb, bestaetigt.Tmdb, bestaetigt.IsSeries, isSeries);
            if (!entschieden.Corrected)
            {
                Trace?.Invoke($"[TMDB] id test: \"{title}\" ({wantYear}) confirms Jellyfin's tmdb {bestaetigt.Tmdb}");
                return entschieden;
            }

            IdMismatch?.Invoke($"ID conflict for \"{title}\" ({wantYear}): Jellyfin says tmdb={jfTmdb ?? "-"} imdb={jfImdb ?? "-"}, TMDb's title+year match says tmdb={bestaetigt.Tmdb} imdb={bestaetigt.Imdb ?? "-"} — using the TMDb id.");
            if (!string.Equals(bestaetigt.Tmdb, jfTmdb, StringComparison.Ordinal)
                && string.IsNullOrWhiteSpace(entschieden.Imdb)
                && !string.IsNullOrWhiteSpace(jfImdb))
            {
                Trace?.Invoke($"[TMDB] id test: \"{title}\" ({wantYear}) tmdb changed to {bestaetigt.Tmdb}, TMDb provides no IMDb id — dropping Jellyfin's imdb {jfImdb}");
            }

            Trace?.Invoke($"[TMDB] id test: \"{title}\" ({wantYear}) → tmdb {entschieden.Tmdb} imdb {entschieden.Imdb ?? "-"} (Jellyfin had tmdb {jfTmdb ?? "-"} imdb {jfImdb ?? "-"}) — correcting");
            return entschieden;
        }

        // Multiple candidates or the current id does not match the first one: fetch the
        // runtimes and decide by coverage.
        var withRuntime = new System.Collections.Generic.List<((string? Imdb, string? Tmdb, bool Found, bool IsSeries) Candidate, long? Runtime)>();
        foreach (var candidate in candidates)
        {
            long? rt = null;
            if (!string.IsNullOrWhiteSpace(candidate.Tmdb))
            {
                rt = await GetRuntimeSecondsAsync(candidate.Tmdb, candidate.IsSeries, season, episode, ct).ConfigureAwait(false);
            }

            withRuntime.Add((candidate, rt));
        }

        long fileRuntime = runtimeSeconds.Value;
        int floor = RuntimeWindow.FloorFor(isSeries);

        // Does the id Jellyfin already carries cover the file runtime? Then nothing changes.
        var currentMatch = withRuntime.FirstOrDefault(x =>
            string.Equals(x.Candidate.Tmdb, jfTmdb, StringComparison.Ordinal)
            && x.Runtime.HasValue
            && RuntimeWindow.Covers(x.Runtime.Value, fileRuntime, floor, sharePercent));
        if (!string.IsNullOrWhiteSpace(currentMatch.Candidate.Tmdb))
        {
            Trace?.Invoke($"[TMDB] id test: \"{title}\" ({wantYear}) file {fileRuntime / 60.0:F1} min — Jellyfin's tmdb {jfTmdb} covers the runtime, no correction");
            return (jfImdb, jfTmdb, isSeries, false);
        }

        // Pick the covering candidate whose runtime is closest to the file runtime.
        // If several are equally close, the earlier hit in the TMDb list wins.
        var covering = withRuntime
            .Where(x =>
                x.Runtime.HasValue
                && RuntimeWindow.Covers(x.Runtime.Value, fileRuntime, RuntimeWindow.FloorFor(x.Candidate.IsSeries), sharePercent))
            .OrderBy(x => Math.Abs(x.Runtime.Value - fileRuntime))
            .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(covering.Candidate.Tmdb))
        {
            var runtimes = string.Join(", ", withRuntime
                .Where(x => x.Runtime.HasValue)
                .Select(x => $"tmdb {x.Candidate.Tmdb}={x.Runtime.Value / 60}m"));
            Trace?.Invoke($"[TMDB] id test: \"{title}\" ({wantYear}) file {fileRuntime / 60.0:F1} min found no covering candidate — {runtimes}");
            return (jfImdb, jfTmdb, isSeries, false);
        }

        var chosen = covering.Candidate;
        chosen.Imdb ??= await ResolveImdbAsync(chosen.Tmdb!, chosen.IsSeries, ct).ConfigureAwait(false);
        var entschiedenLaufzeit = MergeVerifiedIds(jfImdb, jfTmdb, chosen.Imdb, chosen.Tmdb, chosen.IsSeries, isSeries);
        if (!entschiedenLaufzeit.Corrected)
        {
            Trace?.Invoke($"[TMDB] id test: \"{title}\" ({wantYear}) file {fileRuntime / 60.0:F1} min confirms Jellyfin's tmdb {chosen.Tmdb}");
            return entschiedenLaufzeit;
        }

        IdMismatch?.Invoke($"ID conflict for \"{title}\" ({wantYear}): Jellyfin says tmdb={jfTmdb ?? "-"} imdb={jfImdb ?? "-"}, TMDb's runtime match says tmdb={chosen.Tmdb} imdb={chosen.Imdb ?? "-"} — using the TMDb id.");
        if (!string.Equals(chosen.Tmdb, jfTmdb, StringComparison.Ordinal)
            && string.IsNullOrWhiteSpace(entschiedenLaufzeit.Imdb)
            && !string.IsNullOrWhiteSpace(jfImdb))
        {
            Trace?.Invoke($"[TMDB] id test: \"{title}\" ({wantYear}) tmdb changed to {chosen.Tmdb}, TMDb provides no IMDb id — dropping Jellyfin's imdb {jfImdb}");
        }

        Trace?.Invoke($"[TMDB] id test: \"{title}\" ({wantYear}) file {fileRuntime / 60.0:F1} min → tmdb {entschiedenLaufzeit.Tmdb} imdb {entschiedenLaufzeit.Imdb ?? "-"} (Jellyfin had tmdb {jfTmdb ?? "-"} imdb {jfImdb ?? "-"}) — correcting");
        return entschiedenLaufzeit;
    }

    /// <summary>
    /// TM-07: what becomes of Jellyfin's ids and TMDb's counter-answer — as pure arithmetic, so
    /// the rule is testable. Four sentences: (1) TMDb wins on its own id and on the media kind.
    /// (2) **A pair stays a pair when the TMDb id does not change:** if the hit has the same
    /// TMDb id but no IMDb id, Jellyfin's existing IMDb id is kept — nothing is corrected and
    /// nothing is deleted. (3) **A pair is rebuilt when the TMDb id changes:** if the new TMDb hit
    /// carries no IMDb id, Jellyfin's old IMDb id is discarded (otherwise it would stand next to
    /// the wrong TMDb id). (4) `Corrected` means "what comes out differs from what came in" — not
    /// "TMDb had a different id"; before, callers reported a correction where nothing changed.
    /// </summary>
    /// <param name="jfImdb">IMDb id that Jellyfin carries.</param>
    /// <param name="jfTmdb">TMDb id that Jellyfin carries.</param>
    /// <param name="strictImdb">IMDb id of the TMDb hit (may be missing).</param>
    /// <param name="strictTmdb">TMDb id of the hit.</param>
    /// <param name="strictIsSeries">Type that TMDb reports.</param>
    /// <param name="isSeries">Type that was asked with.</param>
    /// <returns>The ids that apply, and whether they differ from the input.</returns>
    public static (string? Imdb, string? Tmdb, bool IsSeries, bool Corrected) MergeVerifiedIds(
        string? jfImdb, string? jfTmdb, string? strictImdb, string? strictTmdb, bool strictIsSeries, bool isSeries)
    {
        bool tmdbChanged = !string.Equals(strictTmdb, jfTmdb, StringComparison.Ordinal);
        bool typeChanged = strictIsSeries != isSeries;

        string? imdb;
        if (!tmdbChanged
            && string.IsNullOrWhiteSpace(strictImdb)
            && !string.IsNullOrWhiteSpace(jfImdb))
        {
            // Same TMDb id, TMDb provides no IMDb id, Jellyfin has one → keep Jellyfin's id.
            imdb = jfImdb;
        }
        else
        {
            imdb = string.IsNullOrWhiteSpace(strictImdb) ? null : strictImdb;
        }

        bool corrected = !string.Equals(imdb, jfImdb, StringComparison.Ordinal)
                         || tmdbChanged
                         || typeChanged;
        return (imdb, strictTmdb, strictIsSeries, corrected);
    }

    /// <summary>
    /// Fetches the IMDb ID for a TMDB movie/tv id. Returns null when no key is
    /// configured, the lookup fails, or TMDB has no IMDB linked.
    /// </summary>
    /// <param name="tmdbId">TMDB movie id or tv id (NOT an episode/season id).</param>
    /// <param name="isSeries">True for tv, false for movie.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>IMDb ID (tt…) or null.</returns>
    public async Task<string?> ResolveImdbAsync(string tmdbId, bool isSeries, CancellationToken ct)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(tmdbId) || AuthBroken)
        {
            return null;
        }

        var key = ("id:" + tmdbId, isSeries);
        lock (_cache)
        {
            if (TryCache(key, out var cached) && !string.IsNullOrWhiteSpace(cached))
            {
                return cached;
            }
        }

        string? imdb = null;
        try
        {
            string kind = isSeries ? "tv" : "movie";
            string url = TmdbUrl($"{kind}/{tmdbId}");
            using var req = BuildTmdbRequest(url);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            TraceCall("GET", url, (int)resp.StatusCode);
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                HandleAuthFailure(); // wrong TMDB key → Normal-level report once
            }
            else if (resp.IsSuccessStatusCode)
            {
                using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("imdb_id", out var el) && el.ValueKind == JsonValueKind.String)
                {
                    string? v = el.GetString();
                    if (!string.IsNullOrWhiteSpace(v))
                    {
                        imdb = v;
                    }
                }
            }

            // TM-05 (24.09.2026): the DETAIL endpoint reports imdb_id as null
            // for series (verified: tv/291084 and tv/95480 both null) while
            // /external_ids returns the real tt… for the same id — so a series
            // never got an IMDb id and every upload was skipped as "no-imdb".
            // Only called when the detail call left it empty (one extra request,
            // cached like the rest).
            if (imdb == null)
            {
                string extUrl = TmdbUrl($"{kind}/{tmdbId}/external_ids");
                using var extReq = BuildTmdbRequest(extUrl);
                using var extResp = await _http.SendAsync(extReq, ct).ConfigureAwait(false);
                TraceCall("GET", extUrl, (int)extResp.StatusCode);
                if (extResp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    HandleAuthFailure();
                }
                else if (extResp.IsSuccessStatusCode)
                {
                    using var extDoc = await JsonDocument.ParseAsync(await extResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                    if (extDoc.RootElement.TryGetProperty("imdb_id", out var extEl) && extEl.ValueKind == JsonValueKind.String)
                    {
                        string? v = extEl.GetString();
                        if (!string.IsNullOrWhiteSpace(v))
                        {
                            imdb = v;
                        }
                    }
                }
            }
        }
        catch (Exception)
        {
            // network/API error → null (caller keeps waiting or skips); cached negative too
        }

        if (!string.IsNullOrWhiteSpace(imdb))
        {
            lock (_cache)
            {
                SetCache(key, imdb);
            }
        }

        return imdb;
    }

    /// <summary>
    /// Last-resort path (user decision 08.09.2026): no IMDB and no TMDB id after the
    /// metadata wait → search TMDB by title (+year), take the best match and resolve
    /// its IMDb ID. Returns null when no key, no result, or no IMDB linked.
    /// </summary>
    /// <param name="title">Movie title or SERIES name (never an episode title).</param>
    /// <param name="year">Release/first-air year for disambiguation or null.</param>
    /// <param name="isSeries">True for tv, false for movie.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>IMDb ID (tt…) or null.</returns>
    /// <summary>(user decision 12.09.2026): IMDb→TMDB backfill. An item with
    /// an IMDb id but no TMDB id gets its TMDB id via /find/{imdb}?external_source=imdb_id
    /// so uploads carry the tmdb_id metadata on SubDL. Cached like the forward lookup;
    /// null on miss/failure (uploads proceed with imdb alone — never blocking).</summary>
    public async Task<string?> ResolveTmdbByImdbAsync(string imdbId, CancellationToken ct)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(imdbId) || AuthBroken)
        {
            return null;
        }

        var key = ("imdb:" + imdbId, true);
        lock (_cache)
        {
            if (TryCache(key, out var cached))
            {
                return cached;
            }
        }

        string? tmdb = null;
        try
        {
            string url = TmdbUrl($"find/{Uri.EscapeDataString(imdbId)}") + "&external_source=imdb_id";
            using var req = BuildTmdbRequest(url);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            TraceCall("GET", url, (int)resp.StatusCode);
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                HandleAuthFailure();
            }
            else if (resp.IsSuccessStatusCode)
            {
                using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                var root = doc.RootElement;
                foreach (var listName in new[] { "movie_results", "tv_results" })
                {
                    if (!root.TryGetProperty(listName, out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
                    {
                        continue;
                    }

                    var first = list[0];
                    if (first.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number)
                    {
                        tmdb = idEl.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture);
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Trace?.Invoke($"[TMDB] find-by-imdb failed ({imdbId}): {ex.Message}");
        }

        lock (_cache)
        {
            SetCache(key, tmdb);
        }

        return tmdb;
    }

    public async Task<(string? Imdb, string? Tmdb)> ResolveImdbByTitleAsync(string title, int? year, bool isSeries, CancellationToken ct)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(title) || AuthBroken)
        {
            return (null, null);
        }

        // TM-16: the same stripping for the typed search — it too asks TMDb for a TITLE,
        // and "Sample Film (2023)" is not one. The display name stays untouched by this.
        var lookupTitle = ComparisonTitle(title);

        var key = ("q:" + lookupTitle.ToUpperInvariant() + "|" + (year?.ToString(CultureInfo.InvariantCulture) ?? string.Empty), isSeries);
        lock (_cache)
        {
            if (TryCache(key, out var cached))
            {
                return (cached, null); // Cache stores the imdb part only (legacy entries)
            }
        }

        string? imdb = null;
        string? tmdb = null;
        try
        {
            string kind = isSeries ? "tv" : "movie";
            string yearParam = isSeries ? "first_air_date_year" : "year";
            string pathAndQuery = $"search/{kind}?query={Uri.EscapeDataString(lookupTitle)}";
            if (year is int y)
            {
                pathAndQuery += $"&{yearParam}={y}";
            }

            // TM-07 (27.09.2026): the year is a JELLYFIN value and it is often the
            // IMPORT year, not the production year — measured 27.09.2026 on the test
            // library: Reacher carried ProductionYear 2025 (the show started 2022),
            // Three such titles (started 2015, 2022, 2026). A
            // series search with such a year returns 0 hits, while the identical
            // query WITHOUT the year finds them immediately. The film-only branch
            // below repeats the query the same way and takes the first hit when a
            // year-filtered search came back empty.

            string url = TmdbUrl(pathAndQuery);
            using var req = BuildTmdbRequest(url);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            TraceCall("GET", url, (int)resp.StatusCode);
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                HandleAuthFailure(); // wrong TMDB key → Normal-level report once
                imdb = null;
            }
            else if (resp.IsSuccessStatusCode)
            {
                using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                var hits = ReadTitleSearchHits(doc);
                if (hits.Count == 0 && year is not null)
                {
                    // TM-07: the year came from Jellyfin and may be the import year
                    // (see the note above) — the same query WITHOUT it is the retry
                    // that recovers such a title. One extra call, only on a miss.
                    string retryUrl = TmdbUrl($"search/{kind}?query={Uri.EscapeDataString(lookupTitle)}");
                    using var retryReq = BuildTmdbRequest(retryUrl);
                    using var retryResp = await _http.SendAsync(retryReq, ct).ConfigureAwait(false);
                    TraceCall("GET", retryUrl, (int)retryResp.StatusCode);
                    if (retryResp.IsSuccessStatusCode)
                    {
                        using var retryDoc = await JsonDocument.ParseAsync(await retryResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                        hits = ReadTitleSearchHits(retryDoc);
                        if (hits.Count > 0)
                        {
                            // The year was wrong; the title alone was enough. The RETRY stays
                            // (TM-07); the counter that used to report it here was withdrawn
                            // (operator order 08.10.2026), so nothing is raised — the log line
                            // below the search is what names the recovery now.
                        }
                    }
                }

                if (hits.Count > 0)
                {
                    // Keep BOTH ids — the search-hit's TMDB id AND its IMDb
                    tmdb = hits[0];
                    imdb = await ResolveImdbAsync(tmdb, isSeries, ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception)
        {
            // search/parse error → null; cached negative
        }

        lock (_cache)
        {
            SetCache(key, imdb);
        }

        return (imdb, tmdb); // Both ids (tmdb may be null on resolve miss)
    }

    /// <summary>
    /// Reads the numeric tmdb ids out of a title-search response (TM-07).
    /// </summary>
    /// <param name="doc">The parsed search payload.</param>
    /// <returns>Ids in response order; empty when the payload carries none.</returns>
    private static System.Collections.Generic.List<string> ReadTitleSearchHits(JsonDocument doc)
    {
        var ids = new System.Collections.Generic.List<string>();
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
        {
            return ids;
        }

        foreach (var hit in results.EnumerateArray())
        {
            if (hit.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number)
            {
                ids.Add(idEl.GetInt32().ToString(CultureInfo.InvariantCulture));
            }
        }

        return ids;
    }

    /// <summary>
    /// TM-24 (11.10.2026, operator decision): resolves a SERIES from its title plus the season and
    /// episode its file name states — by asking the episode itself instead of trusting a title hit.
    /// </summary>
    /// <remarks>
    /// Why: 61 of 70 series NAMES carry no year (measured on 1224 names from SubDL's latest list), so
    /// the strict title+year test, which needs a year, can never run for them, and the loose path then
    /// falls back to TMDb's FIRST hit — right only 4 times out of 14 measured. The episode is the better
    /// witness: a show either has that episode or it does not. No candidate with the episode means no
    /// resolution — never a guess.
    /// </remarks>
    /// <param name="title">Series name as parsed from the file name.</param>
    /// <param name="season">Season number from the file name.</param>
    /// <param name="episode">Episode number from the file name.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="maxCandidates">How many search hits to test; each test is one call.</param>
    /// <returns>Ids of the first candidate that really has that episode, or nulls.</returns>
    public async Task<(string? Imdb, string? Tmdb)> ResolveSeriesByEpisodeAsync(
        string title, int season, int episode, CancellationToken ct, int maxCandidates = 5)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(title) || AuthBroken || season <= 0 || episode <= 0)
        {
            return (null, null);
        }

        try
        {
            string searchUrl = TmdbUrl($"search/tv?query={Uri.EscapeDataString(title)}");
            System.Collections.Generic.List<string> candidates;
            using (var searchReq = BuildTmdbRequest(searchUrl))
            using (var searchResp = await _http.SendAsync(searchReq, ct).ConfigureAwait(false))
            {
                TraceCall("GET", searchUrl, (int)searchResp.StatusCode);
                if (searchResp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    HandleAuthFailure();
                    return (null, null);
                }

                if (!searchResp.IsSuccessStatusCode)
                {
                    return (null, null);
                }

                using var doc = await JsonDocument.ParseAsync(await searchResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                candidates = ReadTitleSearchHits(doc);
            }

            int tested = 0;
            foreach (string candidateShow in candidates)
            {
                if (tested >= maxCandidates)
                {
                    break;
                }

                tested++;
                string url = TmdbUrl($"tv/{candidateShow}/season/{season}/episode/{episode}");
                using var req = BuildTmdbRequest(url);
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                TraceCall("GET", url, (int)resp.StatusCode);
                if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    HandleAuthFailure();
                    return (null, null);
                }

                if (!resp.IsSuccessStatusCode)
                {
                    continue;
                }

                using var epDoc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                if (!epDoc.RootElement.TryGetProperty("id", out var epId) || epId.ValueKind != JsonValueKind.Number)
                {
                    continue;
                }

                string? imdb = await ResolveImdbAsync(candidateShow, true, ct).ConfigureAwait(false);
                Trace?.Invoke($"[TMDB] series by episode: \"{title}\" S{season:00}E{episode:00} confirmed on show {candidateShow} (candidate {tested})");
                return (imdb, candidateShow);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Trace?.Invoke($"[TMDB] series by episode failed for \"{title}\": {ex.Message}");
        }

        return (null, null);
    }

    /// <summary>
    /// UP-15 (24.09.2026): what is this IMDb id — an episode or the show itself?
    /// TMDB's /find answers tv_episode_results for an episode (its "show_id" IS the
    /// series TMDB id) and tv_results for the show. Verified live: tt38949652 →
    /// episode S1E10 of show 291084 (Best Medicine), tt21289596 → S3E3 of 95480
    /// (Slow Horses), tt6037988 → the show itself (Last Seen, 258230).
    /// </summary>
    /// <param name="imdbId">IMDb id, episode-level or show-level.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>(seriesTmdbId, isEpisode) or (null,false) when TMDB knows nothing.</returns>
    private async Task<(string? TvId, bool IsEpisode)> FindShowByImdbAsync(string imdbId, CancellationToken ct)
    {
        var key = ("showOf:" + imdbId, false);
        lock (_cache)
        {
            if (TryCache(key, out var cached))
            {
                var parts = cached?.Split('|');
                return parts is { Length: 2 }
                    ? (parts[0].Length > 0 ? parts[0] : null, parts[1] == "1")
                    : (null, false);
            }
        }

        string? tvId = null;
        bool isEpisode = false;
        try
        {
            string url = TmdbUrl($"find/{Uri.EscapeDataString(imdbId)}") + "&external_source=imdb_id";
            using var req = BuildTmdbRequest(url);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            TraceCall("GET", url, (int)resp.StatusCode);
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                HandleAuthFailure();
            }
            else if (resp.IsSuccessStatusCode)
            {
                using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                var root = doc.RootElement;
                if (TryFirstArrayId(root, "tv_episode_results", "show_id", out var showId))
                {
                    tvId = showId;
                    isEpisode = true;
                }
                else if (TryFirstArrayId(root, "tv_results", "id", out var seriesId))
                {
                    tvId = seriesId;
                }
            }
        }
        catch (Exception ex)
        {
            Trace?.Invoke($"[TMDB] find-show failed ({imdbId}): {ex.Message}");
        }

        lock (_cache)
        {
            SetCache(key, $"{(tvId ?? string.Empty)}|{(isEpisode ? "1" : "0")}");
        }

        return (tvId, isEpisode);
    }

    /// <summary>
    /// UP-15 (25.09.2026, user decision): Jellyfin carries an EPISODE TMDB id and the
    /// file name carries season/episode — together they prove which SHOW the file belongs
    /// to. /find cannot walk an episode id up (verified: find?external_source=tmdb_id
    /// returns EMPTY), but the episode id can be CONFIRMED from the other side: search the
    /// title from the FILE NAME, walk to that show's S/E, and accept the show only when the
    /// episode id there equals Jellyfin's id. Measured on the test library: 9/9 exact
    /// matches (Best Medicine S1E1 → 6676484, … S2E1 → 7530224, Last Seen S1E1 → 7321029).
    ///
    /// This closes the gap UP-15 left open: with no IMDb id and only an episode TMDB id,
    /// the 10 affected files had no path to a show id at all.
    ///
    /// SAFETY — this is NEVER a guess. Title search can return several shows ("Last Seen"
    /// also matches "Last Seen On Holiday", "Last Seen Alive"); the episode-id equality
    /// check is the only thing that makes the mapping provable. No confirmed match ⇒
    /// (null, null) ⇒ the item is skipped, exactly like any other unresolvable series.
    /// </summary>
    /// <param name="episodeTmdbId">Jellyfin's TMDB id, known to be an EPISODE id.</param>
    /// <param name="title">Series title taken from the FILE NAME.</param>
    /// <param name="year">First-air year or null.</param>
    /// <param name="season">Season number from the file name.</param>
    /// <param name="episode">Episode number from the file name.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>(showImdb, showTmdb) on a CONFIRMED match, else (null, null).</returns>
    public async Task<(string? Imdb, string? Tmdb)> ResolveShowByEpisodeIdAsync(
        string episodeTmdbId, string title, int? year, int season, int episode, CancellationToken ct)
    {
        if (!IsConfigured || AuthBroken || string.IsNullOrWhiteSpace(episodeTmdbId)
            || string.IsNullOrWhiteSpace(title) || season < 0 || episode < 0)
        {
            return (null, null);
        }

        var cacheKey = ($"showByEp:{episodeTmdbId}|{title.Trim().ToUpperInvariant()}|{season}|{episode}", true);
        lock (_cache)
        {
            if (TryCache(cacheKey, out var cached))
            {
                var p = cached?.Split('|');
                return p is { Length: 2 }
                    ? (p[0].Length > 0 ? p[0] : null, p[1].Length > 0 ? p[1] : null)
                    : (null, null);
            }
        }

        string? showImdb = null;
        string? showTmdb = null;
        try
        {
            var multi = await ResolveByMultiSearchAsync(title, year, true, ct).ConfigureAwait(false);
            if (!multi.Found || string.IsNullOrWhiteSpace(multi.Tmdb))
            {
                return (null, null);
            }

            string candidateShow = multi.Tmdb!;

            // The proof: does THIS show carry an episode with Jellyfin's episode id at
            // the season/episode the file name states?
            string url = TmdbUrl($"tv/{candidateShow}/season/{season}/episode/{episode}");
            using (var req = BuildTmdbRequest(url))
            using (var resp = await _http.SendAsync(req, ct).ConfigureAwait(false))
            {
                TraceCall("GET", url, (int)resp.StatusCode);
                if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    HandleAuthFailure();
                    return (null, null);
                }

                if (resp.IsSuccessStatusCode)
                {
                    using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                    if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number)
                    {
                        string tmdbEpisodeId = idEl.GetInt32().ToString(CultureInfo.InvariantCulture);
                        if (tmdbEpisodeId.Equals(episodeTmdbId, StringComparison.Ordinal))
                        {
                            showTmdb = candidateShow;
                            showImdb = multi.Imdb;

                            // A series' IMDb id: the multi-search hit may carry one, but the
                            // detail endpoint is authoritative for the show (the multi result
                            // for a mis-typed item often has it empty).
                            if (string.IsNullOrWhiteSpace(showImdb))
                            {
                                showImdb = await ResolveImdbAsync(candidateShow, true, ct).ConfigureAwait(false);
                            }

                            IdMismatch?.Invoke(
                                $"Episode id confirmed for \"{title}\": Jellyfin says tmdb={episodeTmdbId} (episode S{season}E{episode}) — using the series-level ids imdb={showImdb ?? "-"}, tmdb={showTmdb} (TMDB wins).");
                            Trace?.Invoke($"[TMDB] episode id {episodeTmdbId} confirmed as S{season}E{episode} of show {candidateShow} — series ids {showImdb ?? "-"}/{showTmdb}");
                        }
                        else
                        {
                            Trace?.Invoke($"[TMDB] episode id {episodeTmdbId} NOT confirmed against show {candidateShow} S{season}E{episode} (found {tmdbEpisodeId}) — refusing the mapping");
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Trace?.Invoke($"[TMDB] show-by-episode-id failed ({episodeTmdbId}): {ex.Message}");
        }

        lock (_cache)
        {
            SetCache(cacheKey, $"{(showImdb ?? string.Empty)}|{(showTmdb ?? string.Empty)}");
        }

        return (showImdb, showTmdb);
    }

    /// <summary>Reads a numeric id out of the first entry of a /find result array.</summary>
    /// <param name="root">Parsed /find response.</param>
    /// <param name="listName">Array name (tv_results, tv_episode_results, …).</param>
    /// <param name="prop">Property holding the id (id, show_id).</param>
    /// <param name="id">The id as a string, or null.</param>
    /// <returns>True when an id was found.</returns>
    private static bool TryFirstArrayId(JsonElement root, string listName, string prop, out string? id)
    {
        id = null;
        if (!root.TryGetProperty(listName, out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
        {
            return false;
        }

        if (list[0].TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number)
        {
            id = el.GetInt32().ToString(CultureInfo.InvariantCulture);
            return true;
        }

        return false;
    }

    /// <summary>Is this TMDB id a SHOW id at all? /tv/{episodeId} answers 404.</summary>
    /// <param name="tmdbId">TMDB id to check.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when /tv/{id} answers with a success status.</returns>
    private async Task<bool> IsShowIdAsync(string tmdbId, CancellationToken ct)
    {
        var key = ("isShow:" + tmdbId, false);
        lock (_cache)
        {
            if (TryCache(key, out var cached))
            {
                return cached == "1";
            }
        }

        bool ok = false;
        try
        {
            string url = TmdbUrl($"tv/{Uri.EscapeDataString(tmdbId)}");
            using var req = BuildTmdbRequest(url);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            TraceCall("GET", url, (int)resp.StatusCode);
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                HandleAuthFailure();
            }
            else
            {
                ok = resp.IsSuccessStatusCode;
            }
        }
        catch (Exception ex)
        {
            Trace?.Invoke($"[TMDB] show-id check failed ({tmdbId}): {ex.Message}");
        }

        lock (_cache)
        {
            SetCache(key, ok ? "1" : "0");
        }

        return ok;
    }

    /// <summary>
    /// UP-15 (24.09.2026, user decision): a SERIES item must carry SHOW-level ids —
    /// TMDB and SubDL expect the tvshow id together with season and episode, never an
    /// episode id. Jellyfin's provider ids for a mis-typed episode (an "S01E05" file
    /// in a library typed "movies") are EPISODE ids in BOTH fields — measured live:
    /// Tmdb 6676484 = episode S1E1, Imdb tt38949652 = episode S1E10 of the SAME show.
    /// Those went to /tv/{id}, which answers 404; the code then silently kept them, so
    /// the upload carried an episode id where the series id belongs (and the ID
    /// conflict report could never fire, because the 404 path skipped the comparison).
    /// Every correction is reported at Normal level, TMDB being the source of truth.
    /// </summary>
    /// <param name="jfImdb">Jellyfin's IMDb id (may be null/empty).</param>
    /// <param name="jfTmdb">Jellyfin's TMDB id (may be null/empty).</param>
    /// <param name="title">Series name for the report line.</param>
    /// <param name="year">First-air year or null (UP-15 title-search hint).</param>
    /// <param name="season">Season from the FILE NAME (-1 when unknown, UP-15).</param>
    /// <param name="episode">Episode from the FILE NAME (-1 when unknown, UP-15).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>(imdb, tmdb) at SHOW level — individually null when unresolvable.</returns>
    public async Task<(string? Imdb, string? Tmdb)> NormalizeSeriesLevelIdsAsync(
        string? jfImdb, string? jfTmdb, string title, int? year, int season, int episode, CancellationToken ct)
    {
        string? imdb = string.IsNullOrWhiteSpace(jfImdb) ? null : jfImdb;
        string? tmdb = string.IsNullOrWhiteSpace(jfTmdb) ? null : jfTmdb;

        if (!IsConfigured || AuthBroken || (imdb == null && tmdb == null))
        {
            return (imdb, tmdb);
        }

        string? showImdb = imdb;
        string? showTmdb = tmdb;
        bool changed = false;

        if (imdb != null)
        {
            // The IMDb id is the working entry point: /find tells us what the item is.
            var (tvId, isEpisode) = await FindShowByImdbAsync(imdb, ct).ConfigureAwait(false);
            if (tvId != null)
            {
                if (isEpisode)
                {
                    // Episode-level IMDb → take the SHOW's IMDb (null when TMDB has
                    // none: an episode id must never reach the upload metadata).
                    showImdb = await ResolveImdbAsync(tvId, true, ct).ConfigureAwait(false);
                    changed = true;
                }

                if (showTmdb == null)
                {
                    showTmdb = tvId;
                    changed = true;
                }
                else if (!showTmdb.Equals(tvId, StringComparison.OrdinalIgnoreCase))
                {
                    // An episode TMDB id sitting next to a show-level IMDb id.
                    showTmdb = tvId;
                    changed = true;
                }
            }
            else
            {
                // TM-05 (24.09.2026): TMDB does not know this IMDb id AT ALL
                // (/find returns every result array empty) and the TMDB id — if
                // present — is not a show id either. For a SERIES item the IMDb id
                // cannot be trusted then: it is typically an episode id TMDB does
                // not index (measured: tt11358534, Best Medicine S02E01 — /find
                // empty, tmdb 7530224 → 404). Keeping it silently uploaded an
                // episode IMDb id as the SERIES id, which is exactly what a series
                // upload must never carry. Drop both ids so the caller's type-free
                // TMDB title search resolves the show by name ("Best Medicine" →
                // tv 291084, imdb tt36885662) — the same fail-closed rule as
                // "no IMDb resolvable ⇒ no upload".
                showImdb = null;
                if (tmdb != null && !await IsShowIdAsync(tmdb, ct).ConfigureAwait(false))
                {
                    showTmdb = null;
                }

                changed = true;
            }
        }
        else if (tmdb != null && !await IsShowIdAsync(tmdb, ct).ConfigureAwait(false))
        {
            // Episode-level TMDB id WITHOUT an IMDb id. UP-15 dropped it here, which
            // left the item with no ids at all. UP-15 (25.09.2026): the episode id
            // plus the file name's S/E can PROVE the show — try that first, and only
            // drop the id when the proof fails.
            var (byEpImdb, byEpTmdb) = await ResolveShowByEpisodeIdAsync(tmdb, title, year, season, episode, ct).ConfigureAwait(false);
            if (byEpTmdb != null)
            {
                showImdb = byEpImdb;
                showTmdb = byEpTmdb;
            }
            else
            {
                // /find cannot walk an episode id up (find?external_source=tmdb_id
                // returns EMPTY for 6817835, verified), so drop it instead of burning
                // 404 round-trips every run.
                showTmdb = null;
            }

            changed = true;
        }

        if (changed)
        {
            IdMismatch?.Invoke(
                $"Episode-level ids for \"{title}\": Jellyfin says imdb={jfImdb ?? "-"}, tmdb={jfTmdb ?? "-"} — using the series-level ids imdb={showImdb ?? "-"}, tmdb={showTmdb ?? "-"} (TMDB wins).");
            Trace?.Invoke($"[TMDB] series-level normalization \"{title}\": {jfImdb ?? "-"}/{jfTmdb ?? "-"} → {showImdb ?? "-"}/{showTmdb ?? "-"}");
        }

        return (showImdb, showTmdb);
    }

    /// <summary>
    /// TM-06 (20.09.2026): upload ID quality gate. Validates and/or corrects the IMDb/TMDB
    /// IDs that Jellyfin reports for a media item. Missing IDs are filled via TMDB,
    /// conflicting IDs are corrected towards the TMDB source of truth, and items that
    /// cannot be resolved at all return nulls so the caller can skip them.
    ///
    /// For episodes this always operates on the SERIES level (tvshow IMDB/TMDB), never the
    /// episode IMDB — the SubDL upload metadata requires series id + season + episode.
    /// </summary>
    /// <param name="jfImdb">Jellyfin's current IMDb ID (may be null/empty).</param>
    /// <param name="jfTmdb">Jellyfin's current TMDB ID (may be null/empty).</param>
    /// <param name="title">Movie title or SERIES name for title-search fallback.</param>
    /// <param name="year">Release/first-air year or null.</param>
    /// <param name="isSeries">True for tv series (episode), false for movie.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>(imdbId, tmdbId) — corrected/filled or (null,null) when unresolvable.</returns>
    /// TM-06: cross-checks and corrects Jellyfin's ids via TMDb whenever a key is configured.
    public async Task<(string? Imdb, string? Tmdb)> ResolveAndValidateIdsAsync(string? jfImdb, string? jfTmdb, string title, int? year, bool isSeries, CancellationToken ct)
    {
        if (!IsConfigured || AuthBroken)
        {
            // Gate is active in config, but TMDB is unavailable — keep Jellyfin's IDs as-is.
            return (string.IsNullOrWhiteSpace(jfImdb) ? null : jfImdb,
                    string.IsNullOrWhiteSpace(jfTmdb) ? null : jfTmdb);
        }

        jfImdb = string.IsNullOrWhiteSpace(jfImdb) ? null : jfImdb;
        jfTmdb = string.IsNullOrWhiteSpace(jfTmdb) ? null : jfTmdb;

        string? resolvedImdb = null;
        string? resolvedTmdb = null;

        // Case 1: both IDs present — cross-validate via TMDB.
        if (jfImdb != null && jfTmdb != null)
        {
            var imdbFromTmdb = await ResolveImdbAsync(jfTmdb, isSeries, ct).ConfigureAwait(false);
            if (imdbFromTmdb != null && !imdbFromTmdb.Equals(jfImdb, StringComparison.OrdinalIgnoreCase))
            {
                // TM-05 (24.09.2026, user decision): report the disagreement at
                // NORMAL level (not only in the debug trace) and let TMDB win.
                IdMismatch?.Invoke($"ID conflict for \"{title}\": Jellyfin says {jfImdb}, TMDB says {imdbFromTmdb} (tmdb={jfTmdb}) — using the TMDB id.");
                Trace?.Invoke($"[TMDB] ID mismatch: JF imdb={jfImdb}, TMDB says {imdbFromTmdb} for tmdb={jfTmdb} — correcting to TMDB");
                resolvedImdb = imdbFromTmdb;
                resolvedTmdb = jfTmdb;
            }
            else
            {
                // TMDB either confirms the pair or has nothing to add — Jellyfin's
                // ids stand (user rule: no TMDB imdb ⇒ take the JF ids).
                resolvedImdb = jfImdb;
                resolvedTmdb = jfTmdb;
            }
        }
        else if (jfTmdb != null)
        {
            // Case 2: only TMDB — resolve IMDb.
            resolvedTmdb = jfTmdb;
            resolvedImdb = await ResolveImdbAsync(jfTmdb, isSeries, ct).ConfigureAwait(false);
        }
        else if (jfImdb != null)
        {
            // Case 3: only IMDb — resolve TMDB (best effort, never blocking: an
            // upload with imdb alone is valid).
            resolvedImdb = jfImdb;
            resolvedTmdb = await ResolveTmdbByImdbAsync(jfImdb, ct).ConfigureAwait(false);
        }
        else
        {
            // Case 4 (TM-05, user decision 24.09.2026): NEITHER id present. The
            // standard path is now a TYPE-FREE TMDB query: TMDB decides whether
            // the title is a film or a series (Jellyfin's library typing is not
            // trusted for this — an episode in a "movies" library is imported as
            // a Movie), and its ids are the answer. Without an IMDb id from TMDB
            // there is nothing to upload with, so the caller skips the item.
            var multi = await ResolveByMultiSearchAsync(title, year, isSeries, ct).ConfigureAwait(false);
            if (multi.Found)
            {
                return (multi.Imdb, multi.Tmdb);
            }

            return (null, null);
        }

        return (resolvedImdb, resolvedTmdb);
    }

    /// <summary>
    /// TM-15 (operator instruction 15.11.2026: "Tmdb title leads."): the TMDb series record on which
    /// the tvst resolution rests — title, first-air year and season count, all from ONE answer
    /// of <c>/tv/{id}</c>.
    /// <para>
    /// Why this access is needed: up to here the chain read the series name from the FILE NAME
    /// (<c>MediaNameParser</c>), and that is a guess at a spelling. The TMDb name is
    /// the name the series bears — it decides whether the site already carries it, whether an entry
    /// must be created and what it is called.
    /// </para>
    /// <para>
    /// The record is cached like the other answers (one run asks the same series for every
    /// episode). A failure is not an error but null: then tvst is
    /// skipped for this media and the chain keeps running.
    /// </para>
    /// </summary>
    /// <param name="tmdbId">TMDb series id (tvshow, never an episode id).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The record, or null when TMDb does not answer or yields nothing.</returns>
    public async Task<TmdbSeriesInfo?> SeriesInfoAsync(string tmdbId, CancellationToken ct)
    {
        if (!IsConfigured || AuthBroken || string.IsNullOrWhiteSpace(tmdbId))
        {
            return null;
        }

        var key = ("tv:" + tmdbId, true);
        lock (_cache)
        {
            if (TryCache(key, out var cached))
            {
                // "name|original|year|seasons"; an empty hit is stored as an empty string.
                var parts = cached?.Split('|');
                if (parts is { Length: 4 } && parts[0].Length > 0)
                {
                    return new TmdbSeriesInfo(
                        parts[0],
                        parts[1].Length > 0 ? parts[1] : null,
                        int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) ? y : null,
                        int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : null);
                }

                if (cached is null or "")
                {
                    return null;
                }
            }
        }

        TmdbSeriesInfo? info = null;
        try
        {
            string url = TmdbUrl($"tv/{Uri.EscapeDataString(tmdbId)}");
            using var req = BuildTmdbRequest(url);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            TraceCall("GET", url, (int)resp.StatusCode);
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                HandleAuthFailure();
            }
            else if (resp.IsSuccessStatusCode)
            {
                using var doc = await JsonDocument.ParseAsync(
                    await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct)
                    .ConfigureAwait(false);
                var root = doc.RootElement;
                string? name = null;
                string? original = null;
                if (root.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                {
                    name = nameEl.GetString();
                }

                if (root.TryGetProperty("original_name", out var origEl) && origEl.ValueKind == JsonValueKind.String)
                {
                    original = origEl.GetString();
                }

                int? year = null;
                if (root.TryGetProperty("first_air_date", out var dateEl) && dateEl.ValueKind == JsonValueKind.String)
                {
                    var raw = dateEl.GetString();
                    if (raw is { Length: >= 4 }
                        && int.TryParse(raw.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var y))
                    {
                        year = y;
                    }
                }

                int? seasons = null;
                if (root.TryGetProperty("number_of_seasons", out var seasonsEl) && seasonsEl.ValueKind == JsonValueKind.Number)
                {
                    seasons = seasonsEl.GetInt32();
                }

                if (!string.IsNullOrWhiteSpace(name))
                {
                    info = new TmdbSeriesInfo(name!.Trim(), original, year, seasons);
                }
            }
        }
        catch (Exception ex)
        {
            Trace?.Invoke($"[TMDB] series record failed ({tmdbId}): {ex.Message}");
        }

        lock (_cache)
        {
            SetCache(key, info is null
                ? string.Empty
                : string.Join(
                    "|",
                    info.Name,
                    info.OriginalName ?? string.Empty,
                    info.FirstAirYear?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    info.Seasons?.ToString(CultureInfo.InvariantCulture) ?? string.Empty));
        }

        return info;
    }

    /// <summary>
    /// TM-14 (user request 15.11.2026: "What is what, resolution via tmdb"): the TMDb MOVIE record on
    /// which the search at moviesubtitles.org rests — title and release year, from ONE answer of
    /// <c>/movie/{id}</c>.
    /// <para>
    /// Why this access is needed: the site has no id index. It finds a movie only via
    /// its title, and its filter is a substring comparison — without the YEAR a hit is a
    /// guess (`filter=dune` answers five movies). The year from the file name would be the second-best
    /// source; TMDb is the one that also delivered the id on which the search rests.
    /// </para>
    /// <para>
    /// The record is cached like the other answers. A failure is not an error but
    /// null: then the source is skipped for this media and the chain keeps running.
    /// </para>
    /// </summary>
    /// <param name="tmdbId">TMDb movie id.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The record, or null when TMDb does not answer or yields nothing.</returns>
    public async Task<TmdbMovieInfo?> MovieInfoAsync(string tmdbId, CancellationToken ct)
    {
        if (!IsConfigured || AuthBroken || string.IsNullOrWhiteSpace(tmdbId))
        {
            return null;
        }

        var key = ("movie:" + tmdbId, false);
        lock (_cache)
        {
            if (TryCache(key, out var cached))
            {
                // "title|original|year"; an empty hit is stored as an empty string.
                var parts = cached?.Split('|');
                if (parts is { Length: 3 } && parts[0].Length > 0)
                {
                    return new TmdbMovieInfo(
                        parts[0],
                        parts[1].Length > 0 ? parts[1] : null,
                        int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) ? y : null);
                }

                if (cached is null or "")
                {
                    return null;
                }
            }
        }

        TmdbMovieInfo? info = null;
        try
        {
            string url = TmdbUrl($"movie/{Uri.EscapeDataString(tmdbId)}");
            using var req = BuildTmdbRequest(url);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            TraceCall("GET", url, (int)resp.StatusCode);
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                HandleAuthFailure();
            }
            else if (resp.IsSuccessStatusCode)
            {
                using var doc = await JsonDocument.ParseAsync(
                    await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct)
                    .ConfigureAwait(false);
                var root = doc.RootElement;
                string? name = null;
                string? original = null;
                if (root.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String)
                {
                    name = titleEl.GetString();
                }

                if (root.TryGetProperty("original_title", out var origEl) && origEl.ValueKind == JsonValueKind.String)
                {
                    original = origEl.GetString();
                }

                int? year = null;
                if (root.TryGetProperty("release_date", out var dateEl) && dateEl.ValueKind == JsonValueKind.String)
                {
                    var raw = dateEl.GetString();
                    if (raw is { Length: >= 4 }
                        && int.TryParse(raw.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var y))
                    {
                        year = y;
                    }
                }

                if (!string.IsNullOrWhiteSpace(name))
                {
                    info = new TmdbMovieInfo(name!.Trim(), original, year);
                }
            }
        }
        catch (Exception ex)
        {
            Trace?.Invoke($"[TMDB] film record failed ({tmdbId}): {ex.Message}");
        }

        lock (_cache)
        {
            SetCache(key, info is null
                ? string.Empty
                : string.Join(
                    "|",
                    info.Name,
                    info.OriginalTitle ?? string.Empty,
                    info.ReleaseYear?.ToString(CultureInfo.InvariantCulture) ?? string.Empty));
        }

        return info;
    }


    /// <summary>
    /// QA-09: reads an answer — memory first, then the store. The store makes the answer survive a
    /// plugin restart; measured 16.11.2026 were 283 of 555 daily TMDb requests repeats caused by the 31
    /// restarts of that day.
    /// </summary>
    /// <param name="key">Question key.</param>
    /// <param name="value">The answer.</param>
    /// <returns>True when an answer exists.</returns>
    private static bool TryCache((string, bool) key, out string? value)
    {
        lock (_cache)
        {
            if (_cache.TryGetValue(key, out value))
            {
                return true;
            }
        }

        if (Registry.TmdbAnswerStore.TryGet(key, out var stored))
        {
            lock (_cache)
            {
                _cache[key] = stored;
            }

            value = stored;
            return true;
        }

        value = null;
        return false;
    }

    /// <summary>
    /// QA-09: writes an answer to both tiers. The store write is best effort — a run must never fail
    /// because the cache could not be written.
    /// </summary>
    /// <param name="key">Question key.</param>
    /// <param name="value">The answer, <c>null</c> for "asked and found nothing".</param>
    private static void SetCache((string, bool) key, string? value)
    {
        lock (_cache)
        {
            if (_cache.Count >= CacheCeiling)
            {
                // QA-05: the persistent store stays complete; only the process copy starts over.
                _cache.Clear();
            }

            _cache[key] = value;
        }

        Registry.TmdbAnswerStore.Put(key, value);
    }
}

/// <summary>
/// TM-15: the TMDb series record the tvst resolution works with — name, original title,
/// first-air year and season count.
/// <para>
/// Deliberately a small record of its own instead of a reference to the JSON: the resolution needs
/// exactly these four items, and what it does not need it also must not use by accident.
/// </para>
/// </summary>
/// <param name="Name">The TMDb title of the series — it leads in search, creation and comparison.</param>
/// <param name="OriginalName">The original title, for diagnostics only (it is NOT searched).</param>
/// <param name="FirstAirYear">First-air year, null when TMDb names none.</param>
/// <param name="Seasons">Season count per TMDb, null when TMDb names none.</param>
public sealed record TmdbSeriesInfo(string Name, string? OriginalName, int? FirstAirYear, int? Seasons);

/// <summary>
/// TM-14: the TMDb movie record the search at moviesubtitles.org works with — title,
/// original title and release year.
/// <para>
/// Deliberately a small record of its own instead of a reference to the JSON: the search needs exactly
/// these three items, and what it does not need it also must not use by accident.
/// </para>
/// </summary>
/// <param name="Name">The TMDb title of the movie — it leads in the search and in the comparison.</param>
/// <param name="OriginalTitle">The original title, for diagnostics only (it is NOT searched).</param>
/// <param name="ReleaseYear">Release year, null when TMDb names none — then no search happens.</param>
public sealed record TmdbMovieInfo(string Name, string? OriginalTitle, int? ReleaseYear);
