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
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Pipeline;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// TM-14 (Etappe 1, 15.11.2026): the moviesubtitles.org client — the THIRD source, and the one that
/// only serves films. Like tvsubtitles.net the site has no API: <c>/api.php</c>, <c>/sitemap.xml</c>,
/// <c>/rss.xml</c> answer 302 to <c>/</c>, <c>/login.php</c>/<c>/panel.php</c>/<c>/upload.php</c> as well.
/// Everything runs over HTML and the site's own forms.
/// <para>
/// The path is the site's own navigation (measured 15.11.2026, see <c>docs/MOVIESUBTITLES.md</c>):
/// <c>movies-&lt;A..Z|0&gt;.html</c> (the film list) or <c>search.php?q=</c> or
/// <c>add.php?filter=</c> → <c>movie-&lt;id&gt;.html</c> (entries, grouped by language) →
/// <c>subtitle-&lt;id&gt;.html</c> (rip, release, file name, parts) → <c>download-&lt;id&gt;.html</c>
/// (302 with a RELATIVE <c>Location</c>) → <c>files/&lt;…&gt;.zip</c>.
/// </para>
/// <para>
/// WHAT THIS CLASS IS AND IS NOT: it is the source's method surface — resolve, list, fetch, download,
/// build an upload, send an upload, create a film. The DOWNLOAD side is wired since TM-14 (Etappe 2a):
/// <see cref="Endpoints.MovieSubtitlesDownloadEndpoint"/> uses <see cref="FindMovieAsync"/>,
/// <see cref="MovieAsync"/> and <see cref="DownloadAsync"/>, the movie number lives in
/// <c>FileEntity.MsubMovieId</c>, and the source has its two switches. The UPLOAD side is wired since
/// TM-14 (Etappe 2b): <see cref="Endpoints.MovieSubtitlesUploadEndpoint"/> builds the form out of
/// <see cref="BuildUpload"/> and hands it to <see cref="UploadAsync"/>. CREATING A FILM is built since
/// TM-16: <see cref="BuildAddMovie"/>/<see cref="AddMovieAsync"/> post <c>add-movie.php</c>, and
/// <see cref="CheckForAddAsync"/> is the one search that both resolves and guards against a duplicate.
/// </para>
/// <para>
/// WHAT STAYS UNPROVEN: the site's RESPONSE to a POST (<c>add.php</c> as well as
/// <c>add-movie.php</c>) — it is not interpreted but looked up. And the language mapping is
/// still not proven against the real site; as long as that holds, the condition applies: "before we
/// upload wrong languages, we upload nothing", and the source's upload switch remains the lock.
/// </para>
/// <para>
/// Every parser is static and takes the HTML as a string, so the suite under
/// <c>scripts/tests/moviesubtitles</c> drives them with the pages the site really served instead of the
/// live site.
/// </para>
/// </summary>
public sealed class MovieSubtitlesClient
{
    /// <summary>The site root. https only — the http endpoint redirects (301) to <c>https://www.</c>.</summary>
    public const string BaseUrl = "https://www.moviesubtitles.org";

    /// <summary>SR-37: the shelf key for the site's film lists (letter list, search, upload filter).</summary>
    public const string MovieListScope = "page:msub:list";

    /// <summary>SR-37: one hour — a list only changes when the site adds a film, not by the minute.</summary>
    public static readonly TimeSpan MovieListLifetime = TimeSpan.FromHours(1);



    /// <summary>
    /// SR-15: the site's language table lives with the source (<c>Sources.Msub.MsubLanguages</c>). Here
    /// only the bridge remains for the callers that hold the fetch in hand anyway.
    /// </summary>
    public static IReadOnlyDictionary<string, MovieSubtitlesLanguage> Languages =>
        Sources.Msub.MsubLanguages.Site;

    /// <summary>
    /// SR-15: the conversion itself lives with the source — the fetch only passes it on.
    /// </summary>
    /// <param name="code">A language code, in any spelling.</param>
    /// <returns>An abbreviation of the site, or null.</returns>
    public static string? SiteLanguage(string? code) => Sources.Msub.MsubLanguages.ToSite(code);

    /// <summary>
    /// TM-14: the rip select of the upload form, in the form's own order, plus the empty value — nine
    /// values and the empty one. It is NOT the tvsubtitles.net list (<c>WEB HDTV HEVC DVDRip DVDSCR
    /// BDRip BluRay</c>): <c>HDRip</c>, <c>BrRip</c>, <c>WEBRip</c> and <c>WEB-DL</c> exist only here,
    /// <c>HDTV</c>, <c>HEVC</c> and <c>DVDSCR</c> only there. A shared table would send a value the form
    /// silently stores as empty.
    /// </summary>
    public static readonly IReadOnlyList<string> Rips =
        new[] { "DVDRip", "BluRay", "BrRip", "BDRip", "HDRip", "WEB", "WEBRip", "WEB-DL", string.Empty };

    /// <summary>
    /// TM-14: pull the quality statement of a file name onto a rip value of THIS site — source
    /// before codec, first match wins.
    /// <para>
    /// THE DIFFERENCE FROM <see cref="TvSubtitlesClient.RipFromQuality"/> IS DELIBERATE: there the
    /// mapping ends at <c>HEVC</c>, because the site's select offers <c>HEVC</c>. Here it knows no
    /// codec — and therefore there is also NO codec fallback here: <c>x265</c> alone yields the empty
    /// value, not <c>HEVC</c>. A codec as rip would be a claim about the source that the site
    /// does not make. For the same reason <c>HDTV</c> stays empty (the site does not know it), while
    /// <c>BluRay.x265</c> → <c>BluRay</c> and <c>WEB-DL.x265</c> → <c>WEB-DL</c>: the SOURCE stands
    /// before the codec.
    /// </para>
    /// <para>
    /// The empty value is a permitted value — the site then stores no rip, and the majority
    /// of its entries look like that.
    /// </para>
    /// </summary>
    /// <param name="quality">Quality/release statement as it stands in the file name.</param>
    /// <returns>A value from <see cref="Rips"/>; empty when the statement names no source of this site.</returns>
    public static string RipFromQuality(string? quality)
    {
        var q = (quality ?? string.Empty).ToUpperInvariant();

        // Order is deliberate: the more precise spellings first, "WEB" alone last — otherwise
        // it swallows "WEB-DL" and "WEBRip", which the site keeps separate.
        if (q.Contains("WEB-DL", StringComparison.Ordinal) || q.Contains("WEBDL", StringComparison.Ordinal)
            || q.Contains("WEB.DL", StringComparison.Ordinal))
        {
            return "WEB-DL";
        }

        if (q.Contains("WEBRIP", StringComparison.Ordinal) || q.Contains("WEB-RIP", StringComparison.Ordinal)
            || q.Contains("WEB RIP", StringComparison.Ordinal))
        {
            return "WEBRip";
        }

        if (q.Contains("DVDRIP", StringComparison.Ordinal) || q.Contains("DVD-RIP", StringComparison.Ordinal)
            || q.Contains("DVD-R", StringComparison.Ordinal))
        {
            return "DVDRip";
        }

        if (q.Contains("BLURAY", StringComparison.Ordinal) || q.Contains("BLU-RAY", StringComparison.Ordinal)
            || q.Contains("BDREMUX", StringComparison.Ordinal))
        {
            return "BluRay";
        }

        if (q.Contains("BRRIP", StringComparison.Ordinal) || q.Contains("BR-RIP", StringComparison.Ordinal))
        {
            return "BrRip";
        }

        if (q.Contains("BDRIP", StringComparison.Ordinal) || q.Contains("BD-RIP", StringComparison.Ordinal))
        {
            return "BDRip";
        }

        if (q.Contains("HDRIP", StringComparison.Ordinal) || q.Contains("HD-RIP", StringComparison.Ordinal))
        {
            return "HDRip";
        }

        if (q.Contains("WEB", StringComparison.Ordinal))
        {
            return "WEB";
        }

        // No codec fallback (see above), no HDTV, nothing guessed.
        return string.Empty;
    }

    // ---- the pages' shapes, measured 15.11.2026 ------------------------------------------------

    // The film list (movies-<L>.html): one <div class="movies"> around all rows, each row an anchor
    // with class="ma" that holds name, year, downloads and the language flags.
    private static readonly Regex MovieRow = new(
        "href=\\\"(?:/)?movie-(\\d+)\\.html\\\"\\s+class=\\\"ma\\\">(.*?)</a>",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex RowName = new(
        "class=\\\"mname\\\"[^>]*>(.*?)</div>", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex RowYear = new(
        "class=\\\"myear\\\"[^>]*>\\s*(\\d{4})", RegexOptions.CultureInvariant);

    // The upload view (add.php?let=… / add.php?filter=…): <li><a href="add.php?tvid=24811"><b>Sample Film</b></a> 2023</li>
    private static readonly Regex AddRow = new(
        "href=\\\"add\\.php\\?tvid=(\\d+)\\\">(.*?)</a>\\s*(\\d{4})",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    // The search result list (search.php?q=…): <a href="/movie-607.html">Sample Film (1984)</a> — the year is
    // part of the link text here, not a separate cell.
    private static readonly Regex PlainMovieLink = new(
        "href=\\\"(?:/)?movie-(\\d+)\\.html\\\"[^>]*>([^<]+)</a>", RegexOptions.CultureInvariant);

    // One entry of a film page: the OUTER anchor carries title="Download … subtitles", the inner one
    // repeats the same id. Matching the outer one keeps one block per entry.
    private static readonly Regex EntryAnchor = new(
        "<a href=\"(?:/)?subtitle-(\\d+)\\.html\"[^>]*?title=\"Download[^\"]*\"[^>]*>\\s*<div class=\"subtitle\">",
        RegexOptions.CultureInvariant);

    private static readonly Regex FlagImage = new(
        "images/flags/([a-z]{1,6})\\.gif", RegexOptions.CultureInvariant);

    private static readonly Regex EntryTitle = new(
        "<b>(.*?)</b>", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex CellRip = new(
        "<td[^>]*title=\"Rip\"[^>]*>(.*?)</td>", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex CellRelease = new(
        "<td[^>]*title=\"release\"[^>]*>(.*?)</td>", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex CellParts = new(
        "<td[^>]*title=\"parts\"[^>]*>\\s*(\\d*)\\s*</td>", RegexOptions.CultureInvariant);

    private static readonly Regex CellUploaded = new(
        "<td[^>]*title=\"uploaded\"[^>]*>(.*?)</td>", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex CellDownloads = new(
        "<td[^>]*title=\"downloaded\"[^>]*>\\s*(\\d*)\\s*</td>", RegexOptions.CultureInvariant);

    // The section heading of a language block: <span style="color:#666666"><b>English  subtitles:</b></span>
    private static readonly Regex SectionHeading = new(
        "<span style=\"color:#666666\"><b>(.*?)</b></span>",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex MovieHeading = new(
        "<h2>(.*?)</h2>", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex DownloadHeading = new(
        "<h2>\\s*Download\\s+(.*?)\\s+subtitles\\s*</h2>",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex DescriptionBlock = new(
        "<p class=\"description\">(.*?)</p>", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex InfoBlock = new(
        "<div class=\"info\">(.*?)</div>", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex BackToMovie = new(
        "class=\"back_to_movie\"><a href=\"movie-(\\d*)\\.html\"", RegexOptions.CultureInvariant);

    private static readonly Regex DownloadLink = new(
        "href=\"download-(\\d+)\\.html\"", RegexOptions.CultureInvariant);

    // The subtitle page states several candidate names separated by a literal <n> (not <br>).
    private static readonly Regex FileNameSplit = new(
        "<n>|<br\\s*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TagStripper = new("<[^>]+>", RegexOptions.CultureInvariant);

    private static readonly Regex TrailingYear = new(
        "\\((\\d{4})\\)\\s*$", RegexOptions.CultureInvariant);

    // "Sample Film, The" -> "the sample film": the site stores the article behind a comma.
    private static readonly Regex InvertedArticle = new(
        "^(.*),\\s*(the|a|an)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // TM-14: the article the site moves to the back — only the English ones, because only those are
    // TM-14: the article the site moves to the back — only the English ones, because it inverts only those
    private static readonly Regex LeadingArticle = new(
        "^(the|a|an)\\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly HttpClient _http;
    private readonly ILogger? _logger;

    /// <summary>
    /// QA-10: the debug channel for moviesubtitles.org — same two lines per request as the series
    /// address and as SubDL, Debug only. Search, fetch, adding a film and uploading all pass through
    /// these call sites, so both directions are covered by one wiring.
    /// </summary>
    public event Action<string>? DebugTrace;

    /// <summary>Gets the status code of the last request; 0 when no answer arrived.</summary>
    public int LastStatus { get; private set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="MovieSubtitlesClient"/> class.
    /// </summary>
    /// <param name="http">The HttpClient to use. <see cref="ScribeApiClient.NewHttpClient"/> gives one
    /// that identifies itself as this plugin; a caller may pass its own for a test.</param>
    /// <param name="logger">For the page shelf's read and write lines (SR-34).</param>
    public MovieSubtitlesClient(HttpClient http, ILogger? logger = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _logger = logger;
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            // The site does not check the user agent (measured: same bytes with and without), but it
            // is a web page and a browser string is the honest default.
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (X11; Linux aarch64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120 Safari/537.36");
        }
    }

    /// <summary>
    /// TM-14: the film list of one letter, as the DOWNLOAD view shows it (<c>movies-&lt;L&gt;.html</c>).
    /// Only films with at least one entry appear here (487 for O against 492 in the upload view).
    /// </summary>
    /// <param name="letter">A..Z, or <c>#</c> for the digit list (the page calls it <c>movies-0.html</c>).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The films in page order.</returns>
    public async Task<IReadOnlyList<MovieSubtitlesMovie>> MoviesAsync(
        char letter, CancellationToken cancellationToken = default)
    {
        var suffix = char.IsAsciiLetter(letter)
            ? char.ToUpperInvariant(letter).ToString()
            : "#";
        var slug = suffix == "#" ? "0" : suffix;
        return await ListAsync(
            "letter:" + slug,
            BaseUrl + "/movies-" + slug + ".html",
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// TM-14: the site's own search. It answers <c>HTTP 500</c> and a VALID result list in the body —
    /// the status is therefore not read as an error here, only the body is used. An empty body or an
    /// empty list is an empty answer, not an exception; the caller decides what that means.
    /// </summary>
    /// <param name="query">The search term, in any spelling — the filter is a plain substring match.</param>
    /// <param name="fresh">True: ignore the shelf for this question and ask the site directly; the fresh answer is stored afterwards.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The films the page lists.</returns>
    public async Task<IReadOnlyList<MovieSubtitlesMovie>> SearchAsync(
        string? query, bool fresh = false, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException("search term missing", nameof(query));
        }

        var term = query.Trim();
        return await ListAsync(
            "search:" + term.ToUpperInvariant(),
            BaseUrl + "/search.php?q=" + Uri.EscapeDataString(term),
            cancellationToken,
            tolerateErrorStatus: true,
            fresh: fresh).ConfigureAwait(false);
    }

    /// <summary>
    /// TM-14: the same list in the upload view (<c>add.php?filter=</c>) — the way the site itself finds
    /// the <c>tvid</c> of a film. The filter is a plain substring match somewhere in the title, so the
    /// answer wants a year comparison, not a name match (<c>filter=dark</c> answers 162 films).
    /// </summary>
    /// <param name="query">The filter term.</param>
    /// <param name="fresh">True: ignore the shelf for this question and ask the site directly; the fresh answer is stored afterwards.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The films the page lists.</returns>
    public async Task<IReadOnlyList<MovieSubtitlesMovie>> FilterAsync(
        string? query, bool fresh = false, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException("filter term missing", nameof(query));
        }

        var term = query.Trim();
        return await ListAsync(
            "filter:" + term.ToUpperInvariant(),
            BaseUrl + "/add.php?filter=" + Uri.EscapeDataString(term),
            cancellationToken,
            fresh: fresh).ConfigureAwait(false);
    }

    /// <summary>
    /// SR-37 (operator 23.12.2026: "Also put the movie list mst on the shelf for 1 h"): every film list of the
    /// site goes through here — the letter list (<c>movies-M.html</c>, 631 KB measured), the search and
    /// the upload filter. The answer rests one hour in the shelf. Stored is the PARSED list, not the
    /// page: the letter list is larger than the shelf's body limit (512 KB) as HTML.
    /// </summary>
    /// <param name="key">The shelf key: letter, search term or filter term.</param>
    /// <param name="url">The page to ask when the shelf is empty.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="tolerateErrorStatus">True: a 500 with a readable body is an answer.</param>
    /// <param name="fresh">True: remove any cached answer for this key/URL before asking; the fresh answer is stored afterwards.</param>
    /// <returns>The films the page lists.</returns>
    private async Task<IReadOnlyList<MovieSubtitlesMovie>> ListAsync(
        string key, string url, CancellationToken cancellationToken, bool tolerateErrorStatus = false, bool fresh = false)
    {
        if (fresh)
        {
            ApiSearchCache.Remove(MovieListScope, key);
            ApiSearchCache.Remove(HtmlShelf.Scope, HtmlShelf.KeyOf(url));
        }

        if (!fresh && ApiSearchCache.TryGet(MovieListScope, key, out string? rememberedValue) && !string.IsNullOrWhiteSpace(rememberedValue))
        {
            try
            {
                var fromShelf = System.Text.Json.JsonSerializer.Deserialize<List<MovieSubtitlesMovie>>(rememberedValue);
                if (fromShelf is { Count: > 0 })
                {
                    return fromShelf;
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // A row we cannot read is a row we ignore — the page is asked again below.
            }
        }

        var html = await GetTextAsync(url, null, cancellationToken, tolerateErrorStatus).ConfigureAwait(false);
        var list = ParseMovieList(html);
        if (list.Count > 0)
        {
            try
            {
                ApiSearchCache.Put(MovieListScope, key, System.Text.Json.JsonSerializer.Serialize(list), MovieListLifetime);
            }
            catch (NotSupportedException)
            {
                // Not serialisable means not stored — the list itself is still returned.
            }
        }

        return list;
    }

    /// <summary>
    /// TM-14 (stage 2a): the FILM for a TMDb title and a TMDb year — searched, compared tightly,
    /// without guessing.
    /// <para>
    /// The site's search is a substring filter, not a name comparison: <c>search.php?q=The
    /// <c>The Matrix</c> does NOT find <c>Sample Film, The</c>, because the site puts the article behind the comma.
    /// Therefore the spellings are queried one after the other (<see cref="SearchTerms"/>: the title, the
    /// title without a leading article, the inverted form) and every response is passed through
    /// <see cref="ResolveMovie"/>, which compares title AND year and, in ambiguity, returns
    /// nothing.
    /// </para>
    /// <para>
    /// Only the search is read (<c>search.php</c>), never the upload form
    /// (<c>add.php</c>): the download path does not enter the create page, not even read-only with a
    /// filter.
    /// </para>
    /// </summary>
    /// <param name="title">The TMDb title of the film.</param>
    /// <param name="year">The TMDb year, or null/0 when it is unknown.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The film number, or null (no hit, more than one hit, no title).</returns>
    public async Task<int?> FindMovieAsync(
        string? title, int? year, CancellationToken cancellationToken = default)
    {
        // SR-37 (operator 23.12.2026: "Ok"): the letter list goes FIRST, the search only when it
        // does not answer. One letter page carries every film of that letter (measured: "M" = 1.523
        // films, 631 KB, 0,7 s) and rests an hour in the shelf (SR-37), while the search costs 5,3 s
        // for ONE film. A hit in the list is a full answer — the list carries name AND year, so the
        // same strict comparison decides. A MISS proves nothing: the list is a browse index, films
        // without subtitles are not in it, so it never means "does not exist" — that is why the search
        // stays behind it and not instead of it.
        if (await TryFindInLetterListAsync(title, year, cancellationToken).ConfigureAwait(false) is { } inDirectory)
        {
            return inDirectory;
        }

        foreach (var term in SearchTerms(title))
        {
            IReadOnlyList<MovieSubtitlesMovie> films;
            try
            {
                films = await SearchAsync(term, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // An unreadable response is no hit — the next spelling gets its
                // attempt, and if none matches it stays at null. The caller logs.
                continue;
            }

            if (ResolveMovie(films, title, year) is { } id)
            {
                return id;
            }
        }

        return null;
    }

    /// <summary>
    /// TM-14: the spellings that are queried for a title — in the order of their
    /// Versuchs.
    /// <para>
    /// <c>The Matrix</c> → <c>The Matrix</c>, <c>Matrix</c> (without the leading article, because the
    /// site's substring filter finds <c>Sample Film, The</c> that way), <c>Sample Film, The</c>
    /// (the inversion the site itself writes). Empty when the title yields nothing — then there is
    /// no search at all.
    /// </para>
    /// </summary>
    /// <param name="title">The title as it is written.</param>
    /// <returns>The search terms, first one first; empty without a usable title.</returns>
    public static IReadOnlyList<string> SearchTerms(string? title)
    {
        var terms = new List<string>();
        var (name, _) = SplitTitleYear(title);
        if (name.Length < 2)
        {
            return terms;
        }

        void Add(string? term)
        {
            var trimmed = (term ?? string.Empty).Trim();
            if (trimmed.Length >= 2 && !terms.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                terms.Add(trimmed);
            }
        }

        Add(name);

        var leading = LeadingArticle.Match(name);
        if (leading.Success)
        {
            var rest = name[leading.Length..].Trim().TrimStart(',');
            Add(rest);

            // The site's spelling: "Sample Film, The".
            Add(rest + ", " + leading.Groups[1].Value);
        }

        return terms;
    }

    /// <summary>
    /// SR-37: the film in the site's own letter list — the cheap first look before the search.
    /// </summary>
    /// <param name="title">The title as it is written.</param>
    /// <param name="year">The year, or null/0 when it is unknown.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The film number, or null when the list does not answer (then the search decides).</returns>
    private async Task<int?> TryFindInLetterListAsync(
        string? title, int? year, CancellationToken cancellationToken)
    {
        var (name, _) = SplitTitleYear(title);
        if (name.Length < 2)
        {
            return null;
        }

        // The site files a title under its own first letter, and an article is written behind the
        // comma: "The Matrix" stands as "Matrix, The" under M — not under T.
        var ohneArtikel = LeadingArticle.Match(name) is { Success: true } artikel
            ? name[artikel.Length..].Trim().TrimStart(',')
            : name;
        var letter = ohneArtikel.Length > 0 && char.IsAsciiLetter(ohneArtikel[0])
            ? ohneArtikel[0]
            : '#';

        try
        {
            var list = await MoviesAsync(letter, cancellationToken).ConfigureAwait(false);
            return ResolveMovie(list, title, year);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // An unreadable list is no answer — the search below still gets its attempt.
            return null;
        }
    }

    /// <param name="movieId">The film id (the same number as the <c>tvid</c> of the upload form).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The page as parsed. A film without subtitles answers HTTP 200 with an empty entry list.</returns>
    /// <summary>
    /// TM-17 (operator finding 19.12.2026: "The pre-check queries the wrong address"): asks, BEFORE
    /// uploading, whether the upload form really exists for this <c>tvid</c>.
    /// <para>
    /// The early version of this question went to <c>add.php?let=&lt;number&gt;</c> — but <c>let</c> is the
    /// site's letter filter (<c>add.php?let=B</c> lists the films with B), so the answer was always
    /// the general A–Z page without a form. In addition it required the <c>movie-</c> marker, which the
    /// form page no longer carries. Both are corrected here: the address is <c>tvid</c>, and the
    /// response counts as a form when the language selector and the film id stand in it.
    /// </para>
    /// </summary>
    /// <param name="movieId">The film's tvid.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when the upload view for this id shows the upload form.</returns>
    public async Task<bool> FilmUsableForUploadAsync(int movieId, CancellationToken cancellationToken = default)
    {
        if (movieId <= 0)
        {
            return false;
        }

        try
        {
            string html = await GetTextAsync(
                string.Format(CultureInfo.InvariantCulture, "{0}/add.php?tvid={1}", BaseUrl, movieId),
                null,
                cancellationToken).ConfigureAwait(false);
            return html.Contains("name=\"lang\"", StringComparison.OrdinalIgnoreCase)
                   && html.Contains("tvid", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            // A page that does not answer is no evidence for "not usable" — then it is sent
            // as before, and the chain's result decides.
            return true;
        }
    }

    public async Task<MovieSubtitlesMoviePage> MovieAsync(
        int movieId, CancellationToken cancellationToken = default)
    {
        if (movieId <= 0)
        {
            throw new ArgumentException("movie id must be positive", nameof(movieId));
        }

        string key = movieId.ToString(CultureInfo.InvariantCulture);
        _ = key;

        // SR-34: the page itself is served by the one shelf inside GetTextAsync — the private film
        // scope of SR-34 is gone, so a second caller of the same URL cannot fetch it twice.
        var html = await GetTextAsync(
            string.Format(CultureInfo.InvariantCulture, "{0}/movie-{1}.html", BaseUrl, movieId),
            null, cancellationToken).ConfigureAwait(false);

        return ParseMoviePage(html);
    }

    /// <summary>
    /// TM-14: one entry's own page — rip, release, file name(s), size, parts.
    /// </summary>
    /// <param name="subtitleId">The entry id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The page, or null for the garbage an unknown id produces (HTTP 200 with an empty heading,
    /// an empty flag and <c>size: 9140 kb</c>).</returns>
    public async Task<MovieSubtitlesSubtitlePage?> SubtitleAsync(
        int subtitleId, CancellationToken cancellationToken = default)
    {
        if (subtitleId <= 0)
        {
            throw new ArgumentException("subtitle id must be positive", nameof(subtitleId));
        }

        var html = await GetTextAsync(
            string.Format(CultureInfo.InvariantCulture, "{0}/subtitle-{1}.html", BaseUrl, subtitleId),
            null, cancellationToken).ConfigureAwait(false);
        return ParseSubtitlePage(html);
    }

    /// <summary>
    /// TM-14: parses a film list. Three shapes land here because the site lists films in three views
    /// that share the ids but not the markup: the download list (<c>movies-&lt;L&gt;.html</c>), the search
    /// result list, and the upload list (<c>add.php?let=…</c>/<c>add.php?filter=…</c>).
    /// </summary>
    /// <param name="html">The page source.</param>
    /// <returns>The films in page order, one per id — a page that states nothing yields an empty list.</returns>
    /// <remarks>
    /// The year sits in its own cell in two of the shapes and inside the link text in the third; the LAST
    /// four-digit parenthesis wins, because a title may carry a year itself
    /// (<c>O Beautiful (2002)</c>). A name that repeats the row's year in parentheses loses that
    /// repetition, so the name compares against a TMDb title.
    /// </remarks>
    public static IReadOnlyList<MovieSubtitlesMovie> ParseMovieList(string html)
    {
        var films = new List<MovieSubtitlesMovie>();
        if (string.IsNullOrEmpty(html))
        {
            return films;
        }

        var seen = new HashSet<int>();

        void Add(int id, string rawName, int statedYear, IReadOnlyList<string> languages)
        {
            if (id <= 0 || !seen.Add(id))
            {
                return;
            }

            var (name, year) = SplitTitleYear(rawName);
            if (year <= 0)
            {
                year = statedYear;
            }

            films.Add(new MovieSubtitlesMovie(id, name, year, languages));
        }

        foreach (Match row in MovieRow.Matches(html))
        {
            if (!int.TryParse(row.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                continue;
            }

            var block = row.Groups[2].Value;
            var name = RowName.Match(block);
            var year = RowYear.Match(block);
            var languages = new List<string>();
            foreach (Match flag in FlagImage.Matches(block))
            {
                var code = flag.Groups[1].Value.ToLowerInvariant();
                if (Languages.ContainsKey(code) && !languages.Contains(code))
                {
                    languages.Add(code);
                }
            }

            var stated = year.Success
                && int.TryParse(year.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y)
                ? y
                : 0;
            Add(id, name.Success ? Clean(name.Groups[1].Value) : string.Empty, stated, languages);
        }

        // The upload view: id in the link, name in <b>, year as bare text behind the link.
        foreach (Match row in AddRow.Matches(html))
        {
            if (!int.TryParse(row.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
                || !int.TryParse(row.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var year))
            {
                continue;
            }

            Add(id, Clean(row.Groups[2].Value), year, Array.Empty<string>());
        }

        // The search list: the year is part of the link text.
        foreach (Match link in PlainMovieLink.Matches(html))
        {
            if (!int.TryParse(link.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                continue;
            }

            var text = Clean(link.Groups[2].Value);
            if (text.Length == 0)
            {
                continue;
            }

            Add(id, text, 0, Array.Empty<string>());
        }

        return films;
    }

    /// <summary>
    /// TM-16: all films of a list whose title matches the one searched for — according to
    /// <see cref="TitleKey"/>, that is with the article order undone (<c>Sample Film, The</c> =
    /// <c>The Matrix</c>) and without a repeated year. The list is the shared basis of both
    /// decisions: <see cref="ResolveMovie"/> takes the unambiguous number from it, and the
    /// duplicate-entry guard (<see cref="ResolveForAdd"/>) sees from it whether the title already exists.
    /// </summary>
    /// <param name="candidates">The films from <see cref="ParseMovieList"/>.</param>
    /// <param name="title">The title searched for, in any article order.</param>
    /// <returns>The hits in the order of the list; empty when none matches.</returns>
    public static IReadOnlyList<MovieSubtitlesMovie> TitleMatches(
        IReadOnlyList<MovieSubtitlesMovie> candidates, string? title)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var wanted = TitleKey(title);
        if (wanted.Length == 0)
        {
            return Array.Empty<MovieSubtitlesMovie>();
        }

        return candidates
            .Where(f => f.Id > 0 && string.Equals(TitleKey(f.Name), wanted, StringComparison.Ordinal))
            .ToArray();
    }

    /// <summary>
    /// TM-14: the film for a title and a year — compared tightly, after the same normalisation
    /// that <see cref="TvSubtitlesClient.NormalizeShowName"/> applies for series (case does not
    /// matter, <c>&amp;</c>/<c>and</c>/<c>und</c> as the same word, whitespace to one space), plus
    /// the site's article inversion (<c>Sample Film, The</c> = <c>The Sample Film</c>) and the year.
    /// <para>
    /// THE RULE ON AMBIGUITY: if more than one candidate remains after title AND year, NOTHING is
    /// delivered. The site has no search by year and no desired id; <c>filter=dune</c> answers
    /// five films. A guessed hit would be a number that stands in the store and
    /// means another film.
    /// </para>
    /// </summary>
    /// <param name="candidates">The films from <see cref="ParseMovieList"/>.</param>
    /// <param name="title">The title to look for — in practice the TMDb title, in either article order.</param>
    /// <param name="year">The year, or null/0 when it is unknown — then only a UNIQUE title match counts.</param>
    /// <returns>The film id, or null when nothing or more than one film matches.</returns>
    public static int? ResolveMovie(
        IReadOnlyList<MovieSubtitlesMovie> candidates, string? title, int? year)
    {
        int? found = null;
        var hits = 0;
        foreach (var film in TitleMatches(candidates, title))
        {
            // A wrong year is no hit — not even an "approximate" one.
            if (year is > 0 && film.Year != year.Value)
            {
                continue;
            }

            hits++;
            found = film.Id;
        }

        return hits == 1 ? found : null;
    }

    /// <summary>
    /// TM-16: the decision BEFORE creating — from a hit list, without network, without store.
    /// <para>
    /// THE THREE CASES, and only these:
    /// <list type="bullet">
    /// <item><description><b>same year</b> — the title stands with <b>exactly one</b> row of this
    /// year: that number is taken, nothing is created.</description></item>
    /// <item><description><b>different year</b> — the title stands there, but not with this year (or with
    /// an unknown year, or with more than one row): <b>nothing</b> is created. A second
    /// entry for the same title would be exactly the duplicate the user does not want.</description></item>
    /// <item><description><b>no hit</b> — the title does not stand there at all (and the search answered
    /// readably): create.</description></item>
    /// </list>
    /// </para>
    /// </summary>
    /// <param name="candidates">The films from <see cref="ParseMovieList"/> — the response of ONE search.</param>
    /// <param name="title">The title as it is to be created.</param>
    /// <param name="year">The year to be created; 0 is no statement and is rejected.</param>
    /// <returns>The decision together with the number or the year found.</returns>
    public static MovieSubtitlesAddCheck ResolveForAdd(
        IReadOnlyList<MovieSubtitlesMovie> candidates, string? title, int year)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (year <= 0)
        {
            throw new ArgumentException("year missing — without it the comparison is not narrow", nameof(year));
        }

        // A list IS an answer, the empty one too: it comes from a page that was read.
        return ClassifyForAdd(TitleMatches(candidates, title), year, answers: 1);
    }

    /// <summary>
    /// TM-16: the one place where title hits become a decision — so that the
    /// list version (<see cref="ResolveForAdd"/>) and the network version
    /// (<see cref="CheckForAddAsync"/>) cannot drift apart.
    /// </summary>
    /// <param name="matches">The title hits, deduplicated.</param>
    /// <param name="year">The wanted year.</param>
    /// <param name="answers">How many search terms answered readably.</param>
    /// <returns>The decision.</returns>
    private static MovieSubtitlesAddCheck ClassifyForAdd(
        IReadOnlyList<MovieSubtitlesMovie> matches, int year, int answers)
    {
        var sameYear = matches.Where(f => f.Year == year).ToArray();
        if (sameYear.Length == 1)
        {
            return new MovieSubtitlesAddCheck(
                MovieSubtitlesAddStatus.Take, sameYear[0].Id, year, matches.Count, answers);
        }

        if (sameYear.Length > 1)
        {
            // Two rows with THIS year: the number is ambiguous, and a guessed number would mean a
            // different film. Do not create — the log names the count.
            return new MovieSubtitlesAddCheck(
                MovieSubtitlesAddStatus.Refuse, null, year, matches.Count, answers);
        }

        if (matches.Count > 0)
        {
            // SR-46: a namesake with ANOTHER year is not a duplicate — the site keeps such pairs
            // itself ("Thing, The" 1982 and 2011). Only "the very same year twice" is a reason not
            // to create; here the year found is only carried along for the log line.
            return new MovieSubtitlesAddCheck(
                MovieSubtitlesAddStatus.Create, null, matches[0].Year, matches.Count, answers);
        }

        // No title hit at all — but only when the search answered readably at all.
        // A page that does not answer does not say "does not exist".
        return new MovieSubtitlesAddCheck(
            answers > 0 ? MovieSubtitlesAddStatus.Create : MovieSubtitlesAddStatus.Unclear,
            null, 0, 0, answers);
    }

    /// <summary>
    /// TM-14: the comparison key of a film title — the inversion undone, a repeated year removed, and
    /// then exactly the three adjustments of <see cref="TvSubtitlesClient.NormalizeShowName"/>.
    /// </summary>
    /// <param name="title">The title as written.</param>
    /// <returns>The key; empty when the title was empty.</returns>
    public static string TitleKey(string? title)
    {
        var (name, _) = SplitTitleYear(title);
        if (name.Length == 0)
        {
            return string.Empty;
        }

        var inverted = InvertedArticle.Match(name);
        if (inverted.Success)
        {
            // "Sample Film, The" -> "The Sample Film". The article moves to the front, otherwise the
            // site compares one spelling against another.
            name = inverted.Groups[2].Value + " " + inverted.Groups[1].Value;
        }

        return TvSubtitlesClient.NormalizeShowName(name);
    }

    /// <summary>
    /// TM-14: parses a film page — the heading and every entry, with the language taken from the FLAG
    /// IMAGE of its own block (the section heading and the word in the title are read as a cross-check,
    /// but the flag is what the entry carries).
    /// </summary>
    /// <param name="html">The source of <c>movie-&lt;id&gt;.html</c>.</param>
    /// <returns>The page. A film without subtitles yields no entries, not an error.</returns>
    /// <remarks>
    /// An entry whose block carries no flag is skipped: an entry whose language is unknown cannot be
    /// matched against a target language. The <c>filename</c> is NOT on this page — the site writes it
    /// only on the entry's own page; what the entry's title carries is the pattern
    /// <c>(&lt;Rip&gt;.&lt;Release&gt;)</c>, and that is parsed into the two cells instead.
    /// </remarks>
    public static MovieSubtitlesMoviePage ParseMoviePage(string html)
    {
        var entries = new List<MovieSubtitlesEntry>();
        var sections = new List<string>();
        if (string.IsNullOrEmpty(html))
        {
            return new MovieSubtitlesMoviePage(string.Empty, 0, 0, sections, entries);
        }

        foreach (Match heading in SectionHeading.Matches(html))
        {
            // "English  subtitles:" -> "English"; "Portugese(br)  subtitles:" -> "Portugese(br)".
            var label = Clean(heading.Groups[1].Value);
            label = Regex.Replace(label, ":\\s*$", string.Empty, RegexOptions.CultureInvariant).Trim();
            label = Regex.Replace(
                label, "\\s*subtitles\\s*$", string.Empty,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();
            if (label.Length == 0)
            {
                continue;
            }

            var code = Languages.Values.FirstOrDefault(
                l => string.Equals(l.Name, label, StringComparison.OrdinalIgnoreCase));
            var section = code?.Code ?? label.ToLowerInvariant();
            if (!sections.Contains(section))
            {
                sections.Add(section);
            }
        }

        var anchors = EntryAnchor.Matches(html);
        for (var i = 0; i < anchors.Count; i++)
        {
            var start = anchors[i].Index;
            var end = i + 1 < anchors.Count ? anchors[i + 1].Index : html.Length;
            var block = html[start..end];

            var flag = FlagImage.Match(block);
            if (!flag.Success)
            {
                continue;
            }

            var language = flag.Groups[1].Value.ToLowerInvariant();
            if (!Languages.ContainsKey(language))
            {
                continue;
            }

            var rip = CellRip.Match(block);
            var release = CellRelease.Match(block);
            var parts = CellParts.Match(block);
            var uploaded = CellUploaded.Match(block);
            var downloads = CellDownloads.Match(block);
            var title = EntryTitle.Match(block);

            entries.Add(new MovieSubtitlesEntry(
                anchors[i].Groups[1].Value,
                language,
                rip.Success ? Clean(rip.Groups[1].Value) : string.Empty,
                release.Success ? Clean(release.Groups[1].Value) : string.Empty,
                parts.Success ? ToInt(parts.Groups[1].Value) : 0,
                title.Success ? Clean(title.Groups[1].Value) : string.Empty,
                uploaded.Success ? Clean(uploaded.Groups[1].Value) : string.Empty,
                downloads.Success ? ToInt(downloads.Groups[1].Value) : 0));
        }

        var heading2 = MovieHeading.Match(html);
        var (name2, year2) = SplitTitleYear(heading2.Success ? Clean(heading2.Groups[1].Value) : string.Empty);
        var description = DescriptionBlock.Match(html);
        var downloads2 = description.Success ? ToInt(FirstNumber(description.Groups[1].Value)) : 0;

        return new MovieSubtitlesMoviePage(name2, year2, downloads2, sections, entries);
    }

    /// <summary>
    /// TM-14: parses one entry's own page (<c>subtitle-&lt;id&gt;.html</c>).
    /// </summary>
    /// <param name="html">The page source.</param>
    /// <returns>The page, or null when the page is the signature of an UNKNOWN id: HTTP 200 with an
    /// empty heading <c>Download () subtitles</c>, an empty flag <c>images/flags/.gif</c>, no file name
    /// and a <c>movie-.html</c> back link. That is not an answer, that is garbage.</returns>
    /// <remarks>
    /// The file name list is a HINT, not the archive's content: entry 2058 states <c>parts: 2</c> and
    /// five candidate names separated by a literal <c>&lt;n&gt;</c>, while the ZIP holds ONE file. Only
    /// the bytes decide what is inside (<see cref="DownloadAsync"/>).
    /// </remarks>
    public static MovieSubtitlesSubtitlePage? ParseSubtitlePage(string html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return null;
        }

        var heading = DownloadHeading.Match(html);
        var (name, year) = SplitTitleYear(heading.Success ? Clean(heading.Groups[1].Value) : string.Empty);

        // The language sits in the description block; the right column carries flag images for the site
        // statistics as well, and reading the first flag of the whole page would land on those.
        var description = DescriptionBlock.Match(html);
        var language = string.Empty;
        if (description.Success)
        {
            var flag = FlagImage.Match(description.Groups[1].Value);
            if (flag.Success)
            {
                var code = flag.Groups[1].Value.ToLowerInvariant();
                language = Languages.ContainsKey(code) ? code : string.Empty;
            }
        }

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var fileNames = new List<string>();
        foreach (Match info in InfoBlock.Matches(html))
        {
            var raw = info.Groups[1].Value;
            var text = Clean(raw);
            var colon = text.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0)
            {
                var key = text[..colon].Trim().ToLowerInvariant();
                if (!fields.ContainsKey(key))
                {
                    fields[key] = text[(colon + 1)..].Trim();
                }
            }

            // The separator between two candidate names is a literal "<n>", so the split has to happen
            // BEFORE the tags are stripped — otherwise the names are glued together.
            if (text.StartsWith("filename:", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var part in FileNameSplit.Split(raw))
                {
                    var candidate = Clean(part);
                    if (candidate.Contains(':', StringComparison.Ordinal))
                    {
                        candidate = candidate[(candidate.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim();
                    }

                    if (candidate.Length > 0 && !fileNames.Contains(candidate))
                    {
                        fileNames.Add(candidate);
                    }
                }
            }
        }

        var back = BackToMovie.Match(html);
        var movieId = back.Success ? ToInt(back.Groups[1].Value) : 0;
        var link = DownloadLink.Match(html);

        // The junk page is recognisable by all three together: no identifier, no file name, no
        // language. If only one of them is missing, the page is readable and the caller decides (IsUsable).
        if (movieId <= 0 && fileNames.Count == 0 && language.Length == 0)
        {
            return null;
        }

        return new MovieSubtitlesSubtitlePage(
            movieId,
            name,
            year,
            language,
            fields.TryGetValue("rip", out var rip) ? rip : string.Empty,
            fields.TryGetValue("release", out var release) ? release : string.Empty,
            fileNames,
            fields.TryGetValue("parts", out var parts) ? ToInt(parts) : 0,
            fields.TryGetValue("size", out var size) ? size : string.Empty,
            fields.TryGetValue("uploaded", out var uploaded) ? uploaded : string.Empty,
            fields.TryGetValue("number of downloads", out var downloads) ? downloads : string.Empty,
            link.Success ? link.Groups[1].Value : string.Empty);
    }

    /// <summary>
    /// TM-14: the target of the download redirect — a RELATIVE <c>Location</c>, e.g.
    /// <c>files/Sample_Film_JJJJ.WEB-DL.GRP.en.zip</c>, or with brackets because the name existed already:
    /// <c>files/Sample_Film_JJJJ.ru(2).zip</c>. The brackets are part of the name and stay.
    /// </summary>
    /// <param name="location">The raw <c>Location</c> header value (or a whole URL, which is returned
    /// unchanged so a followed redirect and a raw header go through the same check).</param>
    /// <returns>The target as written, or null for the ERROR signature of an unknown id: a redirect to
    /// <c>files/</c> with no name at all.</returns>
    public static string? ParseDownloadTarget(string? location)
    {
        if (string.IsNullOrWhiteSpace(location))
        {
            return null;
        }

        var target = System.Net.WebUtility.HtmlDecode(location.Trim());
        if (target.Length == 0)
        {
            return null;
        }

        // "files/" (or "files") is what an unknown id redirects to: no name, therefore no file.
        var trimmed = target.TrimEnd('/');
        if (trimmed.EndsWith("/files", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "files", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // No extension catalogue: what the site sends is decided by the bytes (zip or bare .srt).
        // A target without a name, by contrast, is no file.
        var cut = target.LastIndexOf('/');
        var name = cut >= 0 ? target[(cut + 1)..] : target;
        return name.Trim().Length == 0 ? null : target;
    }

    /// <summary>
    /// TM-14: makes an absolute address out of the redirect target. Brackets, commas and apostrophes
    /// stay literal (they are legal in a path and the site names its files that way); only what really
    /// has to be encoded is encoded — a space becomes <c>%20</c>, a non-ASCII byte its UTF-8 escape.
    /// </summary>
    /// <param name="target">The value from <see cref="ParseDownloadTarget"/>.</param>
    /// <returns>The absolute URL.</returns>
    public static string DownloadUrl(string target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var text = target.Trim();
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        return BaseUrl + "/" + EscapePath(text.TrimStart('/'));
    }

    /// <summary>
    /// TM-14: is this payload a ZIP? The local header <c>PK\u0003\u0004</c> decides — not a content
    /// type, which the site does not always set.
    /// </summary>
    /// <param name="payload">The bytes that came back.</param>
    /// <returns>True for a ZIP archive.</returns>
    public static bool IsZip(byte[] payload) =>
        payload is { Length: > 4 } && payload[0] == 0x50 && payload[1] == 0x4B
        && payload[2] == 0x03 && payload[3] == 0x04;

    /// <summary>
    /// TM-14: fetches one subtitle — the redirect, the bytes, the right file out of the ZIP.
    /// <para>
    /// The site answers <c>download-&lt;id&gt;.html</c> with a 302 to a RELATIVE <c>files/…</c>. The
    /// redirect is followed here (a handler may also follow it itself — then the final URI names the
    /// file); the bytes decide what came back, because the archive and a bare <c>.srt</c> both occur.
    /// </para>
    /// <para>
    /// WHICH FILE: an archive may hold one file, or several <c>.partN</c> segments of one film. Taken is
    /// the file that carries the language code in its name; if none does, the first one. The case is
    /// marked in the result (<see cref="MovieSubtitlesDownload.Members"/>,
    /// <see cref="MovieSubtitlesDownload.PickedByLanguage"/>, <see cref="MovieSubtitlesDownload.IsMultiPart"/>)
    /// rather than decided silently: <c>parts: 3</c> is a cut film, not a pack, and its segments are not
    /// interchangeable.
    /// </para>
    /// <para>
    /// The bytes are handed over UNTOUCHED — the archive carries UTF-8, decoding is the pipeline's
    /// business, not the transport's.
    /// </para>
    /// </summary>
    /// <param name="subtitleId">The entry id.</param>
    /// <param name="language">The site's language code, or null when the caller does not care which
    /// member of an archive it gets.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The member name, its bytes, all member names and whether the choice was made by language.</returns>
    public async Task<MovieSubtitlesDownload> DownloadAsync(
        int subtitleId, string? language = null, CancellationToken cancellationToken = default)
    {
        if (subtitleId <= 0)
        {
            throw new ArgumentException("subtitle id must be positive", nameof(subtitleId));
        }

        var subtitlePage = string.Format(
            CultureInfo.InvariantCulture, "{0}/subtitle-{1}.html", BaseUrl, subtitleId);
        var downloadPage = string.Format(
            CultureInfo.InvariantCulture, "{0}/download-{1}.html", BaseUrl, subtitleId);

        // Two GETs in the site's own order: the download page belongs to the entry page.
        await GetBytesAsync(subtitlePage, null, cancellationToken).ConfigureAwait(false);
        using var response = await SendAsync(downloadPage, subtitlePage, cancellationToken).ConfigureAwait(false);

        byte[] payload;
        string? name = null;

        if (IsRedirect(response.StatusCode))
        {
            var target = ParseDownloadTarget(response.Headers.Location?.OriginalString)
                ?? throw new InvalidOperationException(
                    "the download page redirected to an empty target — unknown subtitle id (moviesubtitles.org): "
                    + subtitleId.ToString(CultureInfo.InvariantCulture));
            name = FileNameOf(target);
            payload = await GetBytesAsync(DownloadUrl(target), downloadPage, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            response.EnsureSuccessStatusCode();
            // QA-06: read only up to the limit.
            payload = await BodyLimit.ReadAsync(response, BodyLimit.SingleSubtitle, cancellationToken).ConfigureAwait(false)
                      ?? throw new InvalidOperationException(
                          "the subtitle file exceeds " + BodyLimit.Describe(BodyLimit.SingleSubtitle));

            // A handler that follows the redirect itself delivers the bytes of the file here — then
            // the last address names the file.
            var final = response.RequestMessage?.RequestUri?.OriginalString;
            name = ParseDownloadTarget(final) is { } resolved ? FileNameOf(resolved) : null;
        }

        if (!IsZip(payload))
        {
            // Bare .srt: nothing to unpack, the name comes from the address.
            var raw = name ?? ("subtitle-" + subtitleId.ToString(CultureInfo.InvariantCulture) + ".srt");
            return new MovieSubtitlesDownload(raw, payload, new[] { raw }, false);
        }

        using var stream = new MemoryStream(payload, writable: false);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var members = archive.Entries
            .Where(e => e.Name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (members.Length == 0)
        {
            throw new InvalidOperationException(
                "no .srt inside the ZIP (moviesubtitles.org): "
                + string.Join(", ", archive.Entries.Take(3).Select(e => e.Name)));
        }

        var code = SiteLanguage(language);
        var member = members.FirstOrDefault(m => CarriesLanguage(m.Name, code)) ?? members[0];
        var picked = code is not null && CarriesLanguage(member.Name, code);

        using var entryStream = await member.OpenAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        await entryStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        return new MovieSubtitlesDownload(
            member.Name,
            buffer.ToArray(),
            members.Select(m => m.Name).ToArray(),
            picked);
    }

    /// <summary>
    /// TM-14: the tag this client writes into the comment — the plugin name and the version that is
    /// actually running, read from the assembly so a build cannot carry a stale number.
    /// </summary>
    public static string ClientTag { get; } =
        "Sub Scribe " + (typeof(MovieSubtitlesClient).Assembly.GetName().Version?.ToString() ?? "0.0.0.0");

    /// <summary>
    /// TM-14: the comment field of an upload — the TMDb and IMDb ids plus this client's tag, the same
    /// shape the tvsubtitles upload uses (TM-10). The site has no field for either id.
    /// </summary>
    /// <param name="tmdbId">The TMDb id, when known.</param>
    /// <param name="imdbId">The IMDb id, when known.</param>
    /// <param name="extra">Optional text, placed between the ids and the client tag.</param>
    /// <param name="release">Optional full release name, appended as "Release: …".</param>
    /// <returns>The comment line, e.g. <c>TMDB 872585 / IMDb tt15398776 / Sub Scribe 12.1.12.394</c>.</returns>
    public static string Comment(long? tmdbId, string? imdbId, string? extra = null, string? release = null)
    {
        // UP-35: there is ONE comment builder (Api.Endpoints.UploadComment). This version remains for
        // callers without a title and delivers the same spelling: identifiers, then the suffix, no client tag.
        return Api.Endpoints.UploadComment.Movie(
            imdbId, tmdbId?.ToString(CultureInfo.InvariantCulture), extra, 0, release);
    }

    /// <summary>
    /// TM-14: builds the upload form's parts and validates them against what the page accepts. Nothing
    /// is sent here, and no name is invented: what the form does not offer is refused with one line.
    /// </summary>
    /// <param name="movieId">The film id (the form's <c>tvid</c>) — 0 is refused, see remarks.</param>
    /// <param name="language">A code from <see cref="Languages"/>, an ISO code, or an ISO code with region.</param>
    /// <param name="releaseName">The release name of the media file — the RELEASE GROUP is taken from it
    /// through <see cref="SeasonPack.ReleaseGroup"/> and goes into the <c>release</c> field (TM-15); the
    /// file name itself is NOT sent. A name that states no group sends an empty field.</param>
    /// <param name="fileName">The file name of the upload part; must end in .srt or .zip.</param>
    /// <param name="data">The bytes of the subtitle.</param>
    /// <param name="rip">A value from <see cref="Rips"/>; empty and null are allowed.</param>
    /// <param name="author">Free text for the <c>author</c> field — OMITTED when empty, see remarks.</param>
    /// <param name="tmdbId">The TMDb id — the comment carries the ids, so at least one id is required.</param>
    /// <param name="imdbId">The IMDb id.</param>
    /// <param name="commentExtra">Optional trailing comment text.</param>
    /// <param name="extraFiles">At most two further parts for <c>UFile2</c>/<c>UFile3</c> (multi-CD
    /// uploads). Empty parts are never sent.</param>
    /// <returns>The finished upload payload.</returns>
    /// <remarks>
    /// The field order is the form's own: <c>tvid lang rip release author UFile UFile2 UFile3 comments go</c>.
    /// The AUTHOR field is left out entirely when it is empty — an absent multipart part is the only way
    /// to guarantee that whatever the page pre-fills is not overwritten. <c>go</c> is always <c>1</c>,
    /// exactly as the form's hidden field.
    /// </remarks>
    public static MovieSubtitlesUpload BuildUpload(
        int movieId,
        string? language,
        string? releaseName,
        string fileName,
        byte[] data,
        string? rip = null,
        string? author = null,
        long? tmdbId = null,
        string? imdbId = null,
        string? commentExtra = null,
        IReadOnlyList<MovieSubtitlesUploadFile>? extraFiles = null,
        string? movieTitle = null,
        int year = 0)
    {
        var problems = new List<string>();
        if (movieId <= 0)
        {
            problems.Add("movie id (tvid) must come from the film list (0 is refused)");
        }

        var siteLanguage = SiteLanguage(language);
        if (siteLanguage is null)
        {
            problems.Add("language must be one of the site's codes (ISO codes are mapped): "
                + string.Join(", ", Languages.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        }

        var ripValue = rip ?? string.Empty;
        if (!Rips.Contains(ripValue))
        {
            problems.Add("rip must be empty or one of: "
                + string.Join(", ", Rips.Where(r => r.Length > 0)));
        }

        if (tmdbId is null && string.IsNullOrWhiteSpace(imdbId))
        {
            problems.Add("tmdb or imdb id required — the comments field carries them");
        }

        if (data is null || data.Length == 0)
        {
            problems.Add("subtitle file is empty");
        }

        var name = string.IsNullOrWhiteSpace(fileName) ? "subtitle.srt" : fileName.Trim();
        if (!IsSubtitleName(name))
        {
            problems.Add("file name must end in .srt or .zip");
        }

        var extras = extraFiles ?? Array.Empty<MovieSubtitlesUploadFile>();
        if (extras.Count > 2)
        {
            problems.Add("at most two further files — the form has three slots (UFile, UFile2, UFile3)");
        }

        foreach (var extra in extras)
        {
            if (!IsSubtitleName(extra.FileName))
            {
                problems.Add("extra file name must end in .srt or .zip: " + extra.FileName);
            }

            if (extra.Data is null || extra.Data.Length == 0)
            {
                problems.Add("extra file is empty: " + extra.FileName);
            }
        }

        if (problems.Count > 0)
        {
            throw new ArgumentException(string.Join("; ", problems), "upload");
        }

        var group = SeasonPack.ReleaseGroup(releaseName) ?? string.Empty;

        var parts = new List<MovieSubtitlesUploadPart>
        {
            MovieSubtitlesUploadPart.Field("tvid", movieId.ToString(CultureInfo.InvariantCulture)),
            MovieSubtitlesUploadPart.Field("lang", siteLanguage!),
            MovieSubtitlesUploadPart.Field("rip", ripValue),
            MovieSubtitlesUploadPart.Field("release", group),
        };

        // Missing when empty: a missing part does not overwrite a prefill of the site.
        if (!string.IsNullOrWhiteSpace(author))
        {
            parts.Add(MovieSubtitlesUploadPart.Field("author", author.Trim()));
        }

        parts.Add(MovieSubtitlesUploadPart.File("UFile", name, data!));
        if (extras.Count > 0)
        {
            parts.Add(MovieSubtitlesUploadPart.File("UFile2", extras[0].FileName.Trim(), extras[0].Data));
        }

        if (extras.Count > 1)
        {
            parts.Add(MovieSubtitlesUploadPart.File("UFile3", extras[1].FileName.Trim(), extras[1].Data));
        }

        // UP-35: identifiers, film title, year — for a film the episode line drops away.
        parts.Add(MovieSubtitlesUploadPart.Field("comments", Api.Endpoints.UploadComment.Movie(
            imdbId, tmdbId?.ToString(CultureInfo.InvariantCulture), movieTitle, year, releaseName)));
        parts.Add(MovieSubtitlesUploadPart.Field("go", "1"));

        return new MovieSubtitlesUpload(parts, Languages[siteLanguage!].Name, siteLanguage!, group);
    }

    /// <summary>
    /// TM-14: builds the multipart body of an upload and hands back the boundary with it. Exposed so a
    /// suite can assert the exact bytes without a network call.
    /// </summary>
    /// <param name="upload">The payload from <see cref="BuildUpload"/>.</param>
    /// <returns>The body and its boundary.</returns>
    public static (byte[] Body, string Boundary) BuildUploadBody(MovieSubtitlesUpload upload)
    {
        ArgumentNullException.ThrowIfNull(upload);
        var boundary = "----sub-scribe" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        using var buffer = new MemoryStream();

        void Write(string text) => buffer.Write(Encoding.UTF8.GetBytes(text));

        foreach (var part in upload.Parts)
        {
            Write("--" + boundary + "\r\n");
            if (part.FileName is null)
            {
                Write("Content-Disposition: form-data; name=\"" + part.Name + "\"\r\n\r\n");
                Write(part.Value + "\r\n");
                continue;
            }

            Write("Content-Disposition: form-data; name=\"" + part.Name + "\"; filename=\"" + part.FileName + "\"\r\n");
            Write("Content-Type: application/octet-stream\r\n\r\n");
            if (part.Data is { Length: > 0 })
            {
                buffer.Write(part.Data, 0, part.Data.Length);
            }

            Write("\r\n");
        }

        Write("--" + boundary + "--\r\n");
        return (buffer.ToArray(), boundary);
    }

    /// <summary>
    /// TM-14: sends the upload to <c>add.php</c>. Without <paramref name="dryRun"/> false nothing
    /// leaves the process — the body is built either way, so a dry run measures exactly what a real one
    /// would send. The dry-run flag comes from the caller and is never read from the configuration here.
    /// </summary>
    /// <param name="upload">The payload from <see cref="BuildUpload"/>.</param>
    /// <param name="dryRun">True (default) builds the body and sends nothing.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The result, including the byte count and the response text.</returns>
    public async Task<MovieSubtitlesUploadResult> UploadAsync(
        MovieSubtitlesUpload upload, bool dryRun = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upload);
        var (body, boundary) = BuildUploadBody(upload);
        if (dryRun)
        {
            return new MovieSubtitlesUploadResult(false, null, null, body.Length, boundary);
        }

        var tvid = upload.Parts.FirstOrDefault(p => p.Name == "tvid")?.Value ?? "0";
        using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/add.php");
        request.Headers.Referrer = new Uri(BaseUrl + "/add.php?tvid=" + tvid);
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType =
            System.Net.Http.Headers.MediaTypeHeaderValue.Parse("multipart/form-data; boundary=" + boundary);

        DebugTrace?.Invoke(SiteTrace.Call("POST", BaseUrl + "/add.php"));
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        LastStatus = (int)response.StatusCode;
        DebugTrace?.Invoke(SiteTrace.Response("POST", BaseUrl + "/add.php", LastStatus));
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var plain = TagStripper.Replace(Regex.Replace(text, "\\s+", " ", RegexOptions.CultureInvariant), " ");
        return new MovieSubtitlesUploadResult(
            true, LastStatus, plain.Trim(), body.Length, boundary);
    }

    // ---- TM-16: create a FILM ---------------------------------------------------------------
    //
    // User order 16.11.2026 ("Then test creating one once"): a film that the site does NOT
    // carry should be created on upload and the subtitle uploaded along with it.
    //
    // PROVEN is only the form (recorded 15.11.2026, docs/MOVIESUBTITLES.md): GET /add-movie.php
    // delivers it, POST /add-movie.php accepts `name`, `year` (maxlength=4) and `go`. UNPROVEN is the
    // RESPONSE to this POST — whether the site returns a film id, whether it redirects, whether it accepts
    // at all. Therefore NOTHING is guessed here: after the POST it is looked up
    // (CheckForAddAsync, the same tight search as before), and if the follow-up search does not name the film,
    // the result is "created, id not readable" — with the text of the response beside it.

    /// <summary>
    /// TM-16: the oldest year that is plausible as a film year — 1888 (the first film).
    /// </summary>
    public const int MinAddMovieYear = 1888;

    /// <summary>
    /// TM-16: the most recent year the form accepts — the current year plus three. Films are
    /// announced before they run; "+3" covers that lead time and still keeps the check
    /// a number instead of an open door. The form itself only says <c>maxlength=4</c>.
    /// </summary>
    public static int MaxAddMovieYear => DateTime.UtcNow.Year + 3;

    /// <summary>
    /// TM-16: builds the create form (<c>add-movie.php</c>) — the fields in the site's order:
    /// <c>name</c>, <c>year</c>, <c>go</c>. Nothing is sent, no number invented.
    /// <para>
    /// WHAT IS CHECKED BEFORE SENDING: an empty name and a year outside
    /// <see cref="MinAddMovieYear"/>..<see cref="MaxAddMovieYear"/> are rejected with
    /// <see cref="ArgumentException"/> — then no request arises. A one-letter
    /// title is allowed (there are films called like that).
    /// </para>
    /// </summary>
    /// <param name="name">The film title as it is to be created.</param>
    /// <param name="year">The year, four digits, plausible.</param>
    /// <returns>The finished payload.</returns>
    public static MovieSubtitlesAddMovie BuildAddMovie(string name, int year)
    {
        var problems = new List<string>();
        var clean = (name ?? string.Empty).Trim();
        if (clean.Length == 0)
        {
            problems.Add("name missing");
        }

        if (year < MinAddMovieYear || year > MaxAddMovieYear)
        {
            problems.Add("year must be " + MinAddMovieYear.ToString(CultureInfo.InvariantCulture)
                + ".." + MaxAddMovieYear.ToString(CultureInfo.InvariantCulture));
        }

        if (problems.Count > 0)
        {
            throw new ArgumentException(string.Join("; ", problems), nameof(name));
        }

        var parts = new List<MovieSubtitlesUploadPart>
        {
            MovieSubtitlesUploadPart.Field("name", clean),
            MovieSubtitlesUploadPart.Field("year", year.ToString(CultureInfo.InvariantCulture)),
            MovieSubtitlesUploadPart.Field("go", "1"),
        };

        return new MovieSubtitlesAddMovie(clean, year, parts);
    }

    /// <summary>
    /// TM-16: the multipart body of the create form, with its boundary. Extracted so that a
    /// suite can check the bytes without network — and so that dry run and the real case build the same
    /// body (it is built ONCE, before the dry-run branch).
    /// </summary>
    /// <param name="addMovie">The payload from <see cref="BuildAddMovie"/>.</param>
    /// <returns>The body and its boundary.</returns>
    public static (byte[] Body, string Boundary) BuildAddMovieBody(MovieSubtitlesAddMovie addMovie)
    {
        ArgumentNullException.ThrowIfNull(addMovie);
        var boundary = "----sub-scribe" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        using var buffer = new MemoryStream();

        foreach (var part in addMovie.Parts)
        {
            buffer.Write(Encoding.UTF8.GetBytes(
                "--" + boundary + "\r\nContent-Disposition: form-data; name=\"" + part.Name + "\"\r\n\r\n"
                + part.Value + "\r\n"));
        }

        buffer.Write(Encoding.UTF8.GetBytes("--" + boundary + "--\r\n"));
        return (buffer.ToArray(), boundary);
    }

    /// <summary>
    /// TM-16: the site's wording when it REALLY created a film. PROVEN LIVE on
    /// 16.11.2026 (a real POST, multipart, <c>go=1</c>, <c>/add-movie.php</c>): HTTP 200,
    /// 8467 bytes, in the body
    /// <c>&lt;div class="subtitle2"&gt;&lt;b&gt;Movie has been added. Thank you.&lt;/b&gt;&lt;/div&gt;</c> —
    /// no <c>Location</c> header, no film id, no link to the new film.
    /// </summary>
    public const string AddMovieCreatedMarker = "Movie has been added";

    /// <summary>
    /// TM-16: the wording with which the site rejects a SECOND creation of the same title. PROVEN
    /// LIVE on 16.11.2026 (second POST of the same name): HTTP 200, 8459 bytes,
    /// <c>&lt;div class="subtitle2"&gt;&lt;b&gt;This Movie already exist&lt;/b&gt;&lt;/div&gt;</c>. The site
    /// writes "exist", not "exists" — the marker is theirs.
    /// <para>
    /// THIS SENTENCE IS NO PROOF THAT THE FILM CAN BE FOUND: the same sentence came for a film
    /// that search, letter list and <c>add.php?filter=</c> do not carry (measured live). It only proves
    /// that the site refuses the creation — the number therefore still comes from the follow-up search, never from
    /// this response.
    /// </para>
    /// </summary>
    public const string AddMovieExistsMarker = "This Movie already exist";

    /// <summary>
    /// TM-16: what the response to <c>POST /add-movie.php</c> STATES — and only what the two
    /// proven markers state.
    /// <para>
    /// <see cref="MovieSubtitlesAddOutcome.Created"/> only with the marker "Movie has been added";
    /// <see cref="MovieSubtitlesAddOutcome.Exists"/> with the marker "This Movie already exist";
    /// <b>everything else</b> is <see cref="MovieSubtitlesAddOutcome.Rejected"/> — including a 200 with the
    /// unchanged form (measured live: 8399 bytes, no message, no entry). There is no
    /// third proven sentence; a rejection is therefore not invented but reported as "no marker"
    /// with the text excerpt beside it.
    /// </para>
    /// </summary>
    /// <param name="plainText">The response text, tags and whitespace collapsed.</param>
    /// <returns>One of the values from <see cref="MovieSubtitlesAddOutcome"/>.</returns>
    public static string ClassifyAddMovieAnswer(string? plainText)
    {
        var text = plainText ?? string.Empty;
        if (text.Contains(AddMovieCreatedMarker, StringComparison.OrdinalIgnoreCase))
        {
            return MovieSubtitlesAddOutcome.Created;
        }

        if (text.Contains(AddMovieExistsMarker, StringComparison.OrdinalIgnoreCase))
        {
            return MovieSubtitlesAddOutcome.Exists;
        }

        return MovieSubtitlesAddOutcome.Rejected;
    }

    /// <summary>TM-16: the beginning of the response text, so that a rejection carries its reason.</summary>
    private static string Excerpt(string? text)
    {
        var clean = (text ?? string.Empty).Trim();
        return clean.Length <= 200 ? clean : clean[..200] + "…";
    }

    /// <summary>
    /// SR-32: the report form of the site — <c>POST report_bad.php</c> with <c>sid</c>, <c>go=1</c>
    /// and the text. Measured on 19.12.2026: the page <c>subtitle-&lt;id&gt;.html</c> carries a
    /// "Report bad" link to <c>report_bad.php?sid=&lt;id&gt;</c>, the form posts multipart to the same
    /// address, no login and no captcha. The site confirms with a sentence containing "thank"; every
    /// other body is no acceptance.
    /// </summary>
    /// <param name="subtitleId">The entry number of the site (the number in <c>subtitle-&lt;id&gt;.html</c>).</param>
    /// <param name="message">The report text.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Accepted, busy (429) or failed.</returns>
    public async Task<ScribeReportResult> ReportBadAsync(
        string subtitleId, string message, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(subtitleId))
        {
            return new ScribeReportResult(ScribeReportOutcome.Failed, "no subtitle id - nothing was sent");
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            return new ScribeReportResult(ScribeReportOutcome.Failed, "no report text - nothing was sent");
        }

        string url = BaseUrl + "/report_bad.php";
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
                ScribeReportOutcome.Failed, "HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
        }

        return body.Contains("thank", StringComparison.OrdinalIgnoreCase)
            ? new ScribeReportResult(ScribeReportOutcome.Accepted)
            : new ScribeReportResult(ScribeReportOutcome.Failed, "the page did not confirm the report");
    }

    /// <summary>
    /// TM-16/TM-16: creates a film (<c>POST /add-movie.php</c>), reads the response by its
    /// proven markers and then looks up which number it got.
    /// <para>
    /// THIS METHOD DOES NOT CHECK WHETHER THE FILM ALREADY EXISTS — <see cref="CheckForAddAsync"/> does
    /// that, and the caller asks it beforehand. This method creates what it is given.
    /// </para>
    /// <para>
    /// THE RESPONSE IS READ, NOT INTERPRETED (TM-16, proven live): "Movie has been added" means
    /// created, "This Movie already exist" means refused. In BOTH cases exactly ONE follow-up search runs —
    /// the same tight search as before (title and year, all spellings) —, and the number comes from
    /// its hit list, never from the response (which names none). A second POST never happens: "already
    /// exists" leads to the search, not to a second creation attempt and not to an error.
    /// </para>
    /// <para>
    /// NO MARKER IS NO CREATION: everything that is neither the one nor the other sentence — including
    /// the unchanged form — is
    /// <see cref="MovieSubtitlesAddOutcome.Rejected"/> with <c>Ok = false</c> and the text excerpt as
    /// the reason. An HTTP error is <see cref="MovieSubtitlesAddOutcome.HttpError"/> with the status as
    /// the reason.
    /// </para>
    /// <para>
    /// ASSUMPTION THAT THE LIVE TEST CHECKED AND THAT DID NOT HOLD: that the site carries an accepted
    /// film in its search immediately under the same title. Measured on 16.11.2026, it did
    /// NOT carry it (search, letter list and <c>add.php?filter=</c> stayed empty) — the result is then
    /// <see cref="MovieSubtitlesAddOutcome.CreatedIdUnknown"/>: "created, id not readable", with the
    /// text of the response beside it and without a number.
    /// </para>
    /// </summary>
    /// <param name="addMovie">The payload from <see cref="BuildAddMovie"/>.</param>
    /// <param name="dryRun">True (default) builds the body and sends nothing.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The result: created, created-without-readable-id, already-exists or rejected.</returns>
    public async Task<MovieSubtitlesAddMovieResult> AddMovieAsync(
        MovieSubtitlesAddMovie addMovie, bool dryRun = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(addMovie);
        var (body, boundary) = BuildAddMovieBody(addMovie);
        if (dryRun)
        {
            // The same body as in the real case, not a byte on the wire.
            return new MovieSubtitlesAddMovieResult(
                false, null, null, null, body.Length, boundary, MovieSubtitlesAddOutcome.DryRun, null);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/add-movie.php");
        request.Headers.Referrer = new Uri(BaseUrl + "/add-movie.php");
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType =
            System.Net.Http.Headers.MediaTypeHeaderValue.Parse("multipart/form-data; boundary=" + boundary);

        DebugTrace?.Invoke(SiteTrace.Call("POST", BaseUrl + "/add-movie.php"));
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        LastStatus = (int)response.StatusCode;
        DebugTrace?.Invoke(SiteTrace.Response("POST", BaseUrl + "/add-movie.php", LastStatus));
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var plain = TagStripper.Replace(Regex.Replace(text, "\\s+", " ", RegexOptions.CultureInvariant), " ")
            .Trim();

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            return new MovieSubtitlesAddMovieResult(
                false, status, "HTTP " + status.ToString(CultureInfo.InvariantCulture), plain,
                body.Length, boundary, MovieSubtitlesAddOutcome.HttpError, null);
        }

        var verdict = ClassifyAddMovieAnswer(plain);
        if (verdict == MovieSubtitlesAddOutcome.Rejected)
        {
            // No marker: the site did NOT create — so nothing is looked up either, because there is
            // nothing to find. "Created" is only claimed by whoever read the site's sentence.
            return new MovieSubtitlesAddMovieResult(
                false, (int)response.StatusCode, "no creation marker — " + Excerpt(plain), plain,
                body.Length, boundary, MovieSubtitlesAddOutcome.Rejected, null);
        }

        // Both proven responses lead to EXACTLY ONE follow-up search — and to no second POST.
        var check = await TryCheckForAddAsync(addMovie, cancellationToken).ConfigureAwait(false);
        var id = check.Status == MovieSubtitlesAddStatus.Take ? check.MovieId : null;

        if (verdict == MovieSubtitlesAddOutcome.Exists)
        {
            // The site refuses the creation. Whether it carries the film is stated by the follow-up search alone; if
            // it does not name it, it stays at "already exists, id not readable" — no second attempt.
            return new MovieSubtitlesAddMovieResult(
                false, (int)response.StatusCode, AddMovieExistsMarker, plain, body.Length, boundary,
                id is > 0 ? MovieSubtitlesAddOutcome.Exists : MovieSubtitlesAddOutcome.ExistsUnknownId,
                id);
        }

        return new MovieSubtitlesAddMovieResult(
            true,
            (int)response.StatusCode,
            null,
            plain,
            body.Length,
            boundary,
            id is > 0 ? MovieSubtitlesAddOutcome.Created : MovieSubtitlesAddOutcome.CreatedIdUnknown,
            id);
    }

    /// <summary>
    /// TM-16: the follow-up search after creating — retried up to four times with short pauses,
    /// because the site may need a moment before the new film appears in its search. Every attempt
    /// asks the site freshly, bypassing the shelf, so a stale cached list cannot hide the new entry.
    /// A proven answer (Take or Refuse) ends early; after all attempts the last readable answer stands.
    /// </summary>
    private async Task<MovieSubtitlesAddCheck> TryCheckForAddAsync(
        MovieSubtitlesAddMovie addMovie, CancellationToken cancellationToken)
    {
        // operator 31.12.2026: the id is added almost instantly, but one follow-up pass is not always
        // enough — the search may answer before the entry is visible. Four attempts with 1 s / 2 s / 4 s
        // pauses keep the total wait under 10 s and let the site settle.
        int[] delays = { 1000, 2000, 4000 };
        MovieSubtitlesAddCheck last = new(MovieSubtitlesAddStatus.Unclear, null, 0, 0, 0);
        for (var attempt = 0; attempt <= delays.Length; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(delays[attempt - 1], cancellationToken).ConfigureAwait(false);
            }

            try
            {
                last = await CheckForAddAsync(addMovie.Name, addMovie.Year, fresh: true, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                last = new MovieSubtitlesAddCheck(MovieSubtitlesAddStatus.Unclear, null, 0, 0, 0);
            }

            // A definitive answer ends the retry ladder: either we have a number, or the page says no.
            if (last.Status is MovieSubtitlesAddStatus.Take or MovieSubtitlesAddStatus.Refuse)
            {
                return last;
            }
        }

        return last;
    }

    /// <summary>
    /// TM-16: the one search BEFORE creating — and at the same time the resolution. It queries the
    /// spellings from <see cref="SearchTerms"/> one after the other (the title, the title without a leading
    /// article, the inverted form <c>Sample Film, The</c>), collects the title hits and decides
    /// by <see cref="ResolveForAdd"/>.
    /// <para>
    /// WHY ONE SEARCH ROUND AND NOT TWO: "search exactly once before creating" means that the
    /// question "which number does the film have" and the question "does it exist already" use the same answer.
    /// Two rounds would be two answers, and the second could refute the first.
    /// </para>
    /// <para>
    /// AN UNREADABLE RESPONSE IS NO ANSWER: only once at least one spelling has answered
    /// readably may "does not exist" hold (<see cref="MovieSubtitlesAddStatus.Create"/>).
    /// If none answers, the result is <see cref="MovieSubtitlesAddStatus.Unclear"/> — and then
    /// nothing is created.
    /// </para>
    /// </summary>
    /// <param name="title">The film title.</param>
    /// <param name="year">The year; 0 is no statement and is rejected.</param>
    /// <param name="fresh">True: bypass the shelf for every spelling of this search.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The decision; <see cref="MovieSubtitlesAddCheck.Answers"/> names the readable answers.</returns>
    public async Task<MovieSubtitlesAddCheck> CheckForAddAsync(
        string? title, int year, bool fresh = false, CancellationToken cancellationToken = default)
    {
        if (year <= 0)
        {
            throw new ArgumentException("year missing — without it the comparison is not narrow", nameof(year));
        }

        var terms = SearchTerms(title);
        if (terms.Count == 0)
        {
            throw new ArgumentException("title missing — nothing to look for", nameof(title));
        }

        var matches = new List<MovieSubtitlesMovie>();
        var seen = new HashSet<int>();
        var answers = 0;
        foreach (var term in terms)
        {
            IReadOnlyList<MovieSubtitlesMovie> films;
            try
            {
                films = await SearchAsync(term, fresh, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // This spelling was not readable. It does NOT count as an answer — the next one
                // gets its attempt, and whether anything was readable at all is stated by `answers`.
                continue;
            }

            answers++;
            foreach (var film in TitleMatches(films, title))
            {
                if (seen.Add(film.Id))
                {
                    matches.Add(film);
                }
            }

            // A hit with THIS year ends the search: a further spelling can only repeat the answer,
            // and the site is a side job, not a cache.
            if (matches.Any(f => f.Year == year))
            {
                break;
            }
        }

        return ClassifyForAdd(matches, year, answers);
    }

    private static bool IsSubtitleName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && (name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

    private static bool IsRedirect(System.Net.HttpStatusCode status) => status is
        System.Net.HttpStatusCode.MovedPermanently or System.Net.HttpStatusCode.Found
        or System.Net.HttpStatusCode.SeeOther or System.Net.HttpStatusCode.TemporaryRedirect
        or System.Net.HttpStatusCode.PermanentRedirect;

    /// <summary>The file name from a target — brackets, dots and umlauts stay as they stand.</summary>
    private static string FileNameOf(string target)
    {
        var cut = target.LastIndexOf('/');
        var name = cut >= 0 ? target[(cut + 1)..] : target;
        try
        {
            return Uri.UnescapeDataString(name);
        }
        catch (UriFormatException)
        {
            return name;
        }
    }

    /// <summary>Does the file name carry the language code as its own segment (<c>…MA.en.srt</c>, <c>…part1.ru.srt</c>)?</summary>
    private static bool CarriesLanguage(string fileName, string? code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return false;
        }

        var name = fileName.ToLowerInvariant();
        var needle = "." + code.ToLowerInvariant();
        return name.Contains(needle + ".", StringComparison.Ordinal)
            || name.EndsWith(needle, StringComparison.Ordinal);
    }

    /// <summary>Percent-encodes only what a path cannot carry; brackets, commas and apostrophes stay.</summary>
    private static string EscapePath(string path)
    {
        const string Keep = "-._~/,()'!&+@;=:$";
        var builder = new StringBuilder(path.Length + 8);
        foreach (var b in Encoding.UTF8.GetBytes(path))
        {
            var c = (char)b;
            if (char.IsAsciiLetterOrDigit(c) || Keep.Contains(c, StringComparison.Ordinal))
            {
                builder.Append(c);
            }
            else
            {
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    /// <summary>"O Beautiful (2002) (2002)" -> ("O Beautiful", 2002) — the LAST year bracket counts.</summary>
    private static (string Name, int Year) SplitTitleYear(string? text)
    {
        var name = Clean(text ?? string.Empty);
        var m = TrailingYear.Match(name);
        if (!m.Success
            || !int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var year))
        {
            return (name, 0);
        }

        name = name[..m.Index].Trim();

        // If the same year stands a second time in front, it is the repetition of the title, not its text.
        var again = TrailingYear.Match(name);
        if (again.Success && again.Groups[1].Value == m.Groups[1].Value)
        {
            name = name[..again.Index].Trim();
        }

        return (name, year);
    }

    private static string Clean(string html)
    {
        var text = System.Net.WebUtility.HtmlDecode(TagStripper.Replace(html, string.Empty));
        return Regex.Replace(text, "\\s+", " ", RegexOptions.CultureInvariant).Trim();
    }

    private static string FirstNumber(string html)
    {
        var m = Regex.Match(html, "\\d+", RegexOptions.CultureInvariant);
        return m.Success ? m.Value : "0";
    }

    private static int ToInt(string text) =>
        int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private async Task<string> GetTextAsync(
        string url, string? referer, CancellationToken cancellationToken, bool tolerateErrorStatus = false)
    {
        // SR-34: every page of this client goes through the one shelf — the subtitle page (TM-14)
        // and the upload check were the two paths that asked the site on every call.
        HtmlShelf.Fetch geholt = await HtmlShelf.GetAsync(
            "mst",
            url,
            async token =>
            {
                using var response = await SendAsync(url, referer, token).ConfigureAwait(false);
                int stand = (int)response.StatusCode;
                if (!response.IsSuccessStatusCode)
                {
                    return new HtmlShelf.Fetch(stand, null);
                }

                // QA-06: a page is read only up to 8 MB.
                byte[]? bytes = await BodyLimit.ReadAsync(response, BodyLimit.Text, token).ConfigureAwait(false);
                return new HtmlShelf.Fetch(stand, bytes is null ? null : Encoding.UTF8.GetString(bytes));
            },
            cancellationToken,
            _logger).ConfigureAwait(false);

        if (!tolerateErrorStatus && (geholt.Status < 200 || geholt.Status > 299))
        {
            throw new HttpRequestException("moviesubtitles.org answered HTTP " + geholt.Status.ToString(CultureInfo.InvariantCulture));
        }

        return geholt.Body ?? throw new IOException("page larger than " + BodyLimit.Describe(BodyLimit.Text));
    }

    private async Task<byte[]> GetBytesAsync(string url, string? referer, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(url, referer, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await BodyLimit.ReadAsync(response, BodyLimit.SingleSubtitle, cancellationToken).ConfigureAwait(false)
               ?? throw new IOException("file larger than " + BodyLimit.Describe(BodyLimit.SingleSubtitle));
    }

    private async Task<HttpResponseMessage> SendAsync(string url, string? referer, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(referer))
        {
            request.Headers.Referrer = new Uri(referer);
        }

        // A caller that follows redirects itself gets the file bytes straight from here; one that does
        // not (a test handler) gets the 302 and its Location. Both are read below.
        DebugTrace?.Invoke(SiteTrace.Call("GET", url));
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        LastStatus = (int)response.StatusCode;
        DebugTrace?.Invoke(SiteTrace.Response("GET", url, LastStatus));
        return response;
    }
}

/// <summary>
/// TM-14: one language of the site's own table — the select value, the display name as the form spells
/// it, and the code the site writes into the download name.
/// </summary>
/// <param name="Code">The value of <c>&lt;option value="…"&gt;</c>, which is also what the upload sends.</param>
/// <param name="Name">The display name, verbatim — <c>portugese(br)</c> keeps the site's spelling.</param>
/// <param name="FileCode">The code as it appears in <c>files/…</c>; measured for <c>en</c> and <c>ru</c>,
/// and by construction the select value itself (this site does not use an ISO3 form).</param>
public sealed record MovieSubtitlesLanguage(string Code, string Name, string FileCode);

/// <summary>
/// TM-14: one film of a list — the id is the <c>tvid</c> of the upload form, one number, global.
/// </summary>
/// <param name="Id">The film id.</param>
/// <param name="Name">The name as the site writes it, with the article behind a comma when it has one.</param>
/// <param name="Year">The four-digit year, 0 when the row states none.</param>
/// <param name="Languages">The language codes of the row's flags; empty in the search and upload views.</param>
public sealed record MovieSubtitlesMovie(int Id, string Name, int Year, IReadOnlyList<string> Languages);

/// <summary>
/// TM-14: one entry of a film page.
/// </summary>
/// <param name="SubtitleId">The id used by <c>subtitle-&lt;id&gt;.html</c> and <c>download-&lt;id&gt;.html</c>.</param>
/// <param name="Language">The site's code, taken from the flag image of the entry's own block.</param>
/// <param name="Rip">The rip cell, empty when the entry has none — and free values occur
/// (<c>1080p</c>, <c>720p.BlueRay</c>), which is why reading never insists on the nine form values.</param>
/// <param name="Release">The release cell, often empty although the title states it.</param>
/// <param name="Parts">The <c>parts</c> cell — 1 for a single file, 2..3 for a cut film.</param>
/// <param name="Title">The entry's title line, which carries the site's own pattern
/// <c>&lt;Titel&gt; &lt;Jahr&gt; &lt;language&gt; subtitles (&lt;Rip&gt;.&lt;Release&gt;)</c>.</param>
/// <param name="Uploaded">The upload timestamp as written.</param>
/// <param name="Downloads">The download counter, 0 when absent.</param>
public sealed record MovieSubtitlesEntry(
    string SubtitleId, string Language, string Rip, string Release, int Parts,
    string Title, string Uploaded, int Downloads);

/// <summary>
/// TM-14: a parsed film page — heading and entries, plus the language sections the page groups them by.
/// </summary>
/// <param name="Name">The film's name from the heading, without the year.</param>
/// <param name="Year">The year from the heading; 0 when the heading states none.</param>
/// <param name="Downloads">The download counter of the page, 0 for a film without entries.</param>
/// <param name="Sections">The language codes of the section headings, in page order — the cross-check
/// against the flags.</param>
/// <param name="Entries">The entries in page order.</param>
public sealed record MovieSubtitlesMoviePage(
    string Name, int Year, int Downloads, IReadOnlyList<string> Sections, IReadOnlyList<MovieSubtitlesEntry> Entries);

/// <summary>
/// TM-14: one entry's own page.
/// </summary>
/// <param name="MovieId">The film id from the <c>Back to …</c> link; 0 for the garbage signature.</param>
/// <param name="MovieName">The film's name from the heading.</param>
/// <param name="Year">The year from the heading, 0 when it states none.</param>
/// <param name="Language">The site's code from the description's flag, empty when it carries none.</param>
/// <param name="Rip">The rip the page states, empty when it states none.</param>
/// <param name="Release">The release the page states, empty when it states none.</param>
/// <param name="FileNames">The candidate file names the page lists — a HINT, not the archive's content.</param>
/// <param name="Parts">The <c>parts</c> the page states, 0 when it states none.</param>
/// <param name="Size">The size as written.</param>
/// <param name="Uploaded">The upload timestamp as written.</param>
/// <param name="Downloads">The download counter as written.</param>
/// <param name="DownloadId">The id of the <c>download-&lt;id&gt;.html</c> link.</param>
public sealed record MovieSubtitlesSubtitlePage(
    int MovieId, string MovieName, int Year, string Language, string Rip, string Release,
    IReadOnlyList<string> FileNames, int Parts, string Size, string Uploaded, string Downloads,
    string DownloadId)
{
    /// <summary>Is the page worth an entry in the store? It needs a film id and at least one file name.</summary>
    public bool IsUsable => MovieId > 0 && FileNames.Count > 0;
}

/// <summary>
/// TM-14: what a download produced — and WHICH file, because the case matters.
/// </summary>
/// <param name="Name">The name of the returned member (or of the bare <c>.srt</c>).</param>
/// <param name="Data">The bytes, untouched.</param>
/// <param name="Members">All <c>.srt</c> members of the archive (one entry for a bare file).</param>
/// <param name="PickedByLanguage">True when the choice was made by the language code in the name,
/// false when the first member was taken because none carried it.</param>
public sealed record MovieSubtitlesDownload(
    string Name, byte[] Data, IReadOnlyList<string> Members, bool PickedByLanguage)
{
    /// <summary>More than one file back: a cut film in <c>.partN</c> segments, not a pack.</summary>
    public bool IsMultiPart => Members.Count > 1;
}

/// <summary>
/// TM-14: one file of an upload — used for <c>UFile2</c>/<c>UFile3</c>.
/// </summary>
/// <param name="FileName">The name in the multipart part.</param>
/// <param name="Data">The bytes.</param>
public sealed record MovieSubtitlesUploadFile(string FileName, byte[] Data);

/// <summary>
/// TM-14: one part of the upload form — a text field, or a file field with its bytes.
/// </summary>
/// <param name="Name">The form field's name, verbatim.</param>
/// <param name="Value">The value of a text field; empty for a file part.</param>
/// <param name="FileName">The file name for a file part; null for a text field.</param>
/// <param name="Data">The bytes for a file part; null for a text field.</param>
public sealed record MovieSubtitlesUploadPart(string Name, string Value, string? FileName, byte[]? Data)
{
    /// <summary>A text field.</summary>
    /// <param name="name">The field's name.</param>
    /// <param name="value">The field's value.</param>
    /// <returns>The part.</returns>
    public static MovieSubtitlesUploadPart Field(string name, string value) => new(name, value, null, null);

    /// <summary>A file part.</summary>
    /// <param name="name">The field's name.</param>
    /// <param name="fileName">The file name.</param>
    /// <param name="data">The bytes.</param>
    /// <returns>The part.</returns>
    public static MovieSubtitlesUploadPart File(string name, string fileName, byte[] data) =>
        new(name, string.Empty, fileName, data);
}

/// <summary>
/// TM-14: a finished upload payload — the form's parts in the form's order, plus the two derived names.
/// </summary>
/// <param name="Parts">The parts in the order the page sends them.</param>
/// <param name="LanguageName">The language as the page spells it.</param>
/// <param name="SiteCode">The site's code for it — what the <c>lang</c> field carries.</param>
/// <param name="ReleaseGroup">The release group derived from the release name; empty when it states none.</param>
public sealed record MovieSubtitlesUpload(
    IReadOnlyList<MovieSubtitlesUploadPart> Parts, string LanguageName, string SiteCode, string ReleaseGroup)
{
    /// <summary>The text fields in order — what a test reads to check names and order.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Fields =>
        Parts.Where(p => p.FileName is null)
            .Select(p => new KeyValuePair<string, string>(p.Name, p.Value))
            .ToArray();

    /// <summary>The file parts in order (UFile, UFile2, UFile3).</summary>
    public IReadOnlyList<MovieSubtitlesUploadPart> Files =>
        Parts.Where(p => p.FileName is not null).ToArray();
}

/// <summary>
/// TM-14: what an upload did — or what it would have sent, in a dry run.
/// </summary>
/// <param name="Sent">False in a dry run; nothing left the process.</param>
/// <param name="Status">The HTTP status, null in a dry run.</param>
/// <param name="Response">The response text with tags and whitespace collapsed, null in a dry run.</param>
/// <param name="BodyBytes">The size of the multipart body that was (or would be) sent.</param>
/// <param name="Boundary">The multipart boundary used.</param>
public sealed record MovieSubtitlesUploadResult(
    bool Sent, int? Status, string? Response, int BodyBytes, string Boundary);

/// <summary>
/// TM-16: the payload of the create form (<c>add-movie.php</c>) — <c>name</c>, <c>year</c>,
/// <c>go</c>, in the site's order.
/// </summary>
/// <param name="Name">The title as it is sent (trimmed).</param>
/// <param name="Year">The year as it is sent.</param>
/// <param name="Parts">The field parts in the order of the form.</param>
public sealed record MovieSubtitlesAddMovie(
    string Name, int Year, IReadOnlyList<MovieSubtitlesUploadPart> Parts)
{
    /// <summary>The text fields in order — what a check reads to prove names and order.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Fields =>
        Parts.Where(p => p.FileName is null)
            .Select(p => new KeyValuePair<string, string>(p.Name, p.Value))
            .ToArray();
}

/// <summary>
/// TM-16/TM-16: the outcomes of a create attempt.
/// </summary>
public static class MovieSubtitlesAddOutcome
{
    /// <summary>Dry run: the body was built, nothing was sent.</summary>
    public const string DryRun = "dry-run";

    /// <summary>The site said "Movie has been added", and the follow-up search named the new film's number.</summary>
    public const string Created = "created";

    /// <summary>The site said "Movie has been added", the follow-up search named no number: "created, id not readable".</summary>
    public const string CreatedIdUnknown = "created-id-unknown";

    /// <summary>
    /// TM-16: the site said "This Movie already exist" — it created NOTHING, and the follow-up search
    /// nevertheless named a number (the film is therefore findable). No second create attempt.
    /// </summary>
    public const string Exists = "exists";

    /// <summary>
    /// TM-16: the site said "This Movie already exist", but the follow-up search named no number. Measured
    /// live: exactly that happens with a film just created that the site does not (yet) carry anywhere.
    /// </summary>
    public const string ExistsUnknownId = "exists-id-not-readable";

    /// <summary>
    /// TM-16: HTTP 2xx, but NO proven marker — the site did not create (measured live: the
    /// unchanged form, 8399 bytes, without a message). <c>Ok = false</c>, the text excerpt is the reason.
    /// </summary>
    public const string Rejected = "rejected";

    /// <summary>No 2xx — the status is the reason, the site's text comes along.</summary>
    public const string HttpError = "http-error";
}

/// <summary>
/// TM-16: what a create attempt yielded — including the question whether the number was readable.
/// </summary>
/// <param name="Ok">True only on HTTP 2xx. A 2xx does NOT say that the id is known — that is said by
/// <paramref name="Outcome"/>.</param>
/// <param name="Status">The HTTP status; null in the dry run.</param>
/// <param name="Reason">The reason of a rejection (<c>HTTP 503</c>), otherwise null.</param>
/// <param name="Response">The text of the response, tags and whitespace collapsed; null in the dry run.</param>
/// <param name="BodyBytes">The size of the body that was (or in the dry run: would have been) sent.</param>
/// <param name="Boundary">The multipart boundary.</param>
/// <param name="Outcome">One of the values from <see cref="MovieSubtitlesAddOutcome"/>.</param>
/// <param name="MovieId">The number of the new film — set only when the follow-up search named it.</param>
public sealed record MovieSubtitlesAddMovieResult(
    bool Ok, int? Status, string? Reason, string? Response, int BodyBytes, string Boundary,
    string Outcome, int? MovieId);

/// <summary>
/// TM-16: the three outcomes of the question "may I create the film?" — plus the case that the question
/// could not be answered. The caller decides from that whether it sends.
/// </summary>
public static class MovieSubtitlesAddStatus
{
    /// <summary>The title stands there with THIS year: take that number, create nothing.</summary>
    public const string Take = "take";

    /// <summary>The title stands there, but not with this year: create nothing, do not upload.</summary>
    public const string Refuse = "refuse";

    /// <summary>No title hit, and the search answered readably: create.</summary>
    public const string Create = "create";

    /// <summary>No readable answer — "does not exist" is therefore not proven: create nothing.</summary>
    public const string Unclear = "unclear";
}

/// <summary>
/// TM-16: the decision before creating — it belongs in the result, not only in the log.
/// </summary>
/// <param name="Status">One of the values from <see cref="MovieSubtitlesAddStatus"/>.</param>
/// <param name="MovieId">The number to take — only with <see cref="MovieSubtitlesAddStatus.Take"/>.</param>
/// <param name="FoundYear">The year under which the title already stands (0 = the site names none);
/// only of significance with <see cref="MovieSubtitlesAddStatus.Refuse"/>.</param>
/// <param name="Hits">How many rows carry the title — 2 and more means "not unambiguous", and
/// then nothing is created either.</param>
/// <param name="Answers">How many search terms answered readably.</param>
public sealed record MovieSubtitlesAddCheck(
    string Status, int? MovieId, int FoundYear, int Hits, int Answers);
