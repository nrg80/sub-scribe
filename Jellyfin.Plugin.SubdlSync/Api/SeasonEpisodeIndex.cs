using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Pipeline;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M372: how many episodes a season HAS — asked at IMDb, TMDB as the fallback.
/// <para>
/// A season pack claims to SubDL that the season is complete (<c>is_full_season=true</c>).
/// That claim is about the season that AIRED, not about the folder on disk: eight of ten
/// episodes is a complete folder and an incomplete season. The library can therefore not
/// answer the question — it only knows what it holds.
/// </para>
/// <para>
/// IMDb's own GraphQL endpoint answers it per season. Two details matter:
/// every episode carries <c>series.episodeNumber</c>, and episode <b>0</b> is a real entry
/// (another series S01 reports 11 episodes: ten plus the unaired original pilot at E0),
/// so the aired set is the distinct numbers above zero.
/// </para>
/// </summary>
public static class SeasonEpisodeIndex
{
    private const string GraphQl = "https://caching.graphql.imdb.com/";
    private const string TmdbBase = "https://api.themoviedb.org/3";

    /// <summary>One answer per (imdb id, season) per plugin lifetime — a season never changes.</summary>
    private static readonly Dictionary<(string ImdbId, int Season), IReadOnlyList<int>> Cache = new();

    /// <summary>F-M967: cap for the season answers; beyond it the in-process cache starts over.</summary>
    private const int CacheCeiling = 5000;

    /// <summary>
    /// Aired episode numbers of one season, ascending. <c>null</c> means "nobody answered" —
    /// the caller must then not pack.
    /// </summary>
    /// <param name="imdbId">Series IMDb id (tt…).</param>
    /// <param name="season">Season number.</param>
    /// <param name="tmdbId">TMDB series id, used for the fallback.</param>
    /// <param name="tmdbApiKey">TMDB API key, empty when TMDB is not configured.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Aired episode numbers, or null.</returns>
    public static async Task<IReadOnlyList<int>?> AiredAsync(
        string imdbId, int season, string? tmdbId, string? tmdbApiKey, ILogger? logger, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(imdbId) || season < 1)
        {
            return null;
        }

        var key = (imdbId, season);
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var hit))
            {
                return hit;
            }
        }

        // F-M407 (operator order 02.11.2026): TMDb answers FIRST. IMDb's public GraphQL endpoint
        // ignores `filter:{includeSeasons:["1"]}` — asked for season 1 of tt33270224 it answered
        // `total: 20` with episode numbers 1..20, the whole series, where the season has 7 and 4 of
        // them have aired. That number decided completeness: the season could never be complete and
        // stayed single forever. TMDb's season endpoint is per season and correct; IMDb is only the
        // fallback for titles TMDb has never heard of.
        var fromTmdb = await FromTmdbAsync(tmdbId, tmdbApiKey, season, logger, ct).ConfigureAwait(false)
                       ?? await FromImdbAsync(imdbId, season, logger, ct).ConfigureAwait(false);

        if (fromTmdb is { Count: > 0 })
        {
            lock (Cache)
            {
                if (Cache.Count >= CacheCeiling)
                {
                    Cache.Clear();
                }

                Cache[key] = fromTmdb;
            }

            return fromTmdb;
        }

        return null;
    }

    /// <summary>
    /// F-M1087: ONE client for the season index. Previously every question built its own HttpClient
    /// plus a handler chain — one per series and season. The handler carries the connection pool, so
    /// every call cost a pool, a handler and a buffer, and the connections were never reused.
    /// </summary>
    private static readonly Lazy<HttpClient> IndexHttp = new(
        () =>
        {
            var client = new HttpClient(
                new ApiSearchCacheHandler(
                    new TransientRetryHandler(
                        new PacingHandler(new SocketsHttpHandler(), tmdbSlot: true))))
            {
                Timeout = TimeSpan.FromSeconds(30),
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ScribeApiClient.DefaultUserAgent);
            return client;
        },
        System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);

    private static async Task<IReadOnlyList<int>?> FromImdbAsync(string imdbId, int season, ILogger? logger, CancellationToken ct)
    {
        const string Query =
            "query($id: ID!, $s: [String!], $n: Int){ title(id:$id){ episodes { episodes(first:$n, filter:{includeSeasons:$s})" +
            "{ total edges { node { series { episodeNumber { episodeNumber } } } } } } } }";

        try
        {
            var http = IndexHttp.Value; // F-M1087
            var body = JsonSerializer.Serialize(new
            {
                query = Query,
                variables = new { id = imdbId, s = new[] { season.ToString(System.Globalization.CultureInfo.InvariantCulture) }, n = 500 }
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, GraphQl)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };

            // IMDb's endpoint answers 403 to strangers; the site's own client name and country
            // are what it expects. Nothing is authenticated by this — it is the public frontend.
            req.Headers.TryAddWithoutValidation("x-imdb-client-name", "imdb-web-next");
            req.Headers.TryAddWithoutValidation("x-imdb-user-country", "US");
            req.Headers.TryAddWithoutValidation("origin", "https://www.imdb.com");
            req.Headers.TryAddWithoutValidation("referer", "https://www.imdb.com/");

            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                logger?.LogDebug("[Sub Scribe] season index: IMDb answered {Status} for {Imdb} S{Season}.", (int)resp.StatusCode, imdbId, season);
                return null;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("data", out var data)
                || !data.TryGetProperty("title", out var title)
                || title.ValueKind != JsonValueKind.Object
                || !title.TryGetProperty("episodes", out var eps)
                || !eps.TryGetProperty("episodes", out var conn)
                || !conn.TryGetProperty("edges", out var edges)
                || edges.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var numbers = new List<int>();
            foreach (var edge in edges.EnumerateArray())
            {
                if (edge.TryGetProperty("node", out var node)
                    && node.TryGetProperty("series", out var series)
                    && series.ValueKind == JsonValueKind.Object
                    && series.TryGetProperty("episodeNumber", out var en)
                    && en.ValueKind == JsonValueKind.Object
                    && en.TryGetProperty("episodeNumber", out var num)
                    && num.TryGetInt32(out int n))
                {
                    numbers.Add(n);
                }
            }

            return SeasonPack.AiredNumbers(numbers);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger?.LogDebug(ex, "[Sub Scribe] season index: IMDb lookup failed for {Imdb} S{Season}.", imdbId, season);
            return null;
        }
    }

    private static async Task<IReadOnlyList<int>?> FromTmdbAsync(string? tmdbId, string? tmdbApiKey, int season, ILogger? logger, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tmdbId) || string.IsNullOrWhiteSpace(tmdbApiKey))
        {
            return null;
        }

        try
        {
            // F-M779: the season index built an HttpClient of its OWN and thereby walked past the
            // shelf — the same season was fetched twice, once from the shelf and once past
            // the shelf. Now the chain hangs on the same handler (F-M555): the key is the address without
            // api_key, and only a status 200 is stored.
            // F-M547/F-M783: the shelf sits OUTSIDE, the pacing INSIDE. A hit is answered by the
            // shelf before the chain even reaches the pacer — so it costs no pause. Only
            // a real fetch goes through PacingHandler and retry, exactly as in the main client.
            var http = IndexHttp.Value; // F-M1087
            string url = $"{TmdbBase}/tv/{tmdbId}/season/{season}?api_key={Uri.EscapeDataString(tmdbApiKey)}";
            using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                logger?.LogDebug("[Sub Scribe] season index: TMDB answered {Status} for {Tmdb} S{Season}.", (int)resp.StatusCode, tmdbId, season);
                return null;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("episodes", out var eps) || eps.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var numbers = new List<int>();
            foreach (var ep in eps.EnumerateArray())
            {
                if (ep.TryGetProperty("episode_number", out var n) && n.TryGetInt32(out int num))
                {
                    numbers.Add(num);
                }
            }

            return SeasonPack.AiredNumbers(numbers);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger?.LogDebug(ex, "[Sub Scribe] season index: TMDB lookup failed for {Tmdb} S{Season}.", tmdbId, season);
            return null;
        }
    }
}
