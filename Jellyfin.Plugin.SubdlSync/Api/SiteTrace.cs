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

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// QA-10 (operator instruction 17.11.2026: "And logging for uploads?"): the two lines that evidence a
/// request to a site of the tvst family, and the short answer that appears in a run's
/// condensed line.
/// <para>
/// Why this is a place of its own: SubDL has always written "API call" and "API response" to the log;
/// tvsubtitles.net and moviesubtitles.org wrote NOTHING. That made "tvst was asked" a
/// claim without evidence — the number "0 tvsubtitles candidate(s)" looked exactly like a run in which
/// the address was never contacted at all. The lines are therefore the same for BOTH directions:
/// search, fetch and upload all go through the same path.
/// </para>
/// <para>
/// The level is <b>Debug</b> and nothing else (rule LG-01: two lines per request, Debug only;
/// Verbose has its own summary lines). In normal operation this costs not a single line.
/// </para>
/// </summary>
public static class SiteTrace
{
    /// <summary>
    /// The request line. Names method and path — never a query string, so no token and no
    /// search term can ride langs into a log file.
    /// </summary>
    /// <param name="method">HTTP method as sent.</param>
    /// <param name="url">The request URL.</param>
    /// <returns>The line handed to the debug channel.</returns>
    public static string Call(string method, string url) => $"API call {method} {Short(url)}";

    /// <summary>The answer line: same path, plus the status code the site returned.</summary>
    /// <param name="method">HTTP method as sent.</param>
    /// <param name="url">The request URL.</param>
    /// <param name="status">The status code, 0 when the request failed before an answer.</param>
    /// <returns>The line handed to the debug channel.</returns>
    public static string Response(string method, string url, int status)
        => $"API response {method} {Short(url)} → {status}";

    /// <summary>
    /// SR-22: the same response line with a suffix only the source knows — how many entries
    /// the search yielded, how many bytes a fetch returned, how many fetches remained. The suffix
    /// sits in parentheses after the status and does not turn two lines per request into a third (LG-01).
    /// </summary>
    /// <param name="method">HTTP method as sent.</param>
    /// <param name="url">The request URL.</param>
    /// <param name="status">The status code the site returned.</param>
    /// <param name="detail">What the source adds: counts, bytes, remaining allowance.</param>
    /// <returns>The line handed to the debug channel.</returns>
    public static string Response(string method, string url, int status, string? detail)
        => string.IsNullOrWhiteSpace(detail)
            ? Response(method, url, status)
            : $"API response {method} {Short(url)} → {status} ({detail})";

    /// <summary>
    /// The short form used inside a run's summary line: how the site answered and how many hits came
    /// out of it. A failure before any answer reads as <c>no answer</c>, not as a status of zero.
    /// </summary>
    /// <param name="status">The status code of the last request of that search, 0 when none arrived.</param>
    /// <param name="hits">How many candidates the answer produced.</param>
    /// <returns>Text like <c>HTTP 200, 3 hit(s)</c> or <c>no answer, 0 hit(s)</c>.</returns>
    public static string Answer(int status, int hits)
        => (status > 0 ? "HTTP " + status.ToString(System.Globalization.CultureInfo.InvariantCulture) : "no answer")
            + ", " + hits.ToString(System.Globalization.CultureInfo.InvariantCulture) + " hit(s)";

    /// <summary>Host and path of a URL, query and fragment stripped.</summary>
    /// <param name="url">The full URL, or a bare path.</param>
    /// <returns>The short form; a bare path with its query already cut off.</returns>
    /// <remarks>
    /// SR-22: the query is stripped BEFORE parsing, not after. Measured on 29.11.2026 on the
    /// fourth source: a relative path (<c>/subtitles?imdbid=…</c>) was read by <see cref="Uri"/> as a
    /// FILE, and the short form then read
    /// <c>file:///subtitles%3Fimdbid=0101414&amp;type=movie&amp;languages=de</c> — the question mark was
    /// percent-encoding in the middle of the path, so the query was NOT stripped. For an address that carries its
    /// key in the query (SubDL does), that would have been the road into the log file
    /// which this place is meant to close. Strip first, then interpret: a relative path stays a path.
    /// </remarks>
    internal static string Short(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        int question = url.IndexOf('?', StringComparison.Ordinal);
        int hashMark = url.IndexOf('#', StringComparison.Ordinal);
        int cut = question < 0 ? hashMark : (hashMark < 0 ? question : Math.Min(question, hashMark));
        if (cut >= 0)
        {
            url = url[..cut];
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsAbsoluteUri || uri.IsFile)
        {
            return url;
        }

        return uri.GetLeftPart(UriPartial.Path);
    }
}
