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
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Pipeline;

using Jellyfin.Plugin.SubScribe.Text;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M480 (operator order 15.11.2026): the tvsubtitles.net client — the second source, and the only
/// one that is reached by reading its web pages rather than by an API. The site has NO API: <c>/api*</c>,
/// <c>/xmlrpc.php</c> and <c>api.tvsubtitles.net</c> all answer 404/DNS (measured 15.11.2026), only
/// <c>/rss.xml</c> exists and carries no per-episode data.
/// <para>
/// The path is fixed and it is the site's own navigation:
/// <c>/add.html</c> (show list) → <c>/tvshow-&lt;id&gt;.html</c> (seasons) →
/// <c>/tvshow-&lt;id&gt;-&lt;season&gt;.html</c> (episode pages) → <c>/episode-&lt;id&gt;.html</c> (entries) →
/// <c>/subtitle-&lt;id&gt;.html</c> → <c>/download-&lt;id&gt;.html</c> (the file name sits in JavaScript
/// fragments) → the ZIP under <c>files/</c>.
/// </para>
/// <para>
/// WHAT THIS CLASS IS AND IS NOT: it is the source's method surface — resolve, list, fetch, build an
/// upload, send an upload. It is NOT wired into the pipelines: the switches for this source report
/// "no provider wired" (F-M478) until a caller exists. Keeping the client separate from the
/// wiring is the point: the protocol can be tested against captured pages without a download run.
/// </para>
/// <para>
/// Every parser is static and takes the HTML as a string, so the suites can drive them with the
/// captured pages under <c>scripts/tests/tvsubtitles/fixtures</c> instead of the live site.
/// </para>
/// </summary>
public sealed class TvSubtitlesClient
{
    /// <summary>The site root. https only — the http endpoint redirects.</summary>
    public const string BaseUrl = "https://www.tvsubtitles.net";

    /// <summary>F-M1148: the shelf key for the site's series list (the select of the upload page).</summary>
    public const string ShowsPageScope = "page:tvst:shows";

    /// <summary>F-M1148: one hour — the list grows when the site adds a series, not by the minute.</summary>
    public static readonly TimeSpan ShowsPageLifetime = TimeSpan.FromHours(1);

    /// <summary>F-M1151: the shelf key for the series list WITH years (<c>tvshows.html</c>).</summary>
    public const string ShowYearsScope = "page:tvst:shows-years";

    /// <summary>F-M1151: one hour, like the plain series list.</summary>
    public static readonly TimeSpan ShowYearsLifetime = TimeSpan.FromHours(1);

    /// <summary>F-M995: store area of the season page — one row per series and season.</summary>
    public const string SeasonScope = "page:tvst:season:1";

    /// <summary>F-M995: the season page is held for two hours; new episodes appear slowly.</summary>
    private static readonly TimeSpan SeasonPageLifetime = TimeSpan.FromMinutes(120);

    /// <summary>
    /// F-M678: the browser identifier this module sends along even in a session of its own. Without it the
    /// site does not serve any form pages.
    /// </summary>
    private const string UserAgentString =
        "Mozilla/5.0 (X11; Linux aarch64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120 Safari/537.36";

    /// <summary>
    /// F-M516: the form with which a series is created. Read off verbatim on 16.11.2026:
    /// <c>&lt;form action="/add-tvshow1.php" method="post" enctype="multipart/form-data"&gt;</c> with
    /// <c>name</c>, <c>year_s</c> (maxlength 4), <c>seasons</c> (maxlength 2), a nameless
    /// submit button and the hidden <c>go=1</c>. It is the same broken nesting as on
    /// <c>/add.html</c> (<c>&lt;table&gt;&lt;form …&gt;</c>) — the field names apply anyway.
    /// </summary>
    public const string AddShowFormUrl = BaseUrl + "/add-tvshow.php";

    /// <summary>F-M516: the target of the create form.</summary>
    public const string AddShowPostUrl = BaseUrl + "/add-tvshow1.php";

    /// <summary>
    /// F-M516: the success proof of the site, measured on 16.11.2026 on a real creation: the answer
    /// is <c>HTTP 302</c> with an empty body and <c>Location: /add-tvshow.php?done=yes</c>; that page
    /// prints "TV-Show has been added. Thank you.". The site says no more — **no id**.
    /// </summary>
    public const string AddShowDoneMarker = "done=yes";

    /// <summary>F-M516: the same proof as text, in case the caller follows the redirect.</summary>
    public const string AddShowThanksText = "TV-Show has been added.";

    /// <summary>Maximum season number the upload form accepts (its own select offers 1–22).</summary>
    public const int MaxSeason = 22;

    /// <summary>Maximum episode number the upload form accepts (its own select offers 0–100).</summary>
    public const int MaxEpisode = 100;

    /// <summary>
    /// F-M735: the language table of the site lives with the source (<c>Sources.Tvst.TvstLanguages</c>). Here
    /// only the bridge for the callers remains, which hold the fetch in their hands anyway; the computing
    /// and deciding happens there.
    /// </summary>
    public static IReadOnlyDictionary<string, (string Name, string Iso3)> Languages =>
        Sources.Tvst.TvstLanguages.Site;

    /// <summary>
    /// F-M735: the conversion itself lives with the source — the fetch no longer knows the codes of the site,
    /// it only passes them through.
    /// </summary>
    /// <param name="code">A language tag, in any spelling.</param>
    /// <returns>A code of the site, or null.</returns>
    public static string? SiteLanguage(string? code) => Sources.Tvst.TvstLanguages.ToSite(code);

    /// <summary>
    /// F-M480: the rip select of the upload form, plus the empty value. Anything else is refused
    /// before the request is built — the form ignores an unknown value and stores an empty rip.
    /// </summary>
    public static readonly IReadOnlyList<string> Rips =
        new[] { "WEB", "HDTV", "HEVC", "DVDRip", "DVDSCR", "BDRip", "BluRay", string.Empty };

    private static readonly Regex SelectBlock = new(
        "<select[^>]*name=\"tvshow\".*?</select>", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex Option = new(
        "<option value=\"(\\d+)\"[^>]*>(.*?)</option>", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex SeasonLink = new(
        "tvshow-(\\d+)-(\\d+)\\.html", RegexOptions.CultureInvariant);

    private static readonly Regex EpisodeLink = new(
        "href=\"(?:/)?episode-(\\d+)(?:-[a-z]{2})?\\.html\"", RegexOptions.CultureInvariant);

    private static readonly Regex EpisodeHeading = new(
        "<h2>[^<]*?(\\d+)x(\\d+)</h2>", RegexOptions.CultureInvariant);

    private static readonly Regex EpisodeHeadingLoose = new(
        "(\\d+)x(\\d+)", RegexOptions.CultureInvariant);

    private static readonly Regex SubtitleAnchor = new(
        "<a href=\"/subtitle-(\\d+)\\.html\">", RegexOptions.CultureInvariant);

    // F-M662 (21.11.2026): the ear icon is the ONLY thing that tells a hearing-impaired entry from a
    // regular one — both carry the same name on the page (measured: Sample Show 2x10, subtitle-330929
    // regular / subtitle-330930 with `images/hi.png`, both "Sample Show 2x10 (WEB.GRP)").
    private static readonly Regex HiMark = new(
        "images/hi\\.png", RegexOptions.CultureInvariant);

    // F-M662: the season pack link on /subtitle-<show>-<season>-<lang>.html.
    private static readonly Regex SeasonDownload = new(
        "href=\"?(?:/)?(download-\\d+-\\d+-([a-z]{2,3})\\.html)", RegexOptions.CultureInvariant);

    // F-M662: "Sample Show - 2x05 - Episode Title.WEB.GRP.HI.en.srt" — episode number, HI marker, language.
    private static readonly Regex PackMember = new(
        "(\\d+)x(\\d+)", RegexOptions.CultureInvariant);
    private static readonly Regex PackHi = new(
        "\\.hi\\.", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex PackLanguage = new(
        "\\.([a-z]{2,3})\\.srt$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // ============================================================
    // F-M543 (16.11.2026): what was already asked in this run is not asked again.
    //
    // Measured on 16.11. in the upload cycle 10:33-12:10: 1,988 requests to episode-<id>.html and 350 to
    // tvshow-<show>-<season>.html. The cause is the search for the episode page: FindEpisodePageAsync
    // walks the episode list of the season and fetches the heading of EVERY candidate page to
    // read (season, episode) — 22 requests for episode 22, quadratic for a season. The
    // heading of a page never changes, the episode list only when WE create something; therefore
    // both are remembered, and the episode list has its own invalidator for that.
    // ============================================================
    private readonly System.Collections.Generic.Dictionary<int, (int Season, int Episode)> _episodeLabels = new();
    private readonly System.Collections.Generic.Dictionary<(int ShowId, int Season), System.Collections.Generic.IReadOnlyList<int>> _seasonPages = new();
    private readonly System.Collections.Generic.Dictionary<(int ShowId, int Season, int Episode), int> _pageByEpisode = new();

    /// <summary>Upper bound so that a long process does not collect without limit.</summary>
    private const int MemoLimit = 20000;

    private static readonly Regex Flag = new(
        "images/flags/([a-z]{1,6})\\.gif", RegexOptions.CultureInvariant);

    /// <summary>
    /// F-M516: a hit of the site search (`/search2.php?qs=…`) — a link to `tvshow-4240.html` with
    /// the name next to it. The search is the shortest way from a name to an id, and it is the
    /// only way the site offers after a creation (the answer to the POST carries no id).
    /// </summary>
    private static readonly Regex SearchHit = new(
        "<a href=\"/?(?:[a-z]{2}\\.)?tvshow-(\\d+)\\.html\">([^<]*)</a>",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    /// <summary>
    /// F-M516: the site search appends the airing period to every hit
    /// (`Weissensee (2010-2026)`). The name for the strict comparison is the part before it.
    /// </summary>
    private static readonly Regex YearRangeSuffix = new(
        @"\s*\(\d{4}(?:\s*-\s*\d{4})?\)\s*$", RegexOptions.CultureInvariant);

    /// <summary>
    /// F-M498: the site knows exactly seven rip values (WEB, HDTV, HEVC, DVDRip, DVDSCR, BDRip,
    /// BluRay). Release names spell that differently — "WEB-DL", "WEBRip", "BRRip", "x265",
    /// "Blu-Ray". Measured 15.11.2026 in the live run: every episode was rejected with
    /// "refused: rip must be one of …" because "WEB-DL" was passed through and the
    /// pre-check rightly discarded the value. The mapping takes the FIRST match, source before
    /// codec: "WEB-DL x265" is WEB, not HEVC. If nothing is found, the field stays empty — that
    /// is a permitted value, the site then stores no rip.
    /// </summary>
    /// <param name="quality">Quality/release indication as it appears in the file name.</param>
    /// <returns>A value from <see cref="Rips"/>.</returns>
    public static string RipFromQuality(string? quality)
    {
        var q = (quality ?? string.Empty).ToUpperInvariant();

        // The order is deliberate: the sources first, then the codec as fallback.
        if (q.Contains("DVDSCR", StringComparison.Ordinal))
        {
            return "DVDSCR";
        }

        if (q.Contains("DVDRIP", StringComparison.Ordinal) || q.Contains("DVD-R", StringComparison.Ordinal))
        {
            return "DVDRip";
        }

        if (q.Contains("BDRIP", StringComparison.Ordinal) || q.Contains("BD-RIP", StringComparison.Ordinal)
            || q.Contains("BRRIP", StringComparison.Ordinal) || q.Contains("BR-RIP", StringComparison.Ordinal))
        {
            return "BDRip";
        }

        if (q.Contains("BLURAY", StringComparison.Ordinal) || q.Contains("BLU-RAY", StringComparison.Ordinal)
            || q.Contains("BDREMUX", StringComparison.Ordinal))
        {
            return "BluRay";
        }

        if (q.Contains("HDTV", StringComparison.Ordinal))
        {
            return "HDTV";
        }

        if (q.Contains("WEB", StringComparison.Ordinal))
        {
            // WEB-DL, WEBRip, WEB = the same drawer of the site.
            return "WEB";
        }

        if (q.Contains("HEVC", StringComparison.Ordinal) || q.Contains("X265", StringComparison.Ordinal)
            || q.Contains("H.265", StringComparison.Ordinal) || q.Contains("H265", StringComparison.Ordinal))
        {
            return "HEVC";
        }

        return string.Empty;
    }

    private static readonly Regex RipCell = new(
        "title=\"rip\">\\s*<img[^>]*>\\s*([^<]+)", RegexOptions.CultureInvariant);

    private static readonly Regex ReleaseCell = new(
        "title=\"release\">\\s*<img[^>]*>\\s*([^<]+)", RegexOptions.CultureInvariant);

    private static readonly Regex AgeCell = new(
        "<small[^>]*>([\\d.]{8,10} [\\d:]+)</small>", RegexOptions.CultureInvariant);

    // The download page holds the file name split over numbered JS variables: var s1='files/Sample Series_2x24';
    // var s2='_HDTV.GRP.en.zip'; Concatenated in order they are the path under the site root.
    private static readonly Regex JsNameFragment = new(
        "var s\\d+= *'([^']*)';", RegexOptions.CultureInvariant);

    private static readonly Regex TagStripper = new("<[^>]+>", RegexOptions.CultureInvariant);

    // F-M501: the two adjustments of the name search — "and" as its own word, and every run of
    // whitespace as one space.
    private static readonly Regex WordUnd = new(@"\bund\b", RegexOptions.CultureInvariant);

    private static readonly Regex WhitespaceRun = new(@"\s+", RegexOptions.CultureInvariant);

    private readonly HttpClient _http;

    /// <summary>
    /// F-M665: the archive cache of the run, or <c>null</c> (then memos only). It is the SAME instance
    /// that every other engine uses — the cache separates the sources via the key,
    /// not via the directory.
    /// </summary>
    private readonly ArchiveDiskCache? _archives;

    /// <summary>
    /// F-M521: the debug channel for this site. Two lines per request ("API call", "API response"),
    /// Debug only — the same shape SubDL has always used. Both directions go through it, because
    /// searching, fetching and uploading share the same three HTTP call sites.
    /// </summary>
    public event Action<string>? DebugTrace;

    /// <summary>Gets the status code of the last request; 0 when no answer arrived.</summary>
    public int LastStatus { get; private set; }

    /// <summary>
    /// F-M686: how many entries of the LAST search were discarded because a field contradicted the
    /// vocabulary of the site (F-M533). The counter sits on the CLIENT and not on the search endpoint, because the search
    /// has lain behind the engine since F-M686: the run reads it via the same client it hands
    /// to the engine — there would be no second counting site to read.
    /// </summary>
    public int LastRejectedByFormat { get; set; }

    /// <summary>
    /// F-M522: the show list, remembered for as long as this client lives — one fetch per run instead of
    /// one per search. Measured on prod, 16.11.2026: a single download run asked <c>/add.html</c> 53 times
    /// for a list that cannot change within a run.
    /// <para>
    /// A client instance is per run (the pipelines build one), so "remembered here" means "cached for this
    /// run" and nothing outlives it. The cache is dropped the moment a show is actually added
    /// (<see cref="AddShowAsync"/>): that is the one event inside a run that makes the list different, and
    /// the caller that added the show looks for its new id immediately afterwards.
    /// </para>
    /// <para>
    /// An EMPTY answer is never stored: a truncated page yields an empty map (see
    /// <see cref="ParseShows"/>), and keeping that would turn one bad answer into a whole run of
    /// "no such series".
    /// </para>
    /// </summary>
    private IReadOnlyDictionary<int, string>? _showsCache;

    /// <summary>
    /// F-M523 (operator instruction 17.11.2026: "Do we store the series and movieid of tvst?" — yes,
    /// and also on download): the number the last search found in the series list.
    /// <para>
    /// Why it stands here: the endpoint resolves the number while searching and so far needed it only
    /// for the one fetch. Only the upload route could write it (<c>the page of the title question</c>) — which is why
    /// Sample Series 512 from the season upload was in the store, Sample Show and a third series from the
    /// download were not, and every run fetched the series list again. The endpoint stores the number
    /// here, the download pipeline writes it via the same route as the movie number
    /// (<c>Registry.SetTvstShowId</c>, F-M517).
    /// </para>
    /// <para>
    /// <c>null</c> means "this search resolved no number" — the value is
    /// reset at the start of every search, so that the number of the previous title never lives on.
    /// </para>
    /// </summary>
    public int? LastResolvedShowId { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="TvSubtitlesClient"/> class.
    /// </summary>
    /// <param name="http">The HttpClient to use. <see cref="ScribeApiClient.NewHttpClient"/> gives one
    /// that identifies itself as this plugin; a caller may pass its own for a test.</param>
    public TvSubtitlesClient(HttpClient http)
        : this(http, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TvSubtitlesClient"/> class with the run's archive
    /// cache (F-M665).
    /// <para>
    /// The cache is the EXISTING one (<see cref="ArchiveDiskCache"/>, F-M370) and it belongs to no
    /// source: one store, one deadline, one size limit, the two existing GUI fields. Every
    /// engine gets the same instance; which source delivered a file is recorded in the key
    /// (<see cref="ArchiveKey.ForTvstSeason"/>). A client without a cache behaves as before:
    /// the season ZIP then lives only in the memo of the run.
    /// </para>
    /// </summary>
    /// <param name="http">The HttpClient to use.</param>
    /// <param name="archiveCache">The run's disk cache, or <c>null</c> to keep the season archive in
    /// memory only.</param>
    public TvSubtitlesClient(HttpClient http, ArchiveDiskCache? archiveCache)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _archives = archiveCache;
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgentString);
        }
    }

    /// <summary>
    /// F-M480: the show list of the upload form — id → name. This is the only place the site names its
    /// shows, so it answers both "which id is this series" and "does the series exist at all".
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Show id to name, in page order.</returns>
    public async Task<IReadOnlyDictionary<int, string>> ShowsAsync(CancellationToken cancellationToken = default)
    {
        if (_showsCache is not null)
        {
            return _showsCache;
        }

        // F-M1148 (Betreiber 23.12.2026: "Serienliste 1 h ins regal"): the list is 210 KB and costs
        // 11,3 s (measured). It only lived in this instance's memory, so every restart and every new
        // client fetched it again — and both directions need it: the download resolves through it,
        // the upload looks the series up in it (TvstShowLookup).
        if (ApiSearchCache.TryGet(ShowsPageScope, "shows", out string? gemerkt))
        {
            var ausRegal = ParseShows(gemerkt ?? string.Empty);
            if (ausRegal.Count > 0)
            {
                _showsCache = ausRegal;
                return ausRegal;
            }
        }

        var html = await GetStringAsync(BaseUrl + "/add.html", null, cancellationToken).ConfigureAwait(false);
        var shows = ParseShows(html);
        if (shows.Count > 0)
        {
            _showsCache = shows;
            ApiSearchCache.Put(ShowsPageScope, "shows", html, ShowsPageLifetime);
        }

        return shows;
    }

    /// <summary>
    /// F-M1151 (Betreiber 23.12.2026: "Ok"): the series list WITH years — the site's own table at
    /// <c>tvshows.html</c>. Measured 23.12.2026: 2.825 series, 600 KB, 12,1 s; it carries every series
    /// of the upload list but two, and every one of them has a year ("2000-2006" or "2024"). One fetch
    /// per hour replaces the per-series year search, which cost 5–10 s each.
    /// <para>
    /// Stored is the PARSED map, not the page: 600 KB is over the shelf's body limit (512 KB).
    /// </para>
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Series number to name and years; empty when the page answers nothing readable.</returns>
    public async Task<IReadOnlyDictionary<int, ShowYears>> ShowYearsAsync(
        CancellationToken cancellationToken = default)
    {
        if (ApiSearchCache.TryGet(ShowYearsScope, "list", out string? gemerkt) && !string.IsNullOrWhiteSpace(gemerkt))
        {
            try
            {
                var ausRegal = System.Text.Json.JsonSerializer.Deserialize<Dictionary<int, ShowYears>>(gemerkt);
                if (ausRegal is { Count: > 0 })
                {
                    return ausRegal;
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // A row we cannot read is a row we ignore — the page is asked again below.
            }
        }

        var html = await GetStringAsync(BaseUrl + "/tvshows.html", null, cancellationToken).ConfigureAwait(false);
        var karte = ParseShowYears(html);
        if (karte.Count > 0)
        {
            ApiSearchCache.Put(
                ShowYearsScope, "list", System.Text.Json.JsonSerializer.Serialize(karte), ShowYearsLifetime);
        }

        return karte;
    }

    /// <summary>
    /// F-M1151: reads the years table — one row per series: rank, link with the name, seasons, episodes,
    /// entries and the years as the LAST cell ("2000-2006" or "2024"). The last cell is taken and not
    /// "the first four-digit number": episode counts can be four digits as well.
    /// </summary>
    /// <param name="html">The page source.</param>
    /// <returns>Series number to name and years; empty for a page without rows.</returns>
    public static IReadOnlyDictionary<int, ShowYears> ParseShowYears(string html)
    {
        var karte = new Dictionary<int, ShowYears>();
        if (string.IsNullOrEmpty(html))
        {
            return karte;
        }

        foreach (Match zeile in Regex.Matches(html, "<tr[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            var inhalt = zeile.Groups[1].Value;
            var link = Regex.Match(
                inhalt,
                "tvshow-(?<Id>\\d+)-\\d+\\.html\"[^>]*>\\s*<b>(?<Name>[^<]+)</b>",
                RegexOptions.IgnoreCase);
            if (!link.Success)
            {
                continue;
            }

            var zellen = Regex.Matches(inhalt, "<td[^>]*>(?<Wert>[^<]*)</td>", RegexOptions.IgnoreCase);
            if (zellen.Count == 0)
            {
                continue;
            }

            var jahr = Regex.Match(
                zellen[zellen.Count - 1].Groups["Wert"].Value.Trim(),
                "^(?<Von>\\d{4})(?:-(?<Bis>\\d{4}))?$");
            if (!jahr.Success
                || !int.TryParse(link.Groups["Id"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int nummer)
                || !int.TryParse(jahr.Groups["Von"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int von))
            {
                continue;
            }

            int bis = jahr.Groups["Bis"].Success
                && int.TryParse(jahr.Groups["Bis"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ende)
                ? ende
                : von;

            karte[nummer] = new ShowYears(WebUtility.HtmlDecode(link.Groups["Name"].Value).Trim(), von, bis);
        }

        return karte;
    }

    /// <summary>
    /// F-M480: parses the tvshow select out of the upload page.
    /// </summary>
    /// <param name="html">The page source.</param>
    /// <returns>Show id to name. A page without the select yields an empty map — the caller decides
    /// whether that is an error, so the parser never throws on a truncated page.</returns>
    public static IReadOnlyDictionary<int, string> ParseShows(string html)
    {
        var result = new Dictionary<int, string>();
        if (string.IsNullOrEmpty(html))
        {
            return result;
        }

        var block = SelectBlock.Match(html);
        if (!block.Success)
        {
            return result;
        }

        foreach (Match m in Option.Matches(block.Value))
        {
            if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                continue;
            }

            var name = TagStripper.Replace(m.Groups[2].Value, string.Empty).Trim();
            result[id] = System.Net.WebUtility.HtmlDecode(name);
        }

        return result;
    }

    /// <summary>
    /// F-M516: the site search — the way from a name to an id that the site itself offers.
    /// <para>
    /// Measured on 16.11.2026: the search form of every page posts <c>qs</c> to <c>/search2.php</c>;
    /// the same call as GET (<c>/search2.php?qs=Weissensee</c>) delivers the same hit list. A
    /// hit is a link <c>/tvshow-&lt;id&gt;.html</c> with the name and the period next to it.
    /// </para>
    /// <para>
    /// THE SEARCH IS SOFT — it serves to FIND, not to PROVE. Measured: <c>Pagan Peak</c>
    /// delivers "Twin Peaks" and "Peaky Blinders", i.e. hits that share no word with the question.
    /// That is why its result is sent through the same strict comparison as the
    /// series list in the resolver; "no hit in the search" means nothing here and is not taken as proof
    /// there.
    /// </para>
    /// </summary>
    /// <param name="query">The search term — in practice the show name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Id → name without the period; empty when the site finds nothing.</returns>
    public async Task<IReadOnlyDictionary<int, string>> SearchShowsAsync(
        string query, CancellationToken cancellationToken = default)
    {
        var html = await GetStringAsync(
            BaseUrl + "/search2.php?qs=" + Uri.EscapeDataString(query ?? string.Empty), null, cancellationToken)
            .ConfigureAwait(false);
        return ParseShowSearch(html);
    }

    /// <summary>
    /// F-M516: parses a hit list of the site search. The period in brackets is cut off,
    /// otherwise the strict comparison would never find the name again (`Weissensee (2010-2026)`).
    /// </summary>
    /// <param name="html">The page.</param>
    /// <returns>Id → name; empty on "No results found" or an unparseable page.</returns>
    /// <summary>F-M892: a hit of the site search WITH the period the site writes next to it.</summary>
    /// <param name="Id">The series number of the site.</param>
    /// <param name="Name">The name without the period.</param>
    /// <param name="FromYear">First year of the period, or null.</param>
    /// <param name="ToYear">Last year of the period, or null.</param>
    public readonly record struct ShowEntry(int Id, string Name, int? FromYear, int? ToYear);

    private static readonly Regex YearRangeInName = new(
        @"\(\s*(\d{4})\s*(?:-\s*(\d{4}))?\s*\)\s*$", RegexOptions.CultureInvariant);

    /// <summary>
    /// F-M892: the hit list WITH period. The series list of the site (the selection field on
    /// <c>/add.html</c>) carries NO year — "Trinity" (2009) and a new "Trinity" (2026)
    /// look the same there. Only the site search writes "Trinity (2009-2009)" next to it, and exactly
    /// that allows checking whether the hit carries our year at all.
    /// </summary>
    /// <param name="html">The hit page.</param>
    /// <returns>The hits in the order of the site; empty when nothing is there.</returns>
    public static IReadOnlyList<ShowEntry> ParseShowSearchDetailed(string html)
    {
        var result = new List<ShowEntry>();
        if (string.IsNullOrEmpty(html))
        {
            return result;
        }

        foreach (Match m in SearchHit.Matches(html))
        {
            if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                continue;
            }

            var roh = System.Net.WebUtility.HtmlDecode(TagStripper.Replace(m.Groups[2].Value, string.Empty)).Trim();
            int? von = null;
            int? bis = null;
            var jahre = YearRangeInName.Match(roh);
            if (jahre.Success)
            {
                von = int.Parse(jahre.Groups[1].Value, CultureInfo.InvariantCulture);
                bis = jahre.Groups[2].Success
                    ? int.Parse(jahre.Groups[2].Value, CultureInfo.InvariantCulture)
                    : von;
            }

            var name = YearRangeSuffix.Replace(roh, string.Empty).Trim();
            if (name.Length > 0)
            {
                result.Add(new ShowEntry(id, name, von, bis));
            }
        }

        return result;
    }

    /// <summary>
    /// F-M892: the site search with period — the way on which the year can be checked.
    /// </summary>
    /// <param name="query">The search term.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The hits with period; empty when the site finds nothing.</returns>
    public async Task<IReadOnlyList<ShowEntry>> SearchShowsWithYearsAsync(
        string query, CancellationToken cancellationToken = default)
    {
        var html = await GetStringAsync(
            BaseUrl + "/search2.php?qs=" + Uri.EscapeDataString(query ?? string.Empty), null, cancellationToken)
            .ConfigureAwait(false);
        return ParseShowSearchDetailed(html);
    }

    /// <summary>
    /// F-M892 (operator decision 03.12.2026, "check on creation whether the found series carries the year
    /// at all"): the number for a name — but only when the hit carries our year.
    /// <para>
    /// Measured on 03.12.2026: the series list carries "Trinity" (no. 531, period 2009-2009) and
    /// "Trinity Blood" (no. 4272, 2005-2026) without a year in the selection field. Our medium "Trinity" from 2026
    /// therefore found the namesake from 2009 there — an object that is a different series.
    /// </para>
    /// </summary>
    /// <param name="treffer">The hits of the site search with period.</param>
    /// <param name="name">The name searched for.</param>
    /// <param name="jahr">Our year, or null when none is known.</param>
    /// <returns>
    /// The number and no reason, or null with a reason when a namesake does not carry the year,
    /// or null without a reason when the search does not name the name at all (then the
    /// series list decides as before).
    /// </returns>
    public static (int? Id, string? Reason) ResolveShowForYear(
        IReadOnlyList<ShowEntry> treffer, string name, int? jahr)
    {
        ArgumentNullException.ThrowIfNull(treffer);
        var wanted = NormalizeShowName(name);
        if (wanted.Length == 0)
        {
            return (null, null);
        }

        var gleich = treffer.Where(e => e.Id > 0 && string.Equals(NormalizeShowName(e.Name), wanted, StringComparison.Ordinal))
            .ToList();
        if (gleich.Count == 0)
        {
            // The search does not name the name — it is soft, its silence proves nothing.
            return (null, null);
        }

        if (jahr is not int unser)
        {
            return (gleich[0].Id, null);
        }

        var passt = gleich.FirstOrDefault(e =>
            e.FromYear is int von && e.ToYear is int bis && unser >= von && unser <= bis);
        if (passt.Id > 0)
        {
            return (passt.Id, null);
        }

        var erster = gleich[0];
        var zeitraum = erster.FromYear is int a && erster.ToYear is int b ? $"{a}-{b}" : "no year";
        return (null, $"the page names \"{erster.Name}\" for {zeitraum}, not for {unser}");
    }

    public static IReadOnlyDictionary<int, string> ParseShowSearch(string html)
    {
        var result = new Dictionary<int, string>();
        if (string.IsNullOrEmpty(html))
        {
            return result;
        }

        foreach (Match m in SearchHit.Matches(html))
        {
            if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                continue;
            }

            var name = System.Net.WebUtility.HtmlDecode(TagStripper.Replace(m.Groups[2].Value, string.Empty)).Trim();
            name = YearRangeSuffix.Replace(name, string.Empty).Trim();
            if (name.Length > 0)
            {
                result[id] = name;
            }
        }

        return result;
    }

    /// <summary>
    /// F-M501 (operator decision 15.11.2026, sharpened: "Fuzzy search after all. But
    /// upper/lower case. And = und. Spaces more or less. Keep similarity strict"): the
    /// name on which two series names are compared — and the ONLY three adjustments that
    /// are allowed.
    /// <list type="bullet">
    /// <item><description>Upper/lower case does not count.</description></item>
    /// <item><description><c>&amp;</c>, <c>and</c> and <c>und</c> count as the same word — as a word,
    /// not as a sequence of letters: "Rundschau" does not become "Randschau".</description></item>
    /// <item><description>Several or missing spaces do not count; every run of whitespace becomes
    /// a single space.</description></item>
    /// </list>
    /// <para>
    /// What deliberately does NOT happen here: leading articles are not removed ("Sample Series" stays
    /// "Sample Series"), there is no substring hit ("Sample Series" does not find "Sample Series Two") and
    /// no similarity measure (no Levenshtein, no token ratio, no year tolerance). Precisely this
    /// boundary keeps duplicate entries out: a spelling that is only "similar" is a different
    /// series.
    /// </para>
    /// </summary>
    /// <param name="name">The name as it is written.</param>
    /// <returns>The comparison key; empty when the name was empty.</returns>
    public static string NormalizeShowName(string? name)
    {
        var text = (name ?? string.Empty).Trim().ToLowerInvariant();
        if (text.Length == 0)
        {
            return string.Empty;
        }

        // "&" is a word of its own: "Rick&Morty" becomes "rick and morty".
        text = text.Replace("&", " and ", StringComparison.Ordinal);

        // "and" ONLY as its own word — otherwise "Rundschau" would become "Randschau".
        text = WordUnd.Replace(text, "and");

        // Whitespace: a run becomes one space, nothing stays at the edges.
        return WhitespaceRun.Replace(text, " ").Trim();
    }

    /// <summary>
    /// F-M501: the name of a series, compared as strictly as the site allows — the three
    /// adjustments from <see cref="NormalizeShowName"/> and otherwise equality.
    /// <para>
    /// The former "contains" stage is GONE (operator decision 15.11.2026: "Keep similarity strict",
    /// "Tmdb title also leads for duplicate entries"). It was the reason why a TMDb title the site
    /// spells differently silently pointed at a NAME-SIMILAR duplicate entry — and thereby at the
    /// wrong series, whose number would then have been in the store.
    /// </para>
    /// </summary>
    /// <param name="shows">The show map.</param>
    /// <param name="name">The name to look for — in practice the TMDb title.</param>
    /// <returns>The id, or null when no show carries exactly this name (after the three adjustments).</returns>
    public static int? ResolveShow(IReadOnlyDictionary<int, string> shows, string name)
    {
        ArgumentNullException.ThrowIfNull(shows);
        var wanted = NormalizeShowName(name);
        if (wanted.Length == 0)
        {
            return null;
        }

        foreach (var pair in shows)
        {
            if (pair.Key > 0 && string.Equals(NormalizeShowName(pair.Value), wanted, StringComparison.Ordinal))
            {
                return pair.Key;
            }
        }

        return null;
    }

    /// <summary>
    /// F-M480: the seasons that actually have a page for this show.
    /// </summary>
    /// <param name="showId">The show id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Ascending season numbers.</returns>
    public async Task<IReadOnlyList<int>> SeasonsAsync(int showId, CancellationToken cancellationToken = default)
    {
        var html = await GetStringAsync(
            string.Format(CultureInfo.InvariantCulture, "{0}/tvshow-{1}.html", BaseUrl, showId), null, cancellationToken)
            .ConfigureAwait(false);
        return ParseSeasons(html, showId);
    }

    /// <summary>
    /// F-M480: parses the season numbers out of a show page.
    /// </summary>
    /// <param name="html">The page source.</param>
    /// <param name="showId">The show id the page belongs to.</param>
    /// <returns>Ascending season numbers, without duplicates.</returns>
    public static IReadOnlyList<int> ParseSeasons(string html, int showId)
    {
        var seasons = new SortedSet<int>();
        if (string.IsNullOrEmpty(html))
        {
            return seasons.ToList();
        }

        foreach (Match m in SeasonLink.Matches(html))
        {
            if (int.TryParse(m.Groups[1].Value, out var id) && id == showId
                && int.TryParse(m.Groups[2].Value, out var season) && season >= 1 && season <= MaxSeason)
            {
                seasons.Add(season);
            }
        }

        return seasons.ToList();
    }

    /// <summary>
    /// F-M480: the page ids of one season's episodes, in page order. They are NOT episode numbers —
    /// the label comes from the page itself (<see cref="EpisodeLabelAsync"/>), because the season list
    /// runs newest first.
    /// </summary>
    /// <param name="showId">The show id.</param>
    /// <param name="season">The season number.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Episode page ids, deduplicated.</returns>
    public async Task<IReadOnlyList<int>> EpisodePagesAsync(
        int showId, int season, CancellationToken cancellationToken = default)
    {
        // F-M543: the episode list of a season is fetched once per run.
        lock (_episodeLabels)
        {
            if (_seasonPages.TryGetValue((showId, season), out var gemerkt))
            {
                return gemerkt;
            }
        }

        // F-M943: the same page, ONE fetch — the language report reads it along.
        string html;
        lock (_seasonHtml)
        {
            _seasonHtml.TryGetValue((showId, season), out html!);
        }

        if (string.IsNullOrEmpty(html))
        {
            html = await SeasonHtmlAsync(showId, season, cancellationToken).ConfigureAwait(false);
            lock (_seasonHtml)
            {
                if (_seasonHtml.Count >= MemoLimit)
                {
                    _seasonHtml.Clear();
                }

                _seasonHtml[(showId, season)] = html;
            }
        }

        var seiten = ParseEpisodePages(html);
        lock (_episodeLabels)
        {
            if (_seasonPages.Count >= MemoLimit)
            {
                _seasonPages.Clear();
            }

            _seasonPages[(showId, season)] = seiten;
        }

        return seiten;
    }

    /// <summary>
    /// F-M543: discards the remembered episode list of a season. Needed as soon as WE create an episode or a
    /// series — then the list we read before is no longer true.
    /// </summary>
    /// <param name="showId">Show id.</param>
    /// <param name="season">Season number.</param>
    /// <summary>
    /// F-M543: discards all remembered episode lists. Called after a creation, because then we
    /// do not know which season page is the new one.
    /// </summary>
    public void ClearSeasonMemos()
    {
        lock (_episodeLabels)
        {
            _seasonPages.Clear();
            _pageByEpisode.Clear();
        }

        lock (_seasonHtml)
        {
            _seasonHtml.Clear();
        }

        lock (_seasonLanguages)
        {
            _seasonLanguages.Clear();
        }
    }

    public void InvalidateSeasonPages(int showId, int season)
    {
        lock (_episodeLabels)
        {
            _seasonPages.Remove((showId, season));
            _seasonHtml.Remove((showId, season));
            _seasonLanguages.Remove((showId, season));
            foreach (var key in _pageByEpisode.Keys.Where(k => k.ShowId == showId && k.Season == season).ToList())
            {
                _pageByEpisode.Remove(key);
            }
        }
    }

    /// <summary>
    /// F-M480: parses the episode page ids out of a season page.
    /// </summary>
    /// <param name="html">The page source.</param>
    /// <returns>Page ids in page order, deduplicated.</returns>
    /// <summary>
    /// F-M995: one row of the season page — episode, episode page, count and the languages that exist.
    /// </summary>
    /// <param name="PageId">The id of the episode page.</param>
    /// <param name="Season">The season as the site writes it.</param>
    /// <param name="Episode">The episode as the site writes it.</param>
    /// <param name="Amount">The count the site names.</param>
    /// <param name="Languages">The languages of the flags (empty means: none).</param>
    public sealed record SeasonRow(
        int PageId, int Season, int Episode, int Amount, IReadOnlyList<string> Languages);

    /// <summary>
    /// F-M995: reads the season page row by row. Measured on 12.12.2026 on
    /// <c>/tvshow-4246-1.html</c>: one table row per episode with <c>1x08</c>, a link to
    /// <c>episode-87819.html</c>, a count and one flag per language
    /// (<c>images/flags/en.gif</c>); <c>blank.gif</c> is the empty slot and does not count.
    /// </summary>
    /// <param name="html">The season page.</param>
    /// <returns>The rows in the order of the site.</returns>
    public static IReadOnlyList<SeasonRow> ParseSeasonRows(string html)
    {
        var zeilen = new List<SeasonRow>();
        if (string.IsNullOrEmpty(html))
        {
            return zeilen;
        }

        foreach (Match zeile in Regex.Matches(html, "<tr[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.CultureInvariant))
        {
            string rumpf = zeile.Groups[1].Value;
            var seite = Regex.Match(rumpf, "episode-(\\d+)\\.html", RegexOptions.CultureInvariant);
            var nummer = Regex.Match(rumpf, ">(\\d+)x(\\d+)<", RegexOptions.CultureInvariant);
            if (!seite.Success || !nummer.Success)
            {
                continue;
            }

            if (!int.TryParse(seite.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seiteId)
                || !int.TryParse(nummer.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int staffel)
                || !int.TryParse(nummer.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int folge))
            {
                continue;
            }

            var anzahl = Regex.Match(rumpf, "<td>(\\d+)</td>", RegexOptions.CultureInvariant);
            int menge = anzahl.Success
                && int.TryParse(anzahl.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int gelesen)
                ? gelesen
                : 0;

            var sprachen = new List<string>();
            foreach (Match fahne in Regex.Matches(rumpf, "images/flags/([a-z]{2})\\.gif", RegexOptions.CultureInvariant))
            {
                string code = fahne.Groups[1].Value;
                if (!string.Equals(code, "blank", StringComparison.Ordinal) && !sprachen.Contains(code, StringComparer.Ordinal))
                {
                    sprachen.Add(code);
                }
            }

            zeilen.Add(new SeasonRow(seiteId, staffel, folge, menge, sprachen));
        }

        return zeilen;
    }

    /// <summary>
    /// F-M995: the season page itself — first from the store, otherwise from the site. It is the
    /// one-pager over all episodes and languages of a season (measured on 12.12.2026 on
    /// <c>/tvshow-4246-1.html</c>) and is therefore stored, not merely remembered.
    /// </summary>
    /// <param name="showId">The series.</param>
    /// <param name="season">The season.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The page as text (empty when it does not arrive).</returns>
    public async Task<string> SeasonHtmlAsync(int showId, int season, CancellationToken cancellationToken = default)
    {
        // F-M943: both readers (language report and episode list) share ONE fetch per run.
        lock (_seasonHtml)
        {
            if (_seasonHtml.TryGetValue((showId, season), out string? erinnert) && !string.IsNullOrEmpty(erinnert))
            {
                return erinnert;
            }
        }

        string seitenSchluessel = showId.ToString(CultureInfo.InvariantCulture) + "|" +
            season.ToString(CultureInfo.InvariantCulture);
        if (ApiSearchCache.TryGet(SeasonScope, seitenSchluessel, out string? abgelegt)
            && !string.IsNullOrEmpty(abgelegt))
        {
            Pipeline.LogUtil.Detail(Logger, "[Sub Scribe-Page] read hit {Scope} \"{Key}\" — {Bytes} B (F-M995)",
                SeasonScope, seitenSchluessel, abgelegt.Length);
            return abgelegt;
        }

        string url = string.Format(
            CultureInfo.InvariantCulture, "{0}/tvshow-{1}-{2}.html", BaseUrl, showId, season);
        string html = await GetStringAsync(url, null, cancellationToken).ConfigureAwait(false);
        Pipeline.LogUtil.Detail(Logger, "[Sub Scribe-Page] read miss {Scope} \"{Key}\" — asking the site (F-M995)",
            SeasonScope, seitenSchluessel);
        if (!string.IsNullOrEmpty(html))
        {
            ApiSearchCache.Put(SeasonScope, seitenSchluessel, html, SeasonPageLifetime);
            Pipeline.LogUtil.Detail(Logger, "[Sub Scribe-Page] write {Scope} \"{Key}\" — {Bytes} B, {Minutes} min (F-M995)",
                SeasonScope, seitenSchluessel, html.Length, (int)SeasonPageLifetime.TotalMinutes);
        }

        if (!string.IsNullOrEmpty(html))
        {
            lock (_seasonHtml)
            {
                if (_seasonHtml.Count >= MemoLimit)
                {
                    _seasonHtml.Clear();
                }

                _seasonHtml[(showId, season)] = html;
            }
        }

        return html;
    }

    /// <summary>
    /// F-M995: the rows of the season page — from the store, otherwise from the site.
    /// </summary>
    /// <param name="showId">The series.</param>
    /// <param name="season">The season.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The rows.</returns>
    public async Task<IReadOnlyList<SeasonRow>> SeasonRowsAsync(
        int showId, int season, CancellationToken cancellationToken = default)
    {
        string html = await SeasonHtmlAsync(showId, season, cancellationToken).ConfigureAwait(false);
        return ParseSeasonRows(html);
    }

    public static IReadOnlyList<int> ParseEpisodePages(string html)
    {
        var seen = new HashSet<int>();
        var ordered = new List<int>();
        if (string.IsNullOrEmpty(html))
        {
            return ordered;
        }

        foreach (Match m in EpisodeLink.Matches(html))
        {
            if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
                && seen.Add(id))
            {
                ordered.Add(id);
            }
        }

        return ordered;
    }

    /// <summary>
    /// F-M480: (season, episode) as the episode page states it in its heading.
    /// </summary>
    /// <param name="pageId">The episode page id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Season and episode, each 0 when the page does not say.</returns>
    public async Task<(int Season, int Episode)> EpisodeLabelAsync(
        int pageId, CancellationToken cancellationToken = default)
    {
        // F-M543: the heading of a page never changes — reading it once suffices for the run.
        lock (_episodeLabels)
        {
            if (_episodeLabels.TryGetValue(pageId, out var gemerkt))
            {
                return gemerkt;
            }
        }

        var html = await GetStringAsync(
            string.Format(CultureInfo.InvariantCulture, "{0}/episode-{1}.html", BaseUrl, pageId), null, cancellationToken)
            .ConfigureAwait(false);
        var label = ParseEpisodeLabel(html);
        if (label.Season > 0 || label.Episode > 0)
        {
            lock (_episodeLabels)
            {
                if (_episodeLabels.Count >= MemoLimit)
                {
                    _episodeLabels.Clear();
                }

                _episodeLabels[pageId] = label;
            }
        }

        return label;
    }

    /// <summary>
    /// F-M480: parses the "2x24" out of an episode page heading, falling back to the first such pair
    /// anywhere on the page (the heading markup has changed once already).
    /// </summary>
    /// <param name="html">The page source.</param>
    /// <returns>Season and episode, each 0 when the page does not say.</returns>
    public static (int Season, int Episode) ParseEpisodeLabel(string html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return (0, 0);
        }

        var m = EpisodeHeading.Match(html);
        if (!m.Success)
        {
            m = EpisodeHeadingLoose.Match(html);
        }

        if (!m.Success)
        {
            return (0, 0);
        }

        if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var season)
            && int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var episode))
        {
            return (season, episode);
        }

        return (0, 0);
    }

    /// <summary>
    /// F-M480: the subtitles offered for one episode page.
    /// </summary>
    /// <param name="pageId">The episode page id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The entries in page order.</returns>
    public async Task<IReadOnlyList<TvSubtitlesEntry>> EntriesAsync(
        int pageId, CancellationToken cancellationToken = default)
    {
        string url = string.Format(CultureInfo.InvariantCulture, "{0}/episode-{1}.html", BaseUrl, pageId);

        // F-M995: the season page can name an episode page that no longer exists. That is a
        // result ("this episode carries nothing") and not an outage — 404 means empty, everything else throws.
        string html;
        try
        {
            html = await GetStringAsync(url, null, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            Pipeline.LogUtil.Detail(Logger, "[Sub Scribe-Page] gone {Url} — the season page names a page the site no longer has (F-M995)", url);
            return Array.Empty<TvSubtitlesEntry>();
        }

        return ParseEntries(html);
    }

    /// <summary>
    /// F-M488 (operator order 15.11.2026): reads back which subtitle id our own upload got. The site
    /// does not answer the upload with an id, so the only honest way to know it is to look at the
    /// episode page afterwards and pick the entry that matches language and release.
    /// <para>
    /// Returns null when nothing matches — an id that was not seen is never invented, because the store
    /// would then vouch for a row that does not exist.
    /// </para>
    /// </summary>
    /// <param name="showName">Series name as the site spells it.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <param name="language">Two-letter language code.</param>
    /// <param name="release">The release name we uploaded under.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The subtitle id, or null.</returns>
    /// <summary>
    /// F-M533: files a "Report bad" for one subtitle on tvsubtitles.net. The form lives on
    /// <c>report_bad.php</c> (multipart, fields <c>message</c>, <c>go=1</c>, <c>sid</c>) and is the
    /// site's own reporting channel — there is no API and no public comment field.
    /// <para>
    /// The answer is read defensively: a 429 counts as "deferred" (the caller may keep the finding),
    /// a page without a thank-you counts as failed. Nothing here may break a run — the entry is
    /// dropped anyway.
    /// </para>
    /// </summary>
    /// <param name="subtitleId">The site's subtitle id (sid).</param>
    /// <param name="message">Report text.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Accepted, deferred (rate limited) or failed.</returns>
    public async Task<ScribeReportResult> ReportBadAsync(
        string subtitleId, string message, CancellationToken cancellationToken = default)
    {
        // F-M878: the same reason sentence as with SubDL — a missing parameter is no verdict of the site.
        if (string.IsNullOrWhiteSpace(subtitleId))
        {
            return new ScribeReportResult(ScribeReportOutcome.Failed, "no subtitle id — nothing was sent");
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            return new ScribeReportResult(ScribeReportOutcome.Failed, "no report text — nothing was sent");
        }

        string url = WithClient(BaseUrl + "/report_bad.php");
        using var content = new MultipartFormDataContent();
        content.Add(new StringContent(subtitleId.Trim()), "sid");
        content.Add(new StringContent("1"), "go");
        content.Add(new StringContent(message), "message");

        DebugTrace?.Invoke(SiteTrace.Call("POST", url));
        using var response = await _http.PostAsync(url, content, cancellationToken).ConfigureAwait(false);
        LastStatus = (int)response.StatusCode;
        DebugTrace?.Invoke(SiteTrace.Response("POST", url, LastStatus));

        if ((int)response.StatusCode == 429)
        {
            return new ScribeReportResult(ScribeReportOutcome.Busy, "HTTP 429");
        }

        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return new ScribeReportResult(
                ScribeReportOutcome.Failed, $"HTTP {(int)response.StatusCode}: {Kurz(body)}");
        }

        // The site confirms with its own sentence ("Thank you …"); anything else is no acceptance.
        return body.Contains("thank", StringComparison.OrdinalIgnoreCase)
            ? new ScribeReportResult(ScribeReportOutcome.Accepted)
            : new ScribeReportResult(
                ScribeReportOutcome.Failed, $"page without confirmation: {Kurz(body)}");
    }

    /// <summary>F-M878: a page in one line, so that the reason stays readable.</summary>
    /// <param name="body">The body of the answer.</param>
    /// <returns>The first 120 characters, line breaks turned into spaces.</returns>
    private static string Kurz(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "(empty body)";
        }

        string eine = body.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return eine.Length <= 120 ? eine : eine[..120] + "…";
    }

    public async Task<string?> FindUploadedIdAsync(
        string showName, int season, int episode, string language, string release,
        CancellationToken cancellationToken = default)
    {
        var showId = ResolveShow(await ShowsAsync(cancellationToken).ConfigureAwait(false), showName);
        if (showId is null)
        {
            return null;
        }

        var page = await FindEpisodePageAsync(showId.Value, season, episode, cancellationToken).ConfigureAwait(false);
        if (page is null)
        {
            return null;
        }

        var entries = await EntriesAsync(page.Value, cancellationToken).ConfigureAwait(false);

        // F-M502: both sides through the bridge — the code searched for may be ISO, the entry carries
        // the code of the flag. Only when one side stays unknown does the raw value apply.
        var wanted = SiteLanguage(language) ?? (language ?? string.Empty).Trim().ToLowerInvariant();
        foreach (var entry in entries)
        {
            var entryLanguage = SiteLanguage(entry.Language) ?? entry.Language.Trim().ToLowerInvariant();
            var sameLanguage = string.Equals(entryLanguage, wanted, StringComparison.Ordinal);
            var sameRelease = !string.IsNullOrWhiteSpace(release)
                && (string.Equals(entry.Release.Trim(), release.Trim(), StringComparison.OrdinalIgnoreCase)
                    || entry.Release.Contains(release.Trim(), StringComparison.OrdinalIgnoreCase));
            if (sameLanguage && sameRelease)
            {
                return entry.SubtitleId;
            }
        }

        return null;
    }

    /// <summary>
    /// F-M488: the episode page id for one episode — the season's pages are walked, because the page ids
    /// are NOT episode numbers (F-M480).
    /// </summary>
    /// <param name="showId">Show id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The page id, or null.</returns>
    public async Task<int?> FindEpisodePageAsync(
        int showId, int season, int episode, CancellationToken cancellationToken = default)
    {
        // F-M543: once found episode pages stay remembered; the headings of the candidates
        // previously cost one request per candidate per search.
        lock (_episodeLabels)
        {
            if (_pageByEpisode.TryGetValue((showId, season, episode), out var bekannt))
            {
                return bekannt;
            }
        }

        var pages = await EpisodePagesAsync(showId, season, cancellationToken).ConfigureAwait(false);
        foreach (var page in pages)
        {
            var label = await EpisodeLabelAsync(page, cancellationToken).ConfigureAwait(false);
            if (label.Season == season && label.Episode == episode)
            {
                lock (_episodeLabels)
                {
                    if (_pageByEpisode.Count >= MemoLimit)
                    {
                        _pageByEpisode.Clear();
                    }

                    _pageByEpisode[(showId, season, episode)] = page;
                }

                return page;
            }
        }

        return null;
    }

    /// <summary>
    /// F-M480: parses the entries of an episode page.
    /// <para>
    /// The language is NOT in the text — the only trustworthy carrier is the flag image, and it must be
    /// read per BLOCK (from one subtitle anchor up to the next), because a bare search finds the flag of
    /// the following entry and mislabels the current one. Entries without a flag are skipped: an entry
    /// whose language is unknown cannot be matched against a target language.
    /// </para>
    /// </summary>
    /// <param name="html">The page source.</param>
    /// <returns>The entries in page order.</returns>
    public static IReadOnlyList<TvSubtitlesEntry> ParseEntries(string html)
    {
        var entries = new List<TvSubtitlesEntry>();
        if (string.IsNullOrEmpty(html))
        {
            return entries;
        }

        var anchors = SubtitleAnchor.Matches(html);
        for (var i = 0; i < anchors.Count; i++)
        {
            var start = anchors[i].Index;
            var end = i + 1 < anchors.Count ? anchors[i + 1].Index : html.Length;
            var block = html.Substring(start, end - start);

            var flag = Flag.Match(block);
            if (!flag.Success)
            {
                continue;
            }

            var rip = RipCell.Match(block);
            var release = ReleaseCell.Match(block);
            var age = AgeCell.Match(block);
            entries.Add(new TvSubtitlesEntry(
                anchors[i].Groups[1].Value,
                flag.Groups[1].Value.ToLowerInvariant(),
                rip.Success ? rip.Groups[1].Value.Trim() : string.Empty,
                release.Success ? release.Groups[1].Value.Trim() : string.Empty,
                age.Success ? age.Groups[1].Value.Trim() : string.Empty,
                HiMark.IsMatch(block)));
        }

        return entries;
    }

    /// <summary>
    /// F-M480: the file name behind the download link. It is not in the link — the download page builds
    /// it in JavaScript from numbered fragments, which are concatenated in order.
    /// </summary>
    /// <param name="html">The source of <c>/download-&lt;id&gt;.html</c>.</param>
    /// <returns>The path under the site root, e.g. <c>files/Sample Series_2x24_HDTV.GRP.en.zip</c>,
    /// or null when the page carries no fragment.</returns>
    public static string? ParseDownloadFileName(string html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return null;
        }

        var fragments = JsNameFragment.Matches(html).Select(m => m.Groups[1].Value).ToArray();
        if (fragments.Length == 0)
        {
            return null;
        }

        var name = string.Concat(fragments);
        return name.Length == 0 ? null : name;
    }

    /// <summary>
    /// F-M480: is this payload a ZIP already? The site serves the archive straight from the download
    /// URL in one of its two shapes; the local header ("PK\u0003\u0004") is what tells them apart
    /// without trusting a content type the site does not always set.
    /// </summary>
    /// <param name="payload">The bytes that came back.</param>
    /// <returns>True for a ZIP archive.</returns>
    public static bool IsZip(byte[] payload) =>
        payload is { Length: > 4 } && payload[0] == 0x50 && payload[1] == 0x4B
        && payload[2] == 0x03 && payload[3] == 0x04;

    /// <summary>
    /// F-M480: fetches one subtitle and returns the first <c>.srt</c> out of the ZIP.
    /// <para>
    /// The bytes are handed over UNTOUCHED: the site serves UTF-8 next to cp1250, cp1251, cp1253,
    /// cp1254 and cp1256 depending on the language, and guessing here would repeat the codepage defect
    /// that made Russian, Greek and Arabic unreadable in the library on 15.11.2026. Decoding is the
    /// pipeline's business, not the transport's.
    /// </para>
    /// </summary>
    /// <param name="subtitleId">The entry's subtitle id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The member name inside the ZIP and the raw bytes.</returns>
    public async Task<(string Name, byte[] Data)> DownloadAsync(
        string subtitleId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(subtitleId))
        {
            throw new ArgumentException("subtitle id missing", nameof(subtitleId));
        }

        var subtitlePage = string.Format(
            CultureInfo.InvariantCulture, "{0}/subtitle-{1}.html", BaseUrl, subtitleId);
        var downloadPage = string.Format(
            CultureInfo.InvariantCulture, "{0}/download-{1}.html", BaseUrl, subtitleId);

        // Two GETs, in the site's own order: the download page expects the subtitle page as referer.
        await GetStringAsync(subtitlePage, null, cancellationToken).ConfigureAwait(false);
        var answer = await GetBytesAsync(downloadPage, subtitlePage, cancellationToken).ConfigureAwait(false);

        // F-M480, measured 15.11.2026: the download URL answers in TWO shapes depending on how the
        // request arrives — sometimes the "wait a second" page whose file name sits in JavaScript,
        // sometimes the ZIP itself. Both are handled from the bytes that actually came back instead of
        // assuming one shape and failing on the other.
        byte[] zip;
        if (IsZip(answer))
        {
            zip = answer;
        }
        else
        {
            var name = ParseDownloadFileName(Encoding.UTF8.GetString(answer))
                ?? throw new InvalidOperationException(
                    "the download page carried neither a ZIP nor a file name in its script (tvsubtitles.net)");
            var url = BaseUrl + "/" + Uri.EscapeUriString(name).Replace("?", "%3F", StringComparison.Ordinal);
            zip = await GetBytesAsync(url, downloadPage, cancellationToken).ConfigureAwait(false);
        }

        using var stream = new MemoryStream(zip, writable: false);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var member = archive.Entries.FirstOrDefault(e => e.Name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                "no .srt inside the ZIP (tvsubtitles.net): " + string.Join(", ", archive.Entries.Take(3).Select(e => e.Name)));

        using var entryStream = await member.OpenAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        await entryStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        return (member.Name, buffer.ToArray());
    }

    /// <summary>
    /// F-M662 (operator instruction 21.11.2026: "prefer season packs from tvst and cache them as well",
    /// "Also search tvst regular and hi"): the season archive of ONE language.
    /// <para>
    /// Measured 21.11.2026 on Sample Show S02: <c>/subtitle-3234-2-en.html</c> ("Download subtitles for
    /// Sample Show season 2 (season 2 episode 1-10)") carries the link <c>download-3234-2-en.html</c>,
    /// which answers with a redirect to <c>/files/seasons/Sample Show - season 2.en.zip</c> — 610.807 B,
    /// 27 members for 9 episodes. BOTH sides are inside that ONE archive, told apart by <c>.HI.</c>
    /// in the member name, so no source needs two separate season packs.
    /// </para>
    /// <para>
    /// The season page is fetched first because the download page only answers with the cookie that
    /// page sets — without it the site replies "your browser cookies are disabled".
    /// </para>
    /// </summary>
    /// <param name="showId">The site's show id (<c>tvshow-&lt;id&gt;.html</c>).</param>
    /// <param name="season">Season number.</param>
    /// <param name="language">The site's two/three letter language code, e.g. <c>en</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The archive bytes, or null when the site carries no pack for this language.</returns>
    public async Task<byte[]?> DownloadSeasonArchiveAsync(
        int showId, int season, string language, CancellationToken cancellationToken = default)
    {
        if (showId <= 0 || season <= 0 || string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        string lang = language.Trim().ToLowerInvariant();
        string page = string.Format(
            CultureInfo.InvariantCulture, "{0}/subtitle-{1}-{2}-{3}.html", BaseUrl, showId, season, lang);

        // F-M678: the download page requires a cookie that the season page sets; without a session
        // it answers with 171 bytes "Your request could not be served … cookies disabled". The
        // shared HttpClient of this client holds no cookies, which is why stage 1 delivered nothing for EVERY
        // language and the single route of the episode page had to step in. The cookies of the
        // season page are therefore read from its Set-Cookie headers and sent along on the download
        // — via the SAME client, so that the fetch stays in the same handler.
        var staffel = await GetWithCookiesAsync(page, null, null, cancellationToken).ConfigureAwait(false);
        var html = Encoding.UTF8.GetString(staffel.Body);
        if (string.IsNullOrEmpty(html))
        {
            return null;
        }

        string? link = null;
        foreach (Match m in SeasonDownload.Matches(html))
        {
            if (m.Groups[2].Value.Equals(lang, StringComparison.OrdinalIgnoreCase))
            {
                link = m.Groups[1].Value;
                break;
            }
        }

        if (link == null)
        {
            // F-M942: THIS is the statement of the site itself — "there is no season ZIP here for this
            // language". All other null outcomes of this method are translation or
            // network troubles and are NOT remembered.
            LastSeasonArchiveMissingOnSite = true;
            return null;
        }

        string downloadPage = BaseUrl + "/" + Uri.EscapeUriString(link);
        var answer = (await GetWithCookiesAsync(downloadPage, page, staffel.Cookies, cancellationToken).ConfigureAwait(false)).Body;
        if (IsZip(answer))
        {
            return answer;
        }

        var name = ParseDownloadFileName(Encoding.UTF8.GetString(answer));
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        string url = BaseUrl + "/" + Uri.EscapeUriString(name).Replace("?", "%3F", StringComparison.Ordinal);
        var zip = (await GetWithCookiesAsync(url, downloadPage, staffel.Cookies, cancellationToken).ConfigureAwait(false)).Body;
        return IsZip(zip) ? zip : null;
    }

    /// <summary>
    /// F-M662: splits a season archive into its episodes, keeping the two sides apart.
    /// <para>
    /// Member names look like <c>Sample Show - 2x05 - Episode Title.WEB.GRP.HI.en.srt</c> — the episode
    /// number sits between the dashes, the language is the last token before <c>.srt</c>, and
    /// <c>.HI.</c> marks the hearing-impaired side. A Hindi file would be named <c>…​.hi.srt</c> and
    /// therefore never matches <c>.hi.</c> (the trailing dot is what separates the two).
    /// </para>
    /// </summary>
    /// <param name="zip">The archive bytes.</param>
    /// <returns>One entry per <c>.srt</c> member, in archive order.</returns>
    public static IReadOnlyList<TvSubtitlesPackFile> ReadSeasonArchive(byte[] zip)
    {
        var files = new List<TvSubtitlesPackFile>();
        if (!IsZip(zip))
        {
            return files;
        }

        using var stream = new MemoryStream(zip, writable: false);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            // F-M724 (24.11.2026): read the member through the shared fold — a styled episode marker
            // ("ꜱ01ᴇ05", "Ｓ０１Ｅ０３") would otherwise look like an entry without a number and be
            // dropped from the pack, and a styled extension ("．ｓｒｔ") hid the file altogether.
            // Nothing is stored folded: the name in the record stays the one in the archive.
            var memberName = TextFold.Normalize(entry.Name);
            if (!memberName.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var number = PackMember.Match(memberName);
            if (!number.Success)
            {
                continue;
            }

            var language = PackLanguage.Match(memberName);
            using var member = entry.Open();
            using var buffer = new MemoryStream();
            member.CopyTo(buffer);
            files.Add(new TvSubtitlesPackFile(
                entry.Name,
                int.Parse(number.Groups[1].Value, CultureInfo.InvariantCulture),
                int.Parse(number.Groups[2].Value, CultureInfo.InvariantCulture),
                language.Success ? language.Groups[1].Value.ToLowerInvariant() : string.Empty,
                PackHi.IsMatch(memberName),
                buffer.ToArray()));
        }

        return files;
    }

    /// <summary>
    /// F-M663 (21.11.2026): ONE fetch per (series, season, language) per run.
    /// <para>
    /// The run asks for every episode INDIVIDUALLY (<c>SearchAsync</c> per medium), but the ZIP applies to the
    /// whole season: for Sample Show S02 that is 9 episodes at 610,807 B each for the same 27 files. The
    /// memo holds the READ entries including bytes, so that both the next episode (search) and
    /// the fetch of a hit cost no second request.
    /// </para>
    /// <para>
    /// A failure is remembered AS WELL (empty list plus reason): "one fetch per season and language" applies
    /// even when it goes wrong — otherwise each of the nine episodes would knock again at a page that
    /// has already not answered.
    /// </para>
    /// </summary>
    // F-M768 (operator 26.11.2026: "Drop the memo entirely"): there is NO memo any more. Neither bytes
    // nor names are held: every call reads the season ZIP from the store on disk (or
    // fetches it ONCE) and unpacks it. What that costs is one read plus unpacking — no
    // request. A failure is not remembered; it is retried on the next call.

    /// <summary>
    /// F-M663: why the season ZIP of the last requested (series, season, language) was not usable
    /// — null when it was read. Only for the log line of the run; nothing throws here.
    /// </summary>
    public string? LastSeasonPackError { get; private set; }

    /// <summary>
    /// F-M942: whether the last grab at the season ZIP failed because the SITE carries no ZIP for this
    /// language — only then is a marker worthwhile.
    /// </summary>
    public bool LastSeasonArchiveMissingOnSite { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the season ZIP read last came from the store instead of
    /// a fetch (F-M998). A hit costs neither request nor quota and therefore does not count
    /// as a download — the engine passes the marker on to its result.
    /// </summary>
    public bool LastSeasonArchiveFromCache { get; private set; }

    /// <summary>
    /// F-M943: the language codes the season page carries PER EPISODE as a reference
    /// (<c>episode-77929-en.html</c>, <c>subtitle-512-8-de.html</c>). The overview is thereby the
    /// statement about which languages this season carries at all.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex LanguageLink = new(
        "(?:episode|subtitle)-\\d+(?:-\\d+)?-([a-z]{2,3})\\.html",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// F-M943: per season the languages its overview names — read once per run.
    /// </summary>
    private readonly Dictionary<(int ShowId, int Season), HashSet<string>> _seasonLanguages = new();

    /// <summary>
    /// F-M943: the season page itself, fetched once per run. Two readers need it — the episode list
    /// (F-M543) and the language report — and both should get the same answer from ONE fetch.
    /// </summary>
    private readonly Dictionary<(int ShowId, int Season), string> _seasonHtml = new();

    /// <summary>
    /// F-M942: the memo of the run — (series, season, language) → until when the attempt counts as
    /// hopeless. It lives only as long as this client, i.e. for one run; the deadline
    /// for the next run sits in <see cref="ArchiveDiskCache.TryGetSeasonMiss"/>.
    /// </summary>
    private readonly Dictionary<string, DateTime> _seasonMiss = new(StringComparer.Ordinal);

    /// <summary>
    /// F-M942: how long a season failure is remembered. Null means "only within this run"
    /// — that is the case with Manual/Never, where there is no cadence a deadline could hang on.
    /// </summary>
    public TimeSpan SeasonMissTtl { get; set; }

    /// <summary>
    /// F-M944: the reporter of this source. Without it every request stays invisible; it is set by
    /// the engine, which holds the client anyway.
    /// </summary>
    public Microsoft.Extensions.Logging.ILogger? Logger { get; set; }


    /// <summary>
    /// F-M663: the entries of the season ZIP of one language. Empty when the site carries no ZIP for this
    /// language or it is not readable; the reason then sits in
    /// <see cref="LastSeasonPackError"/>.
    /// <para>
    /// F-M665/F-M768: the ZIP lies in <see cref="ArchiveDiskCache"/> — the store every engine
    /// uses —, under its own key space per source (<see cref="ArchiveKey.ForTvstSeason"/>) and
    /// under the deadline and the size limit that apply to the whole store. A hit is
    /// read, not fetched: a run that has already paid for the season does not pay for it again
    /// in the next one. A memo no longer exists — every call reads from the store and unpacks.
    /// </para>
    /// <para>
    /// NOTHING is thrown except a real cancellation: stage 1 is a shortcut, not a must —
    /// if it fails, the single route of the episode page continues.
    /// </para>
    /// </summary>
    /// <param name="showId">The site's show id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="language">The site's language code, e.g. <c>en</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>One entry per <c>.srt</c> member; empty when there is no usable archive.</returns>
    /// <summary>
    /// F-M1090: the index of a season ZIP, read once. Measured on 17.12.2026: 2,630 questions
    /// to this source in one run, and EVERY one read the whole ZIP from disk and unpacked it
    /// again — the only item that explains the peak of +340 MB on download. Held is only
    /// the LIST of entries (name, season, episode, language, HI), not the bytes and not the
    /// text: a few KB per season instead of tens of MB per question.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<TvSubtitlesPackEntry>> PackIndex = new();

    /// <summary>
    /// F-M1090: the index applies per client. Two clients (test, rebuild of the source) share no
    /// entry — otherwise a foreign client would answer the question without ever having seen the page.
    /// </summary>
    private readonly string _indexScope = Guid.NewGuid().ToString("N")[..8];

    /// <summary>F-M1090: how many season indices are held at most.</summary>
    private const int PackIndexLimit = 128;

    /// <summary>
    /// F-M1094: the bytes of the season ZIP read last. The index (F-M1090) saves the unpacking
    /// during the search, but <see cref="DownloadPackMemberAsync"/> fetches the ZIP from
    /// disk again per episode — measured on 17.12.2026: 26 reads for 3 containers in one run over 10 episodes.
    /// Held are at most four containers up to 4 MB, released at the end of the run.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> PackBytes = new();
    private const int PackBytesLimit = 4;
    private const int PackBytesCeiling = 4 * 1024 * 1024;

    /// <summary>
    /// F-M1090: releases the held season indices. Called at the end of the run so that nothing
    /// stays behind between two runs.
    /// </summary>
    public static void ResetPackIndex()
    {
        PackIndex.Clear();
        PackBytes.Clear(); // F-M1094
    }

    /// <summary>F-M1094: holds one container in memory, capped and without errors towards the outside.</summary>
    private void MerkeBytes(string? schluessel, byte[]? bytes)
    {
        if (schluessel is null || bytes is null || bytes.Length == 0 || bytes.Length > PackBytesCeiling)
        {
            return;
        }

        if (PackBytes.Count >= PackBytesLimit)
        {
            PackBytes.Clear();
        }

        PackBytes[_indexScope + "|" + schluessel] = bytes;
    }

    public async Task<IReadOnlyList<TvSubtitlesPackEntry>> SeasonPackAsync(
        int showId, int season, string language, CancellationToken cancellationToken = default)
    {
        string lang = (language ?? string.Empty).Trim().ToLowerInvariant();

        // F-M1090: the same grab is made a hundred times in one run — the index stands after the
        // first time.
        string indexKey = string.Format(CultureInfo.InvariantCulture, "{0}|{1}|{2}|{3}", _indexScope, showId, season, lang);
        if (PackIndex.TryGetValue(indexKey, out IReadOnlyList<TvSubtitlesPackEntry>? bekannt))
        {
            LastSeasonPackError = null;
            return bekannt;
        }

        // F-M768: no memo, no memory. The bytes come from the store (or from ONE fetch)
        // and are released again after unpacking; held is only the list the caller
        // needs right now.
        IReadOnlyList<TvSubtitlesPackEntry> files = Array.Empty<TvSubtitlesPackEntry>();
        string? fehler = null;

        // F-M943: NOT up front. A grab that carries should cost no more fetch than before — the
        // overview is asked only when the grab stayed empty, and then answers whether it is worth
        // carrying on at all.

        byte[]? zip = await SeasonArchiveAsync(showId, season, lang, cancellationToken).ConfigureAwait(false);
        if (zip is null)
        {
            fehler = LastSeasonPackError ?? "die Staffelseite trug keine ZIP fuer " + lang;
        }
        else
        {
            try
            {
                var mitglieder = ReadSeasonArchive(zip);
                if (mitglieder.Count == 0)
                {
                    fehler = "die ZIP (" + zip.Length.ToString(CultureInfo.InvariantCulture) + " B) trug keinen lesbaren .srt-Eintrag";
                }
                else
                {
                    files = mitglieder
                        .Select(m => new TvSubtitlesPackEntry(m.Name, m.Season, m.Episode, m.Language, m.HearingImpaired))
                        .ToList();
                }
            }
            catch (Exception ex)
            {
                // F-M663: broken ZIP, half an answer, whatever — ONE line of reason, no abort.
                fehler = ex.GetType().Name + ": " + ex.Message;
            }
        }

        LastSeasonPackError = fehler;
        if (fehler is null && files.Count > 0)
        {
            if (PackIndex.Count >= PackIndexLimit)
            {
                PackIndex.Clear(); // simple and capped — a run rarely needs more than a handful
            }

            PackIndex[indexKey] = files;
        }

        return files;
    }

    /// <summary>
    /// F-M766: the bytes of the season ZIP — from the disk cache, otherwise ONE fetch. Nothing is held:
    /// the caller reads what it needs, and the bytes are released afterwards.
    /// </summary>
    /// <param name="showId">The site's show id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="language">Language code, already lower-cased.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The archive bytes, or null with the reason in <see cref="LastSeasonPackError"/>.</returns>
    private async Task<byte[]?> SeasonArchiveAsync(
        int showId, int season, string language, CancellationToken cancellationToken)
    {
        // F-M665: own key space per source, formed from what determines the fetch — series,
        // season, language. Which source delivered is recorded in the prefix, not in the directory.
        string? schluessel = ArchiveKey.ForTvstSeason(showId, season, language);
        LastSeasonArchiveMissingOnSite = false;
        LastSeasonArchiveFromCache = false;

        // F-M1094: the container is already in memory — no disk access, no unpacking.
        if (schluessel is not null && PackBytes.TryGetValue(_indexScope + "|" + schluessel, out byte[]? gehalten))
        {
            LastSeasonArchiveFromCache = true;
            return gehalten;
        }

        try
        {
            if (_archives is not null
                && _archives.TryGet(schluessel, out byte[]? gespeichert)
                && gespeichert is { Length: > 0 })
            {
                // Hit: the bytes come from disk, NO request goes out. And an old
                // marker is thereby settled (F-M942).
                VergissSeasonMiss(schluessel);
                LastSeasonArchiveFromCache = true;
                MerkeBytes(schluessel, gespeichert); // F-M1094
                return gespeichert;
            }

            // F-M942: then the marker. If it says here "the season carries no ZIP for this language",
            // that costs NO request — exactly the 132 page fetches of a run that said the same.
            if (SeasonMissGilt(schluessel, out DateTime gemerktBis))
            {
                Pipeline.LogUtil.Detail(Logger, "[Sub Scribe-TVST] Merker trifft \"{Key}\" bis {Bis} (F-M944)",
                    schluessel, gemerktBis);
                LastSeasonPackError =
                    "die Staffelseite trug keine ZIP fuer " + language
                    + " (gemerkt bis " + gemerktBis.ToLocalTime().ToString("dd.MM. HH:mm", CultureInfo.InvariantCulture)
                    + " Uhr, F-M942)";
                return null;
            }

            Pipeline.LogUtil.Detail(Logger, "[Sub Scribe-TVST] kein Merker fuer \"{Key}\" — Frist {Ttl} (F-M944)",
                schluessel, SeasonMissTtl);

            // F-M943 (e) (operator instruction 09.12.2026: "First see what is there, then access it"): the
            // overview first. If it does not name the language, the season ZIP is not even
            // requested — no grab at a button the site itself does not carry.
            if (!await SeasonCarriesLanguageAsync(showId, season, language, cancellationToken).ConfigureAwait(false))
            {
                MerkeSeasonMiss(schluessel);
                return null;
            }

            byte[]? zip = await DownloadSeasonArchiveAsync(showId, season, language, cancellationToken).ConfigureAwait(false);

            // Only a successful fetch is stored. A failure does NOT land on disk.
            if (zip is not null)
            {
                _archives?.Put(schluessel, zip);
                VergissSeasonMiss(schluessel);
                return zip;
            }

            // F-M942: "the site carries no ZIP for this language" is a statement and is
            // remembered — a network error or an unreadable ZIP is not.
            if (LastSeasonArchiveMissingOnSite)
            {
                MerkeSeasonMiss(schluessel);
                return null;
            }

            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LastSeasonPackError = "keine Antwort der Seite (Client-Timeout)";
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // F-M663: broken ZIP, half an answer, whatever — ONE line of reason, no abort.
            LastSeasonPackError = ex.GetType().Name + ": " + ex.Message;
            return null;
        }
    }

    /// <summary>
    /// F-M944 (operator instruction 09.12.2026: "Should I build this one diagnostic line"): one line per
    /// request this source makes — with the path and the id. Without it, it cannot be
    /// told whether a season was asked again or only the episode list was read.
    /// </summary>
    /// <param name="ziel">The full address.</param>
    private void LogSeite(string ziel)
    {
        if (Logger is null)
        {
            return;
        }

        string pfad = ziel;
        int pos = ziel.IndexOf(".net", StringComparison.OrdinalIgnoreCase);
        if (pos >= 0)
        {
            pfad = ziel[(pos + 4)..];
        }

        string art = pfad switch
        {
            _ when pfad.Contains("download-", StringComparison.Ordinal) => "ZIP-Knopf",
            _ when pfad.StartsWith("/subtitle-", StringComparison.Ordinal) => "Staffelseite",
            _ when pfad.StartsWith("/tvshow-", StringComparison.Ordinal) => "Uebersicht",
            _ when pfad.StartsWith("/episode-", StringComparison.Ordinal) => "Folgenseite",
            _ when pfad.Contains("search", StringComparison.Ordinal) => "Seriensuche",
            _ => "andere",
        };

        Pipeline.LogUtil.Detail(Logger, "[Sub Scribe-TVST] {Art} {Pfad} (F-M944)", art, pfad);
    }

    /// <summary>
    /// F-M943 (operator instruction 09.12.2026: "If it is not even listed at tvst in the
    /// overview"): which languages does this season carry at all? The season page carries them PER EPISODE
    /// as its own references (<c>episode-77929-en.html</c>) — ONE look at the page the run fetches for
    /// the episode list anyway answers the question for all episodes and all languages.
    /// <para>
    /// Measured on "The Middle" season 8: the overview names only <c>en</c> (24 episodes) and <c>fr</c>
    /// (23) — German does not appear. The run still asked 44 times for the German season ZIP.
    /// </para>
    /// <para>
    /// An empty set means "the page was not readable" and blocks NOTHING: then the grab itself
    /// decides, as before.
    /// </para>
    /// </summary>
    /// <param name="showId">The site's show id.</param>
    /// <param name="season">The season number.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Site language codes named by the season overview, empty when unreadable.</returns>
    public async Task<IReadOnlySet<string>> SeasonLanguagesAsync(
        int showId, int season, CancellationToken cancellationToken = default)
    {
        if (showId <= 0 || season <= 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        lock (_seasonLanguages)
        {
            if (_seasonLanguages.TryGetValue((showId, season), out var gemerkt))
            {
                return gemerkt;
            }
        }

        string html;
        lock (_seasonHtml)
        {
            _seasonHtml.TryGetValue((showId, season), out html!);
        }

        if (string.IsNullOrEmpty(html))
        {
            var url = string.Format(
                CultureInfo.InvariantCulture, "{0}/tvshow-{1}-{2}.html", BaseUrl, showId, season);
            html = await GetStringAsync(url, null, cancellationToken).ConfigureAwait(false);
            lock (_seasonHtml)
            {
                if (_seasonHtml.Count >= MemoLimit)
                {
                    _seasonHtml.Clear();
                }

                _seasonHtml[(showId, season)] = html;
            }
        }

        var sprachen = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(html))
        {
            foreach (Match m in LanguageLink.Matches(html))
            {
                sprachen.Add(m.Groups[1].Value.ToLowerInvariant());
            }
        }

        lock (_seasonLanguages)
        {
            if (_seasonLanguages.Count >= MemoLimit)
            {
                _seasonLanguages.Clear();
            }

            _seasonLanguages[(showId, season)] = sprachen;
        }

        return sprachen;
    }

    /// <summary>
    /// F-M943: does the overview of this season carry the language? If it is not readable, the
    /// answer is "yes" — then the grab itself decides, never a gap in a page.
    /// </summary>
    /// <param name="showId">The site's show id.</param>
    /// <param name="season">The season number.</param>
    /// <param name="language">Site language code, already lower-cased.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when the language appears, or when the overview could not be read.</returns>
    public async Task<bool> SeasonCarriesLanguageAsync(
        int showId, int season, string language, CancellationToken cancellationToken = default)
    {
        var sprachen = await SeasonLanguagesAsync(showId, season, cancellationToken).ConfigureAwait(false);
        if (sprachen.Count == 0)
        {
            return true;
        }

        string gesucht = (language ?? string.Empty).Trim().ToLowerInvariant();
        bool da = sprachen.Contains(gesucht);
        if (!da)
        {
            // The reason for the line of the run — set in ONE place, so that season ZIP and
            // episode page carry the same sentence (F-M943).
            LastSeasonPackError = "die Uebersicht dieser Staffel fuehrt kein " + gesucht + " (F-M943)";
        }

        return da;
    }

    /// <summary>
    /// F-M942: does the note "no ZIP for this language" still apply to this item? Both stores are
    /// asked — the memo of the run first (no disk access), then the disk.
    /// </summary>
    /// <param name="schluessel">Archive key of the season ZIP.</param>
    /// <param name="bis">Until when the note applies.</param>
    /// <returns>True when the attempt is still known to be pointless.</returns>
    private bool SeasonMissGilt(string? schluessel, out DateTime bis)
    {
        bis = default;
        if (string.IsNullOrEmpty(schluessel))
        {
            return false;
        }

        if (_seasonMiss.TryGetValue(schluessel, out DateTime lauf) && lauf > DateTime.UtcNow)
        {
            bis = lauf;
            return true;
        }

        if (_archives is not null
            && _archives.TryGetSeasonMiss(schluessel, out DateTime platte)
            && platte > DateTime.UtcNow)
        {
            bis = platte;
            // The disk note moves into the memo of the run: the next episode of the same season
            // should not read the disk again.
            _seasonMiss[schluessel] = platte;
            return true;
        }

        return false;
    }

    /// <summary>
    /// F-M942: remembers a failure. The deadline is <see cref="SeasonMissTtl"/> — the cadence of the
    /// entry minus three hours, which the run sets. If it is null (Manual/Never: there is no
    /// cadence), the note applies only to this run.
    /// </summary>
    /// <param name="schluessel">Archive key of the season ZIP.</param>
    private void MerkeSeasonMiss(string? schluessel)
    {
        if (string.IsNullOrEmpty(schluessel))
        {
            return;
        }

        DateTime bis = SeasonMissTtl > TimeSpan.Zero
            ? DateTime.UtcNow + SeasonMissTtl
            : DateTime.MaxValue;
        _seasonMiss[schluessel] = bis;

        if (SeasonMissTtl > TimeSpan.Zero)
        {
            _archives?.RememberSeasonMiss(schluessel, bis);
        }
    }

    /// <summary>
    /// F-M942: removes the note as soon as a ZIP is present after all.
    /// </summary>
    /// <param name="schluessel">Archive key of the season ZIP.</param>
    private void VergissSeasonMiss(string? schluessel)
    {
        if (string.IsNullOrEmpty(schluessel))
        {
            return;
        }

        _seasonMiss.Remove(schluessel);
        _archives?.ForgetSeasonMiss(schluessel);
    }

    /// <summary>
    /// F-M663: ONE member of the remembered season ZIP, without a second request — the hit of stage 1
    /// carries only its number in the archive, the bytes lie in the memo.
    /// </summary>
    /// <param name="showId">The site's show id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="language">The site's language code.</param>
    /// <param name="index">Position in <see cref="SeasonPackAsync"/>'s list.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The member name and its raw bytes.</returns>
    public async Task<(string Name, byte[] Data)> DownloadPackMemberAsync(
        int showId, int season, string language, int index, CancellationToken cancellationToken = default)
    {
        string lang = (language ?? string.Empty).Trim().ToLowerInvariant();
        var eintraege = await SeasonPackAsync(showId, season, lang, cancellationToken).ConfigureAwait(false);
        if (index < 0 || index >= eintraege.Count)
        {
            throw new InvalidOperationException(
                "the season archive carries no member #" + index.ToString(CultureInfo.InvariantCulture)
                + " (" + eintraege.Count.ToString(CultureInfo.InvariantCulture) + " available, tvsubtitles.net)");
        }

        // F-M766: the bytes are NOT in the memo. They come from the disk cache (or from exactly
        // one fetch) and are read here, not held. The lookup is by name, because the
        // memo only knows that; the position serves as fallback when an archive has been re-sorted.
        string gesucht = eintraege[index].Name;
        byte[]? zip = await SeasonArchiveAsync(showId, season, lang, cancellationToken).ConfigureAwait(false);
        if (zip is null)
        {
            throw new InvalidOperationException(
                "the season archive is not readable any more (" + (LastSeasonPackError ?? "kein Grund") + ", tvsubtitles.net)");
        }

        IReadOnlyList<TvSubtitlesPackFile> mitglieder;
        try
        {
            mitglieder = ReadSeasonArchive(zip);
        }
        catch (Exception ex)
        {
            // F-M663: broken ZIP — name the reason, do not throw; the single route continues.
            throw new InvalidOperationException(
                "the season archive is not readable (" + ex.GetType().Name + ": " + ex.Message + ", tvsubtitles.net)", ex);
        }

        var treffer = mitglieder.FirstOrDefault(m => string.Equals(m.Name, gesucht, StringComparison.Ordinal))
            ?? (index < mitglieder.Count ? mitglieder[index] : null);
        if (treffer is null)
        {
            throw new InvalidOperationException(
                "the season archive carries no member \"" + gesucht + "\" (tvsubtitles.net)");
        }

        return (treffer.Name, treffer.Data);
    }

    /// <summary>
    /// F-M481/F-M574: the comment of an upload. Ids and extra, nothing else — the client tag
    /// formerly built here (product name plus running version) was dropped on 20.11.2026: it
    /// was sent by no site, and F-M641 forbids version and client name in the comment.
    /// </summary>
    /// <param name="tmdbId">The TMDb id, when known.</param>
    /// <param name="imdbId">The IMDb id, when known.</param>
    /// <param name="extra">Optional text, placed after the ids.</param>
    /// <returns>The comment line, e.g. <c>TMDb: 1422 / IMDb: tt1442464</c>.</returns>
    public static string Comment(long? tmdbId, string? imdbId, string? extra = null)
    {
        // F-M574: there is ONE comment builder (Api.Endpoints.UploadComment). This version stays for
        // callers without a title and delivers the same spelling: ids, then the extra, no client tag.
        return Api.Endpoints.UploadComment.Movie(
            imdbId, tmdbId?.ToString(CultureInfo.InvariantCulture), extra, 0);
    }

    /// <summary>
    /// F-M480/F-M481: builds the upload form's field list and validates it against what the page
    /// accepts. Nothing is sent here.
    /// </summary>
    /// <param name="showId">The show id from <see cref="ShowsAsync"/> — 0 is not accepted (see remarks).</param>
    /// <param name="season">1–22.</param>
    /// <param name="episode">0–100.</param>
    /// <param name="language">A code from <see cref="Languages"/>.</param>
    /// <param name="fileName">File name sent in the part; must end in .srt or .zip.</param>
    /// <param name="data">The bytes of the subtitle.</param>
    /// <param name="rip">A value from <see cref="Rips"/>, empty allowed.</param>
    /// <param name="release">Free text (release group), empty allowed.</param>
    /// <param name="tmdbId">TMDb id — the comment carries the ids, so at least one id is required.</param>
    /// <param name="imdbId">IMDb id.</param>
    /// <param name="commentExtra">Optional trailing comment text.</param>
    /// <param name="doubleEpisode">True for a double episode ("double"=1).</param>
    /// <param name="hearingImpaired">True for the SDH variant ("hi"=1).</param>
    /// <returns>The finished upload payload.</returns>
    /// <remarks>
    /// The site's select has a "0 = none" entry; an upload with tvshow=0 is filed under no series at
    /// all and cannot be found again, so 0 is refused here. The AUTHOR field is deliberately not part
    /// of the payload: the operator asked for it to stay empty, and an absent multipart part is the only
    /// way to guarantee that whatever the page pre-fills is not overridden.
    /// </remarks>
    public static TvSubtitlesUpload BuildUpload(
        int showId,
        int season,
        int episode,
        string language,
        string fileName,
        byte[] data,
        string? rip = null,
        string? release = null,
        long? tmdbId = null,
        string? imdbId = null,
        string? commentExtra = null,
        bool doubleEpisode = false,
        bool hearingImpaired = false,
        string? showTitle = null,
        string? episodeTitle = null,
        int year = 0)
    {
        var problems = Problems(showId, season, episode, language, fileName, data, rip, tmdbId, imdbId);
        if (problems.Count > 0)
        {
            // F-M498: the text checks the whole payload, not showId — the parameter name stood
            // wrong and attached itself to every message ("rip must be one of … (Parameter 'showId')").
            throw new ArgumentException(string.Join("; ", problems), "upload");
        }

        // F-M574: three lines — ids, episode with series and episode title, year.
        var comment = Api.Endpoints.UploadComment.Series(
            imdbId, tmdbId?.ToString(CultureInfo.InvariantCulture), season, episode,
            showTitle, episodeTitle, year);
        return Payload(
            showId, season, episode, SiteLanguage(language)!, rip, release, comment,
            doubleEpisode, hearingImpaired, fileName, data);
    }

    /// <summary>
    /// F-M641 (operator requirement 20.11.2026): the upload of a SEASON PACK to the same address
    /// (<c>/add1.php</c>). The season slot of the site is <c>episode=0</c> — its pack page is called
    /// <c>episode-&lt;show&gt;-&lt;season&gt;.html</c>, so 0 is the season and not an episode. Sent
    /// is ONE zip with the episode SRTs; <c>release</c> carries the pack name, the comment the
    /// season line (<see cref="Api.Endpoints.UploadComment.Season"/>). Version and client name appear
    /// nowhere in the comment.
    /// <para>
    /// A pack is always exactly one language and one variant: <paramref name="hearingImpaired"/> applies
    /// to the WHOLE container. <c>hi</c> is therefore only sent along when the pack is exclusively HI —
    /// HI and non-HI are never mixed, the caller forms a separate package per (language, variant).
    /// </para>
    /// </summary>
    /// <param name="showId">The show id from <see cref="ShowsAsync"/> — 0 is not accepted.</param>
    /// <param name="season">1–22.</param>
    /// <param name="language">A code from <see cref="Languages"/> (ISO codes are mapped).</param>
    /// <param name="fileName">File name sent in the part; must end in .zip — a pack is a container.</param>
    /// <param name="data">The bytes of the zip.</param>
    /// <param name="rip">A value from <see cref="Rips"/>, empty allowed.</param>
    /// <param name="release">The pack name — required, it is the page's only name for the container.</param>
    /// <param name="tmdbId">TMDb id — the comment carries the ids, so at least one id is required.</param>
    /// <param name="imdbId">IMDb id.</param>
    /// <param name="hearingImpaired">True only when EVERY member of the pack is SDH.</param>
    /// <param name="showTitle">Series title for the comment line.</param>
    /// <param name="year">Year of first broadcast, 0 when unknown.</param>
    /// <returns>The finished upload payload.</returns>
    public static TvSubtitlesUpload BuildSeasonPack(
        int showId,
        int season,
        string language,
        string fileName,
        byte[] data,
        string? rip = null,
        string? release = null,
        long? tmdbId = null,
        string? imdbId = null,
        bool hearingImpaired = false,
        string? showTitle = null,
        int year = 0)
    {
        var problems = Problems(showId, season, 0, language, fileName, data, rip, tmdbId, imdbId);

        // F-M641: the site puts into the season slot whatever arrives as a file. A single .srt there
        // would be an episode without an episode number — which is why a non-zip is a refusal here and not a
        // silent mis-store.
        var name = string.IsNullOrWhiteSpace(fileName) ? string.Empty : fileName.Trim();
        if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add("a season pack is one .zip — the season slot takes the container, not a single .srt");
        }

        if (string.IsNullOrWhiteSpace(release))
        {
            problems.Add("a season pack needs the pack name in the release field");
        }

        if (problems.Count > 0)
        {
            throw new ArgumentException(string.Join("; ", problems), "upload");
        }

        // F-M641: the season line instead of the episode — "IMDb: … / TMDb: … — S02: series — 2025".
        var comment = Api.Endpoints.UploadComment.Season(
            imdbId, tmdbId?.ToString(CultureInfo.InvariantCulture), season, showTitle, year);
        return Payload(
            showId, season, 0, SiteLanguage(language)!, rip, release, comment,
            doubleEpisode: false, hearingImpaired, fileName, data);
    }

    /// <summary>
    /// F-M641: the episode numbers contained in a pack zip — read from the names of the entries
    /// (<c>…S01E03…</c>), ascending and without duplicates. The pack row in the store writes them along;
    /// what the zip does not name is not guessed (then the list stays empty).
    /// </summary>
    /// <param name="zip">The container's bytes.</param>
    /// <returns>The episode numbers, ascending.</returns>
    public static IReadOnlyList<int> EpisodesInZip(byte[]? zip)
    {
        if (zip is null || zip.Length == 0)
        {
            return Array.Empty<int>();
        }

        try
        {
            using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
            var numbers = new SortedSet<int>();
            foreach (var entry in archive.Entries)
            {
                // F-M724 (24.11.2026): same fold as the download side — "Ｓ０１Ｅ０３.srt" is E3.
                var treffer = EpisodeInName.Match(TextFold.Fold(entry.FullName));
                if (treffer.Success
                    && int.TryParse(
                        treffer.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out int episode))
                {
                    numbers.Add(episode);
                }
            }

            return numbers.ToList();
        }
        catch (InvalidDataException)
        {
            // No readable zip: the episode list stays empty, the upload continues. The numbers
            // are an addition to the row, not a condition for the upload.
            return Array.Empty<int>();
        }
    }

    /// <summary>F-M641: the episode in a file name of a pack — <c>S01E03</c>, season unused.</summary>
    private static readonly Regex EpisodeInName = new(
        "[sS][0-9]{1,2}[eE]([0-9]{1,4})", RegexOptions.CultureInvariant);

    /// <summary>
    /// F-M480/F-M641: the checks that apply equally to single and pack upload — one
    /// place, so that a pack does not get past a check the single episode has to pass.
    /// </summary>
    private static List<string> Problems(
        int showId, int season, int episode, string language, string fileName, byte[] data,
        string? rip, long? tmdbId, string? imdbId)
    {
        var problems = new List<string>();
        if (showId <= 0)
        {
            problems.Add("show id must come from the show list (0 = no series is refused)");
        }

        if (season < 1 || season > MaxSeason)
        {
            problems.Add("season must be 1.." + MaxSeason.ToString(CultureInfo.InvariantCulture));
        }

        if (episode < 0 || episode > MaxEpisode)
        {
            problems.Add("episode must be 0.." + MaxEpisode.ToString(CultureInfo.InvariantCulture));
        }

        // F-M502: the check runs via the bridge, not via the table — an ISO code
        // (gre, cze, chi, jpn, deu …) or a code with region (pt-BR) is pulled onto the code of the site.
        // What the bridge does not know is unknown and is not guessed.
        if (SiteLanguage(language) is null)
        {
            problems.Add("language must be one of the site's codes (ISO codes are mapped): " +
                string.Join(", ", Languages.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        }

        var ripValue = rip ?? string.Empty;
        if (!Rips.Contains(ripValue))
        {
            problems.Add("rip must be one of: " + string.Join(", ", Rips.Where(r => r.Length > 0)));
        }

        if (tmdbId is null && string.IsNullOrWhiteSpace(imdbId))
        {
            problems.Add("tmdb or imdb id required — the comment field carries them");
        }

        if (data is null || data.Length == 0)
        {
            problems.Add("subtitle file is empty");
        }

        var name = string.IsNullOrWhiteSpace(fileName) ? "subtitle.srt" : fileName.Trim();
        if (!name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add("file name must end in .srt or .zip");
        }

        return problems;
    }

    /// <summary>
    /// F-M480/F-M641: the field list of an upload in the order of the form. Single and pack
    /// share it — the only difference is the episode number (0 for the pack) and the comment.
    /// </summary>
    private static TvSubtitlesUpload Payload(
        int showId, int season, int episode, string siteLanguage, string? rip, string? release,
        string comment, bool doubleEpisode, bool hearingImpaired, string? fileName, byte[] data)
    {
        var ripValue = rip ?? string.Empty;
        var name = string.IsNullOrWhiteSpace(fileName) ? "subtitle.srt" : fileName.Trim();
        var fields = new List<KeyValuePair<string, string>>
        {
            new("tvshow", showId.ToString(CultureInfo.InvariantCulture)),
            new("season", season.ToString(CultureInfo.InvariantCulture)),
            new("episode", episode.ToString(CultureInfo.InvariantCulture)),
            new("lang", siteLanguage),
            new("rip", ripValue),
            new("release", release?.Trim() ?? string.Empty),
            new("comment", comment),
            new("go", "1"),
        };

        if (doubleEpisode)
        {
            fields.Add(new KeyValuePair<string, string>("double", "1"));
        }

        if (hearingImpaired)
        {
            // F-M498: "hi" is a checkbox with value="1" in the form (read off the
            // real /add.html on 15.11.2026). An unchecked box is not sent at all —
            // therefore here only on true, and never "hi=0": the site knows no counterpart.
            fields.Add(new KeyValuePair<string, string>("hi", "1"));
        }

        // F-M502: the language of the entry comes from the flag and is already a site code; the
        // code searched for, by contrast, may be ISO ("gre"). Both therefore run through the same bridge —
        // otherwise the read-back would not find an entry the upload has just created.
        return new TvSubtitlesUpload(
            fields, name, data,
            Languages[siteLanguage].Name, Languages[siteLanguage].Iso3);
    }

    /// <summary>
    /// F-M480: builds the payload that creates a new show (<c>/add-tvshow1.php</c>). The page itself asks
    /// to check first — "Before adding new TV-Show please check if it already exist" — so a caller
    /// resolves the name through <see cref="ResolveShow"/> before it gets here.
    /// <para>
    /// F-M516 (read off the real <c>/add-tvshow.php</c> on 16.11.2026): the field list is
    /// <c>name</c>, <c>year_s</c> (maxlength 4), <c>seasons</c> (maxlength 2), <c>go</c> — in this
    /// order, the form has no more fields (no comment, no id, no captcha).
    /// The submit button carries <b>no</b> name and therefore does not go along; sent is
    /// <c>multipart/form-data</c>, because the form declares exactly that as <c>enctype</c>.
    /// </para>
    /// <para>
    /// F-M501: the season count is limited to <see cref="MaxSeason"/> (1–22), because the site knows exactly that
    /// many — its selection field offers 1..22. The former limit 1..100 was our own check
    /// and let through a value that the form silently pulls to its last entry:
    /// a series with 30 seasons would have been created as a 22-season series.
    /// </para>
    /// </summary>
    /// <param name="name">The show name.</param>
    /// <param name="year">Year of first broadcast, four digits.</param>
    /// <param name="seasons">Number of seasons, 1–22 (the page's own range).</param>
    /// <returns>The finished form payload.</returns>
    public static TvSubtitlesAddShow BuildAddShow(string name, int year, int seasons)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length < 2)
        {
            problems.Add("name missing");
        }

        if (year < 1900 || year > 2100)
        {
            problems.Add("year must be four digits (1900..2100)");
        }

        if (seasons < 1 || seasons > MaxSeason)
        {
            problems.Add("seasons must be 1.." + MaxSeason.ToString(CultureInfo.InvariantCulture));
        }

        if (problems.Count > 0)
        {
            throw new ArgumentException(string.Join("; ", problems), nameof(name));
        }

        var fields = new List<KeyValuePair<string, string>>
        {
            new("name", name.Trim()),
            new("year_s", year.ToString(CultureInfo.InvariantCulture)),
            new("seasons", seasons.ToString(CultureInfo.InvariantCulture)),
            new("go", "1"),
        };

        return new TvSubtitlesAddShow(fields);
    }

    /// <summary>
    /// F-M516: does the confirmation of the creation stand in this page? Measured on 16.11.2026 it reads
    /// `<c>&lt;div class="subtitle2"&gt;&lt;b&gt;TV-Show has been added. Thank you.&lt;/b&gt;&lt;/div&gt;</c>`;
    /// the form itself stands on the same page, so the message is the only marker.
    /// </summary>
    /// <param name="html">The answer of the site (or the page behind the redirect).</param>
    /// <returns>True when the site confirms the creation.</returns>
    public static bool AddShowConfirmed(string? html) =>
        !string.IsNullOrEmpty(html)
        && html.Contains(AddShowThanksText, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// F-M516: what the answer to a create POST means — and what it does NOT mean.
    /// <para>
    /// Exactly one case is proven: <b>success</b> = <c>HTTP 302</c> with an empty body and
    /// <c>Location: /add-tvshow.php?done=yes</c> (where "TV-Show has been added. Thank you." then stands).
    /// If the caller follows the redirect, the same marker arrives as text — both routes are
    /// recognised (target URL or text).
    /// </para>
    /// <para>
    /// NOT proven is the answer to "does it exist already" and to a refusal: that would have needed a
    /// second send, and a creation on this site cannot be undone. Therefore only
    /// SUCCESS is claimed here. Everything else is <see cref="TvstAddShowOutcome.Unclear"/> or —
    /// on an error status — <see cref="TvstAddShowOutcome.Refused"/>; the truth about the
    /// result is supplied by the series itself (search/list), never by the wording.
    /// </para>
    /// </summary>
    /// <param name="status">The HTTP status, null when nothing was sent.</param>
    /// <param name="location">The <c>Location</c> header, in case the redirect was not followed.</param>
    /// <param name="finalUrl">The address where the answer actually landed.</param>
    /// <param name="text">The text of the answer, tags removed.</param>
    /// <returns>One of the values from <see cref="TvstAddShowOutcome"/>.</returns>
    public static string ClassifyAddShow(int? status, string? location, string? finalUrl, string? text)
    {
        if (status is null)
        {
            return TvstAddShowOutcome.Unclear;
        }

        if (status < 400)
        {
            var created = Mentions(location, AddShowDoneMarker)
                || Mentions(finalUrl, AddShowDoneMarker)
                || AddShowConfirmed(text);
            return created ? TvstAddShowOutcome.Created : TvstAddShowOutcome.Unclear;
        }

        return TvstAddShowOutcome.Refused;
    }

    private static bool Mentions(string? value, string marker) =>
        !string.IsNullOrEmpty(value) && value.Contains(marker, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// F-M516: sends the "create show" form — the bytes are the form's own fields, in the form's own
    /// order (<c>name</c>, <c>year_s</c>, <c>seasons</c>, <c>go</c>), as <c>multipart/form-data</c>,
    /// because that is the <c>enctype</c> the form declares. A dry run builds the same body and sends
    /// nothing.
    /// <para>
    /// The answer is <b>classified</b>, not believed: see <see cref="ClassifyAddShow"/>. An
    /// id stands in no answer — it comes from <see cref="SearchShowsAsync"/> or
    /// <see cref="ShowsAsync"/>, and the caller decides both.
    /// </para>
    /// </summary>
    /// <param name="addShow">The payload from <see cref="BuildAddShow"/>.</param>
    /// <param name="dryRun">True (default) builds the body and sends nothing.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>What the site answered, and what that answer means.</returns>
    public async Task<TvSubtitlesAddShowResult> AddShowAsync(
        TvSubtitlesAddShow addShow, bool dryRun = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(addShow);
        var (body, boundary) = BuildFieldBody(addShow.Fields);
        if (dryRun)
        {
            return new TvSubtitlesAddShowResult(
                false, null, null, null, null, body.Length, TvstAddShowOutcome.DryRun);
        }

        var ziel = WithClient(AddShowPostUrl);
        using var request = new HttpRequestMessage(HttpMethod.Post, ziel);
        request.Headers.Referrer = new Uri(AddShowFormUrl);
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType =
            System.Net.Http.Headers.MediaTypeHeaderValue.Parse("multipart/form-data; boundary=" + boundary);

        // F-M522: a real add changes the list, so the remembered copy is stale from here on. A dry run
        // never gets this far, which keeps the rule "a dry run changes nothing" intact.
        _showsCache = null;

        // F-M543: the same for the episode lists — a created series brings new season pages.
        ClearSeasonMemos();

        DebugTrace?.Invoke(SiteTrace.Call("POST", ziel));
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        LastStatus = (int)response.StatusCode;
        DebugTrace?.Invoke(SiteTrace.Response("POST", ziel, LastStatus));
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var plain = TagStripper.Replace(Regex.Replace(text, "\\s+", " ", RegexOptions.CultureInvariant), " ").Trim();
        var status = (int)response.StatusCode;
        var location = response.Headers.Location?.ToString();
        var finalUrl = response.RequestMessage?.RequestUri?.ToString();
        return new TvSubtitlesAddShowResult(
            true, status, location, finalUrl, plain, body.Length,
            ClassifyAddShow(status, location, finalUrl, plain));
    }

    /// <summary>
    /// F-M480: sends the upload. Without <paramref name="dryRun"/> false nothing leaves the process —
    /// the body is built either way, so a dry run measures exactly what a real one would send.
    /// </summary>
    /// <param name="upload">The payload from <see cref="BuildUpload"/>.</param>
    /// <param name="dryRun">True (default) builds the body and sends nothing.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The result, including the byte count and the response text.</returns>
    public Task<TvSubtitlesUploadResult> UploadAsync(
        TvSubtitlesUpload upload, bool dryRun = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upload);
        var (body, boundary) = BuildUploadBody(upload);
        return SendAsync(BaseUrl + "/add1.php", BaseUrl + "/add.html", body, boundary, dryRun, cancellationToken);
    }

    /// <summary>
    /// F-M516: builds the multipart body of an upload and hands back the boundary with it. Exposed so a
    /// suite can assert the exact bytes without a network call.
    /// </summary>
    /// <param name="upload">The payload.</param>
    /// <returns>The body and its boundary.</returns>
    public static (byte[] Body, string Boundary) BuildUploadBody(TvSubtitlesUpload upload)
    {
        ArgumentNullException.ThrowIfNull(upload);
        var boundary = "----sub-scribe" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        using var buffer = new MemoryStream();

        void Write(string text) => buffer.Write(Encoding.UTF8.GetBytes(text));

        foreach (var field in upload.Fields)
        {
            Write("--" + boundary + "\r\n");
            Write("Content-Disposition: form-data; name=\"" + field.Key + "\"\r\n\r\n");
            Write(field.Value + "\r\n");
        }

        Write("--" + boundary + "\r\n");
        Write("Content-Disposition: form-data; name=\"upfile\"; filename=\"" + upload.FileName + "\"\r\n");
        Write("Content-Type: application/octet-stream\r\n\r\n");
        buffer.Write(upload.Data, 0, upload.Data.Length);
        Write("\r\n");
        Write("--" + boundary + "--\r\n");

        return (buffer.ToArray(), boundary);
    }

    private static (byte[] Body, string Boundary) BuildFieldBody(IReadOnlyList<KeyValuePair<string, string>> fields)
    {
        var boundary = "----sub-scribe" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        using var buffer = new MemoryStream();
        foreach (var field in fields)
        {
            buffer.Write(Encoding.UTF8.GetBytes(
                "--" + boundary + "\r\nContent-Disposition: form-data; name=\"" + field.Key + "\"\r\n\r\n"
                + field.Value + "\r\n"));
        }

        buffer.Write(Encoding.UTF8.GetBytes("--" + boundary + "--\r\n"));
        return (buffer.ToArray(), boundary);
    }

    private async Task<TvSubtitlesUploadResult> SendAsync(
        string url,
        string referer,
        byte[] body,
        string boundary,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        if (dryRun)
        {
            return new TvSubtitlesUploadResult(false, null, null, body.Length, boundary);
        }

        var ziel = WithClient(url);
        using var request = new HttpRequestMessage(HttpMethod.Post, ziel);
        request.Headers.Referrer = new Uri(referer);
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType =
            System.Net.Http.Headers.MediaTypeHeaderValue.Parse("multipart/form-data; boundary=" + boundary);

        DebugTrace?.Invoke(SiteTrace.Call("POST", ziel));
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        LastStatus = (int)response.StatusCode;
        DebugTrace?.Invoke(SiteTrace.Response("POST", ziel, LastStatus));
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var plain = TagStripper.Replace(Regex.Replace(text, "\\s+", " ", RegexOptions.CultureInvariant), " ");
        return new TvSubtitlesUploadResult(
            true, (int)response.StatusCode, plain.Trim(), body.Length, boundary);
    }

    /// <summary>
    /// F-M537 (operator order 16.11.2026: "Then let us simply send the client along to tvst.
    /// Does not hurt, does it?"): the client identifies itself on EVERY request to the site, as a query
    /// parameter <c>client=sub-scribe-&lt;assembly version&gt;</c> — the same idea as SubDL's
    /// <c>&amp;client=</c> (F-M343), only here the site has no API and no documented parameter.
    /// <para>
    /// Measured live on 16.11.2026 before this went in: the parameter changes nothing that matters.
    /// <c>download-&lt;id&gt;.html</c> answered byte-identical, <c>search2.php</c> and the episode and
    /// subtitle pages differed only in their own language-switch links, which echo the query string
    /// back to us, and a POST to <c>add1.php</c> with and without the parameter answered the same
    /// (HTTP 200, empty body). PHP reads <c>$_POST</c>/<c>$_FILES</c>, so an unknown query parameter
    /// on a POST is ignored — nothing about the upload changes.
    /// </para>
    /// <para>
    /// The User-Agent carries the same product name and version, so the site sees the client in the
    /// header AND in its request log even where a proxy strips headers.
    /// </para>
    /// </summary>
    public static string SiteClientQuery { get; } =
        "sub-scribe-" + (typeof(TvSubtitlesClient).Assembly.GetName().Version?.ToString() ?? "0.0.0.0");

    /// <summary>
    /// F-M537: appends <see cref="SiteClientQuery"/> to a request URL. One place, so every call of this
    /// client — page, search, download chain, report, upload — carries the name without a call site
    /// having to remember it.
    /// </summary>
    /// <param name="url">The URL as built by the caller.</param>
    /// <returns>The URL with the client parameter appended.</returns>
    public static string WithClient(string url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return url;
        }

        var separator = url.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        return url + separator + "client=" + SiteClientQuery;
    }

    private async Task<string> GetStringAsync(string url, string? referer, CancellationToken cancellationToken)
    {
        var bytes = await GetBytesAsync(url, referer, cancellationToken).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }

    private async Task<byte[]> GetBytesAsync(string url, string? referer, CancellationToken cancellationToken)
    {
        var ziel = WithClient(url);
        using var request = new HttpRequestMessage(HttpMethod.Get, ziel);
        if (!string.IsNullOrEmpty(referer))
        {
            request.Headers.Referrer = new Uri(referer);
        }

        DebugTrace?.Invoke(SiteTrace.Call("GET", ziel));
        LogSeite(ziel);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        LastStatus = (int)response.StatusCode;
        DebugTrace?.Invoke(SiteTrace.Response("GET", ziel, LastStatus));
        response.EnsureSuccessStatusCode();
        // F-M968: a limit instead of unthrottled reading.
        return await BodyLimit.ReadAsync(response, BodyLimit.SingleSubtitle, cancellationToken).ConfigureAwait(false)
               ?? throw new IOException("file larger than " + BodyLimit.Describe(BodyLimit.SingleSubtitle));
    }

    /// <summary>
    /// F-M678: the same GET as <see cref="GetBytesAsync"/>, but it returns the cookies the
    /// answer has set and sends supplied cookies along — the season ZIP is only available
    /// when the cookies of the season page go along.
    /// </summary>
    /// <param name="url">Absolute URL.</param>
    /// <param name="referer">Referer to send, or <c>null</c>.</param>
    /// <param name="cookies">Cookie header from the previous step, or <c>null</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The body and the cookie header the answer carries.</returns>
    private async Task<(byte[] Body, string Cookies)> GetWithCookiesAsync(
        string url, string? referer, string? cookies, CancellationToken cancellationToken)
    {
        var ziel = WithClient(url);
        using var request = new HttpRequestMessage(HttpMethod.Get, ziel);
        if (!string.IsNullOrEmpty(referer))
        {
            request.Headers.Referrer = new Uri(referer);
        }

        if (!string.IsNullOrEmpty(cookies))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookies);
        }

        DebugTrace?.Invoke(SiteTrace.Call("GET", ziel));
        LogSeite(ziel);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        LastStatus = (int)response.StatusCode;
        DebugTrace?.Invoke(SiteTrace.Response("GET", ziel, LastStatus));
        response.EnsureSuccessStatusCode();
        // F-M968: a limit instead of unthrottled reading.
        var body = await BodyLimit.ReadAsync(response, BodyLimit.Pack, cancellationToken).ConfigureAwait(false)
                   ?? throw new IOException("archive larger than " + BodyLimit.Describe(BodyLimit.Pack));

        var jar = new List<string>();
        if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (var raw in setCookies)
            {
                var pair = raw.Split(';')[0];
                if (pair.Contains('=', StringComparison.Ordinal))
                {
                    jar.Add(pair);
                }
            }
        }

        return (body, string.Join("; ", jar));
    }
}

/// <summary>
/// F-M480: one subtitle offered on an episode page.
/// </summary>
/// <param name="SubtitleId">The id used by <c>/subtitle-&lt;id&gt;.html</c> and <c>/download-&lt;id&gt;.html</c>.</param>
/// <param name="Language">The site's language code, taken from the flag image.</param>
/// <param name="Rip">The rip cell's text, empty when the entry has none.</param>
/// <param name="Release">The release cell's text, empty when the entry has none.</param>
/// <param name="Age">The timestamp the page shows, as written.</param>
/// <param name="HearingImpaired">F-M662: the entry carries the site's ear icon (<c>images/hi.png</c>).</param>
/// <summary>
/// F-M1151: one row of the site's years table — the series' name and its years.
/// </summary>
/// <param name="Name">The name as the site writes it.</param>
/// <param name="First">The first air year (the left number of "2000-2006", or the year itself).</param>
/// <param name="Last">The last air year; equal to <paramref name="First"/> for a series still running.</param>
public sealed record ShowYears(string Name, int First, int Last);

/// <summary>
/// F-M1151: one entry of a series page.
/// </summary>
public sealed record TvSubtitlesEntry(
    string SubtitleId, string Language, string Rip, string Release, string Age, bool HearingImpaired = false);

/// <summary>
/// F-M662: one member of a tvsubtitles season archive.
/// </summary>
/// <param name="Name">The member name as written in the archive.</param>
/// <param name="Season">Season number read from the member name.</param>
/// <param name="Episode">Episode number read from the member name.</param>
/// <param name="Language">Language code from the member name's last token, e.g. <c>en</c>.</param>
/// <param name="HearingImpaired">The member carries the <c>.HI.</c> marker.</param>
/// <param name="Data">The subtitle bytes, untouched.</param>
public sealed record TvSubtitlesPackFile(
    string Name, int Season, int Episode, string Language, bool HearingImpaired, byte[] Data);

/// <summary>
/// F-M766: an entry of the season ZIP as the MEMO carries it — name and numbers, no bytes.
/// <see cref="TvSubtitlesPackFile"/> remains the entry with content, but only comes into being for the duration
/// of one call.
/// </summary>
public sealed record TvSubtitlesPackEntry(
    string Name, int Season, int Episode, string Language, bool HearingImpaired);

/// <summary>
/// F-M480: a finished upload payload — the form's fields, the file and the two derived names.
/// </summary>
/// <param name="Fields">The form fields in the order the page sends them.</param>
/// <param name="FileName">The file name in the multipart part.</param>
/// <param name="Data">The subtitle bytes.</param>
/// <param name="LanguageName">The language as the page spells it.</param>
/// <param name="Iso3">The three-letter code used in file names.</param>
public sealed record TvSubtitlesUpload(
    IReadOnlyList<KeyValuePair<string, string>> Fields, string FileName, byte[] Data, string LanguageName, string Iso3);

/// <summary>
/// F-M480: the "create show" payload.
/// </summary>
/// <param name="Fields">The form fields (name, year_s, seasons, go).</param>
public sealed record TvSubtitlesAddShow(IReadOnlyList<KeyValuePair<string, string>> Fields);

/// <summary>
/// F-M516: what the site answered to a creation — raw and interpreted.
/// </summary>
/// <param name="Sent">False in a dry run; then nothing went out.</param>
/// <param name="Status">The HTTP status, null in a dry run.</param>
/// <param name="Location">The <c>Location</c> header (the measured success answer is a 302 to it).</param>
/// <param name="FinalUrl">The address where the answer landed — the success page when the redirect was followed.</param>
/// <param name="Response">The response text without tags, null in a dry run.</param>
/// <param name="BodyBytes">The size of the body that was sent (or would be).</param>
/// <param name="Outcome">One of the values from <see cref="TvstAddShowOutcome"/>.</param>
public sealed record TvSubtitlesAddShowResult(
    bool Sent, int? Status, string? Location, string? FinalUrl, string? Response, int BodyBytes, string Outcome);

/// <summary>
/// F-M516: the three outcomes of a creation that the site can prove — the client claims no more.
/// </summary>
public static class TvstAddShowOutcome
{
    /// <summary>The site has confirmed the creation (302 to <c>?done=yes</c> or its text).</summary>
    public const string Created = "created";

    /// <summary>The site answered with an error status — nothing is proven as created.</summary>
    public const string Refused = "refused";

    /// <summary>No proof in the answer: neither confirmed nor refused. The series decides, not the text.</summary>
    public const string Unclear = "unclear";

    /// <summary>The dry run: the body was built, nothing was sent.</summary>
    public const string DryRun = "dry-run";
}

/// <summary>
/// F-M480: what an upload did — or what it would have sent, in a dry run.
/// </summary>
/// <param name="Sent">False in a dry run; nothing left the process.</param>
/// <param name="Status">The HTTP status, null in a dry run.</param>
/// <param name="Response">The response text with tags and whitespace collapsed, null in a dry run.</param>
/// <param name="BodyBytes">The size of the multipart body that was (or would be) sent.</param>
/// <param name="Boundary">The multipart boundary used.</param>
public sealed record TvSubtitlesUploadResult(
    bool Sent, int? Status, string? Response, int BodyBytes, string Boundary);
