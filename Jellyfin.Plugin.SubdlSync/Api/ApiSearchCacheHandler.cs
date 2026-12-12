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
/// F-M963: die eine Tür zur Antwortablage. Er sitzt in der HTTP-Kette und beantwortet GET-Antworten
/// der vier Schnittstellen aus <see cref="ApiSearchCache"/> — TMDb, SubDL, OpenSubtitles und
/// subsource.net.
/// <para>
/// DIE FRIST STEHT IN DER RICHTEINSTELLUNG, NICHT IM HANDLER. Was lange lebt, ist eine Kennung
/// (TMDb, 365 Tage); was kurz lebt, ist eine Suchseite (30 Minuten bis 1 Stunde). Eine Quelle ohne
/// Eintrag in der Tabelle wird nie beantwortet und nie abgelegt — eine fünfte Quelle erbt die Ablage
/// erst, wenn jemand ihre Adresse und Frist einträgt, statt sie still mitzunehmen.
/// </para>
/// <para>
/// WAS ER NICHT TUT: Downloads. Ein Abruf ist eine Datei und gehört in den Archiv-Cache; die
/// Adressen mit <c>download</c> stehen deshalb auf <c>null</c>. Ebenso bleibt alles liegen, was
/// keinen GET ist oder keinen JSON-Rumpf bis 512 KB hat.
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

        if (host.Equals("api.subsource.net", StringComparison.OrdinalIgnoreCase))
        {
            if (path.Contains("/movies/search", StringComparison.OrdinalIgnoreCase))
            {
                // F-M963: die Titelsuche traegt die movieId je Staffel. Dreissig Minuten decken den
                // Lauf; jede laengere Frist waere ein blinder Fleck fuer eine neue Staffel.
                // F-M989: eine Frist je ART, nicht je Quelle — Suche 60 Minuten. Die frueheren 30
                // waren gewachsen, nicht gemessen, und zwangen einen zweiten Lauf derselben Stunde
                // zu einem vollen zweiten Abruf.
                return ("subsource:title", TimeSpan.FromMinutes(60));
            }

            if (path.EndsWith("/subtitles", StringComparison.OrdinalIgnoreCase))
            {
                return ("subsource:page", TimeSpan.FromMinutes(120)); // F-M989: Seite, nicht Suche
            }

            return null;
        }

        if (host.Equals("api.subdl.com", StringComparison.OrdinalIgnoreCase))
        {
            return path.EndsWith("/api/v1/subtitles", StringComparison.OrdinalIgnoreCase)
                ? ("subdl:search", TimeSpan.FromMinutes(60)) // F-M989: dieselbe Frist wie ueberall
                : null;
        }

        if (host.Equals("api.opensubtitles.com", StringComparison.OrdinalIgnoreCase))
        {
            return path.EndsWith("/api/v1/subtitles", StringComparison.OrdinalIgnoreCase)
                ? ("os:search", TimeSpan.FromMinutes(60)) // F-M989
                : null;
        }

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
    /// F-M963: "nichts gefunden" lebt kuerzer als ein Treffer — neue Einträge erscheinen mit der
    /// Zeit, und eine leere Antwort darf sie nicht eine Stunde lang verdecken.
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
