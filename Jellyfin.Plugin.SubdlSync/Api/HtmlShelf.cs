// <copyright file="HtmlShelf.cs" company="Nrg80">
//     Copyright (c) Nrg80. All rights reserved.
// </copyright>

using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// SR-34 (operator order 25.12.2026: "Advantage would be that everything would first have to hit the cache requests"):
/// ONE shelf for every HTML page the plugin reads. Until here each scraper carried its own scope and
/// its own lifetime, and eleven fetch sites carried none at all — a page was fetched again although
/// the same page already sat in the store, simply because that path did not know about the shelf.
/// <para>
/// The key is the URL. It is the only thing that decides whether a page may be asked again, and it
/// is the same for every caller: two features that read the same page now share one row.
/// </para>
/// <para>
/// What is stored is the HTML TEXT, not a picture and not a parsed result: the images of a page are
/// references that are never fetched (measured 25.12.2026: 18,6 KB page, 74 <c>&lt;img&gt;</c> tags,
/// 0 bytes of embedded images). A parsed result would freeze today's reading — an old row could no
/// longer be read by a new parser, which is why the raw page is the safer artefact.
/// </para>
/// </summary>
public static class HtmlShelf
{
    /// <summary>The one scope of the shelf.</summary>
    public const string Scope = "page:html";

    /// <summary>
    /// How long a page stays valid. One hour for every site — the same value the older page shelves
    /// carried (, SR-34). The operator's rule stands: no longer lifetimes.
    /// </summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(60);

    /// <summary>
    /// The answer of a fetch: the HTTP status the site gave and the body, or null when the answer
    /// carried none. Wrapping the status keeps the callers' existing handling (a 404 is "nothing
    /// there", not an error) without teaching the shelf about HTTP codes.
    /// </summary>
    /// <param name="Status">The status code, 0 for a transport failure.</param>
    /// <param name="Body">The page text, or null.</param>
    public readonly record struct Fetch(int Status, string? Body);

    /// <summary>
    /// The key of a page: the URL without its cache-buster. The <c>client=</c> parameter carries the
    /// plugin version, so leaving it in would throw away every row on every release.
    /// </summary>
    /// <param name="url">The address that was read.</param>
    /// <returns>The key under which the page is stored.</returns>
    public static string KeyOf(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        int question = url.IndexOf('?', StringComparison.Ordinal);
        if (question < 0)
        {
            return url.Trim();
        }

        string path = url[..question];
        string[] parts = url[(question + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries);
        var rest = new System.Collections.Generic.List<string>();
        foreach (string part in parts)
        {
            if (part.StartsWith("client=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            rest.Add(part);
        }

        return rest.Count == 0 ? path : path + "?" + string.Join("&", rest);
    }

    /// <summary>Reads a page from the shelf. Misses and disabled store both answer false.</summary>
    /// <param name="url">The address of the page.</param>
    /// <param name="body">The stored page, or null.</param>
    /// <returns>True when a page was found.</returns>
    public static bool TryGet(string url, out string? body)
        => ApiSearchCache.TryGet(Scope, KeyOf(url), out body);

    /// <summary>Stores a page. An empty body stores nothing — "nothing here" is not a page.</summary>
    /// <param name="url">The address of the page.</param>
    /// <param name="body">The page text.</param>
    /// <param name="lifetime">How long it stays valid, null for the default.</param>
    public static void Put(string url, string? body, TimeSpan? lifetime = null)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return;
        }

        ApiSearchCache.Put(Scope, KeyOf(url), body, lifetime ?? Lifetime);
    }

    /// <summary>
    /// THE way to a page: read the shelf first, ask the site only on a miss, store what came back.
    /// Every HTML read of the plugin goes through here, so no caller can bypass the store.
    /// </summary>
    /// <param name="site">The site's short name, for the log.</param>
    /// <param name="url">The address of the page.</param>
    /// <param name="hole">How to ask the site — the caller keeps its own status handling.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="logger">The logger, or null.</param>
    /// <param name="lifetime">How long the page stays valid, null for the default.</param>
    /// <returns>The status and the body the caller would have got from the site.</returns>
    public static async Task<Fetch> GetAsync(
        string site,
        string url,
        Func<CancellationToken, Task<Fetch>> hole,
        CancellationToken ct,
        Microsoft.Extensions.Logging.ILogger? logger = null,
        TimeSpan? lifetime = null)
    {
        ArgumentNullException.ThrowIfNull(hole);

        if (TryGet(url, out string? rememberedValue) && !string.IsNullOrWhiteSpace(rememberedValue))
        {
            Log(logger, "read hit", site, url, rememberedValue.Length, 0);
            return new Fetch(200, rememberedValue);
        }

        Log(logger, "read miss", site, url, 0, 0);

        Fetch response = await hole(ct).ConfigureAwait(false);
        if (response.Status == 200 && !string.IsNullOrWhiteSpace(response.Body))
        {
            Put(url, response.Body, lifetime);
            Log(logger, "write", site, url, response.Body.Length, (int)(lifetime ?? Lifetime).TotalMinutes);
        }

        return response;
    }

    private static void Log(Microsoft.Extensions.Logging.ILogger? logger, string was, string site, string url, int bytes, int minutes)
    {
        if (logger is null)
        {
            return;
        }

        string headerValue = "[Sub Scribe-Page] " + was + " " + Scope + " \"" + site + " " + KeyOf(url) + "\"";
        string rest = minutes > 0
            ? " — " + bytes.ToString(CultureInfo.InvariantCulture) + " B, " + minutes.ToString(CultureInfo.InvariantCulture) + " min (SR-34)"
            : bytes > 0
                ? " — " + bytes.ToString(CultureInfo.InvariantCulture) + " B (SR-34)"
                : " — asking the site (SR-34)";

        Pipeline.LogUtil.Detail(logger, headerValue + rest);
    }
}
