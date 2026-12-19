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
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M963: the one door to the response store. It sits in the HTTP chain and answers GET responses
/// of the four interfaces from <see cref="ApiSearchCache"/> — TMDb, SubDL, OpenSubtitles and
/// subsource.net.
/// <para>
/// THE LIFETIME SITS IN THE DIRECTION SETTING, NOT IN THE HANDLER. What lives long is an id
/// (TMDb, 365 days); what lives short is a search page (30 minutes to 1 hour). A source without an
/// entry in the table is never answered and never stored — a fifth source only inherits the store
/// when someone enters its address and lifetime, instead of silently taking it along.
/// </para>
/// <para>
/// WHAT IT DOES NOT DO: downloads. A fetch is a file and belongs in the archive cache; the
/// addresses with <c>download</c> are therefore set to <c>null</c>. Likewise everything stays out
/// that is not a GET or has no JSON body up to 512 KB.
/// </para>
/// </summary>
public sealed class ApiSearchCacheHandler : DelegatingHandler
{
    /// <summary>Namespace prefix, so an address key can never collide with a fact key.</summary>
    private const string KeyPrefix = "url:";

    /// <summary>
    /// Initializes a new instance of the <see cref="ApiSearchCacheHandler"/> class.
    /// </summary>
    /// <param name="inner">The next handler in the chain.</param>
    public ApiSearchCacheHandler(HttpMessageHandler inner)
        : base(inner)
    {
    }

    /// <summary>
    /// What may be stored for this address — the scope and how long. <c>null</c> means: ask, never keep.
    /// </summary>
    /// <param name="uri">The address.</param>
    /// <returns>The rule, or null.</returns>
    public static (string Scope, TimeSpan Ttl)? Policy(Uri? uri)
    {
        if (uri is null)
        {
            return null;
        }

        string path = uri.AbsolutePath ?? string.Empty;
        string host = uri.Host ?? string.Empty;

        if (host.Equals("api.themoviedb.org", StringComparison.OrdinalIgnoreCase))
        {
            return path.Contains("/search/", StringComparison.OrdinalIgnoreCase)
                ? ("tmdb:search", TimeSpan.FromDays(1))
                : ("tmdb:detail", TimeSpan.FromDays(3));
        }

        // F-M991 (operator decision 12.12.2026: "What is cached is the parsed fetch — html/api(json...)",
        // "then it is uniform"): the three subtitle interfaces are no longer stored HERE.
        // Their result already lies parsed in the same store (CachedDownloadEndpoint, F-M989) — a
        // raw JSON response next to it was a second copy of the same information, with its own lifetime, own
        // key and own age. One rule for all: parsed is stored, raw is not.
        // Only TMDb's id responses stay raw: they are not read as a hit list
        // but as a fact (year, runtime, mapping) and carry no title search.

        return null;
    }

    /// <summary>
    /// Builds the store key of an address: host, path and query — without credentials. The API key
    /// is either a query parameter (SubDL, TMDb) or a header (subsource, OpenSubtitles); a parameter
    /// must not make the same question look different.
    /// </summary>
    /// <param name="uri">The address.</param>
    /// <returns>The key.</returns>
    public static string KeyOf(Uri? uri)
    {
        if (uri is null)
        {
            return KeyPrefix;
        }

        string query = uri.Query ?? string.Empty;
        if (query.Length > 0)
        {
            string[] kept = query.TrimStart('?')
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(part => !part.StartsWith("api_key=", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            query = kept.Length > 0 ? "?" + string.Join('&', kept) : string.Empty;
        }

        return KeyPrefix + uri.Host.ToLowerInvariant() + uri.AbsolutePath + query;
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var rule = request.Method == HttpMethod.Get ? Policy(request.RequestUri) : null;
        if (rule is not { } policy || request.RequestUri is null)
        {
            ApiSearchCache.NoteNetworkRequest();
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        string key = KeyOf(request.RequestUri);
        if (ApiSearchCache.TryGet(policy.Scope, key, out string? stored) && !string.IsNullOrEmpty(stored))
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(stored, Encoding.UTF8, "application/json"),
            };
        }

        ApiSearchCache.NoteNetworkRequest();
        HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK || response.Content is null)
        {
            return response;
        }

        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (body.Length > 0 && body.Length <= ApiSearchCache.MaxBodyBytes)
        {
            ApiSearchCache.Put(policy.Scope, key, body, EffectiveTtl(policy.Ttl, body));
            response.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return response;
    }

    /// <summary>
    /// F-M963: "found nothing" lives shorter than a hit — new entries appear over
    /// time, and an empty response must not hide them for an hour.
    /// </summary>
    /// <param name="ttl">The rule's lifetime.</param>
    /// <param name="body">The answer.</param>
    /// <returns>The lifetime to store.</returns>
    private static TimeSpan EffectiveTtl(TimeSpan ttl, string body)
    {
        bool empty = body.Contains("\"data\":[]", StringComparison.Ordinal)
            || body.Contains("\"results\":[]", StringComparison.Ordinal)
            || body.Contains("\"total_results\":0", StringComparison.Ordinal)
            || body.Contains("\"success\":false", StringComparison.Ordinal);
        if (!empty)
        {
            return ttl;
        }

        return ttl < ApiSearchCache.MissLifetime ? ttl : ApiSearchCache.MissLifetime;
    }
}
