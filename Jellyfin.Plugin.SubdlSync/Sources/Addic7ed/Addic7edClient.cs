// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it under the terms of the
// GNU General Public License as published by the Free Software Foundation, either version 3 of the
// License, or (at your option) any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY;
// without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Sources;

namespace Jellyfin.Plugin.SubScribe.Sources.Addic7ed;

/// <summary>
/// One subtitle file the site offers — a row of the season table or a block of a page.
/// </summary>
/// <param name="Season">The season the row names (0 = the page carries none).</param>
/// <param name="Episode">The episode the row names (0 = the page carries none).</param>
/// <param name="Printed">The language as the site prints it (<c>German</c>).</param>
/// <param name="Version">The version/release name the row carries (<c>720p HDTV</c>, <c>FEVER</c>).</param>
/// <param name="SubId">The site's file number (the first number of the download path).</param>
/// <param name="DownloadPath">The path of the file on the site (<c>/updated/11/42883/19</c>).</param>
/// <param name="Completed">The row says <c>Completed</c>.</param>
/// <param name="Corrected">The row carries the "Corrected" mark.</param>
/// <param name="HearingImpaired">The row carries the "Hearing Impaired" mark.</param>
/// <param name="Downloads">The number of fetches the row names (0 = none named).</param>
/// <param name="Uploader">Who put the file there (empty when the row does not say).</param>
public sealed record Addic7edRow(
    int Season,
    int Episode,
    string Printed,
    string Version,
    string SubId,
    string DownloadPath,
    bool Completed,
    bool Corrected,
    bool HearingImpaired,
    long Downloads,
    string Uploader);

/// <summary>
/// The answer of a page or a season table.
/// </summary>
/// <param name="Rows">The rows in the site's order.</param>
/// <param name="Status">The HTTP status (0 = no request went out).</param>
/// <param name="Error">Why it failed, when it did.</param>
public sealed record Addic7edAnswer(IReadOnlyList<Addic7edRow> Rows, int Status, string? Error)
{
    /// <summary>Gets F-M1145: true when the page came out of the shelf — no request went out.</summary>
    public bool ServedFromCache { get; init; }
}

/// <summary>
/// What the name search found: the site's series number, its film number, or — when the site answers
/// with its flat result list instead of a redirect — the slug of the episode line.
/// </summary>
/// <param name="Kind">One of <c>show</c>, <c>movie</c>, <c>slug</c>, <c>none</c>.</param>
/// <param name="Number">The series or film number the site redirected to (0 = none).</param>
/// <param name="Slug">The series slug out of the result list (empty = none).</param>
/// <param name="Status">The HTTP status (0 = no request went out).</param>
/// <param name="Note">What the site answered, in one line — for the log.</param>
public sealed record Addic7edResolve(string Kind, int Number, string Slug, int Status, string? Note)
{
    /// <summary>Nothing found.</summary>
    public static Addic7edResolve Nichts(int status, string? note) => new("none", 0, string.Empty, status, note);

    /// <summary>Gets whether the search found anything at all.</summary>
    public bool Found => Kind is not "none";
}

/// <summary>
/// The answer of a download.
/// </summary>
/// <param name="Bytes">The subtitle file, unchanged.</param>
/// <param name="FileName">The name the site gave the file.</param>
/// <param name="Status">The HTTP status (0 = no request went out).</param>
/// <param name="Error">Why it failed, when it did.</param>
public sealed record Addic7edDownload(byte[] Bytes, string FileName, int Status, string? Error);

/// <summary>
/// F-M1126: the client of addic7ed.com — a subtitle site with NO interface, and every one of these
/// measured facts (20.12.2026, 36 requests) shapes the code below.
/// <list type="number">
/// <item><b>It is addressed by NAME.</b> <c>/search.php?search=&lt;name&gt;</c> answers a 302 onto
/// <c>/show/&lt;id&gt;</c> resp. <c>/movie/&lt;id&gt;</c> when the title is exact, and a flat list of at
/// most 50 EPISODES when it is not. There is no IMDb route: <c>tt0944947</c> and <c>0944947</c> both
/// answer <c>0 results found</c>, and the series page carries no external id at all.</item>
/// <item><b>A season is one request.</b>
/// <c>/ajax_loadShow.php?show=&lt;id&gt;&amp;season=&lt;S&gt;&amp;langs=|&lt;id&gt;|&amp;hd=-1&amp;hi=-1</c>
/// returns the 11-column table of that season. The language filter is PIPE-separated and NUMERIC; the
/// same filter without pipes (<c>langs=11</c>) is read as English without a word of complaint.</item>
/// <item><b>An unknown language answers 200 with every language.</b> Measured: a text code, an invalid
/// id, Klingon and Hindi all deliver the whole list. The parser therefore checks the language of every
/// single row, and the engine throws away everything that does not match.</item>
/// <item><b>The download needs a Referer.</b> Without it the site answers 302 onto the episode page and
/// nothing is fetched; with a referer anywhere on the same domain it delivers the file
/// (<c>text/srt</c>). The handle therefore carries the page the row came from.</item>
/// <item><b>There is no container.</b> No ZIP, no torrent, no "download all"; the only multi-download
/// (<c>/downloadmultiple.php</c>) answers 302 onto <c>/login.php</c> without an account.</item>
/// </list>
/// </summary>
public sealed class Addic7edClient
{
    /// <summary>The site's address.</summary>
    public const string BaseUrl = "https://www.addic7ed.com";

    /// <summary>The series page a redirect leads to.</summary>
    public const string ShowPfad = "/show/";

    /// <summary>The film page a redirect leads to.</summary>
    public const string MoviePfad = "/movie/";


    /// <summary>
    /// F-M1145: how long a season table may serve. One hour, the same as every other page answer —
    /// long enough to cover a run over a season, short enough that a newly added subtitle is seen.
    /// </summary>
    public static readonly TimeSpan SeasonPageLifetime = TimeSpan.FromMinutes(60);

    /// <summary>One row of the season table.</summary>
    private static readonly Regex TabellenZeile = new(
        "<tr class=\"(?:epodd|epeven)[^\"]*\">(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase);

    /// <summary>One cell of a row.</summary>
    private static readonly Regex Zelle = new("<td[^>]*>(.*?)</td>", RegexOptions.Singleline | RegexOptions.IgnoreCase);

    /// <summary>The line that opens a block of a page (<c>Version FEVER, Duration: 0.00</c>).</summary>
    private static readonly Regex Block = new(
        "Version\\s+([^,<]{1,80}?),\\s*Duration", RegexOptions.Singleline | RegexOptions.IgnoreCase);

    /// <summary>The language cell of a block — plain text, not a code.</summary>
    private static readonly Regex SprachZelle = new(
        "class=\"language\">\\s*([^<]*)", RegexOptions.IgnoreCase);

    /// <summary>The download link of a block or a row.</summary>
    private static readonly Regex DownloadLink = new(
        "href=\"/((?:original|updated)/[^\"]+)\"", RegexOptions.IgnoreCase);

    /// <summary>The number of fetches a block names.</summary>
    private static readonly Regex Abrufe = new("([\\d.,]+)\\s*Downloads", RegexOptions.IgnoreCase);

    /// <summary>Who uploaded the file.</summary>
    private static readonly Regex Hochlader = new(
        "uploaded by <a href='/user/\\d+'\\s*>([^<]+)</a>", RegexOptions.IgnoreCase);

    /// <summary>One line of the flat result list (<c>serie/Show/1/1/Title</c>).</summary>
    private static readonly Regex TrefferZeile = new(
        "href=\"serie/(?<slug>[^/\"]+)/(?<s>\\d+)/(?<e>\\d+)/[^\"]*\"[^>]*>(?<text>[^<]*)</a>",
        RegexOptions.IgnoreCase);

    /// <summary>The file name the site sends along with the body.</summary>
    private static readonly Regex DateiName = new(
        "filename=\"?([^\";]+)\"?", RegexOptions.IgnoreCase);

    private static readonly Regex Tags = new("<[^>]+>", RegexOptions.Singleline);

    private readonly HttpClient _http;
    private readonly Action<string>? _trace;
    private readonly Microsoft.Extensions.Logging.ILogger? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="Addic7edClient"/> class.
    /// </summary>
    /// <param name="http">The run's HttpClient — passed in, never built here (F-M547).</param>
    /// <param name="trace">Optional recorder (diagnostics only).</param>
    /// <param name="logger">For the page shelf's read and write lines (F-M1162).</param>
    public Addic7edClient(HttpClient http, Action<string>? trace = null,
        Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _trace = trace;
        _logger = logger;
    }

    /// <summary>Gets the status of the last response (0 = no fetch).</summary>
    public int LastStatus { get; private set; }

    /// <summary>F-M769: sets the status back to zero — a search without a request inherits nothing.</summary>
    public void ResetStatus() => LastStatus = 0;

    /// <summary>
    /// Resolves a name to the site's number. The redirect is NOT read off the header: the run's
    /// HttpClient follows it, and the page the answer ends on names the kind (<c>/show/1245</c>,
    /// <c>/movie/105322</c>). Only when the site answers the search page itself is the flat result list
    /// read — it names episodes, not titles, and is capped at 50 rows.
    /// </summary>
    /// <param name="name">The title, as it is written.</param>
    /// <param name="isSeries">True for a series, false for a film.</param>
    /// <param name="season">The season (0 = not asked).</param>
    /// <param name="episode">The episode (0 = not asked).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What the site answered.</returns>
    public async Task<Addic7edResolve> ResolveAsync(
        string name, bool isSeries, int season, int episode, CancellationToken ct)
    {
        ResetStatus();
        if (string.IsNullOrWhiteSpace(name))
        {
            return Addic7edResolve.Nichts(0, "no name");
        }

        // F-M1142 (operator order 23.12.2026: "Laesst sich das cachen?"): the site's OWN number for
        // this name is remembered once — measured in one prod run: 43 requests of 10 to 38 s, all of
        // them the same series resolved again. Only a number the site really named is stored.
        if (SiteNumberCache.TryGetValue("addic7ed", name, null, out string? gemerkt)
            && !string.IsNullOrWhiteSpace(gemerkt))
        {
            string[] teile = gemerkt.Split('|');

            // F-M1154: the search page does not always hand over a series NUMBER — when it answers
            // the flat result list, the only lasting thing it names is the SLUG. That slug was
            // thrown away, so every single episode of that title paid the same search again
            // (measured 24.12.2026: 793 searches for 66 titles, 213 of them real, median 7.1 s,
            // 31.6 s at the top — Star Trek Picard paid it once per episode). The slug addresses the
            // episode page just as well, so it is kept like the number.
            if (teile.Length >= 2
                && teile[0] == "slug"
                && !string.IsNullOrWhiteSpace(teile[1]))
            {
                LastStatus = 200;
                _trace?.Invoke($"addic7ed Kennung \"{teile[1]}\" für \"{name}\" aus dem Regal (F-M1154)");
                return new Addic7edResolve("slug", 0, teile[1], 200, "remembered (F-M1154)");
            }

            if (teile.Length >= 2
                && teile[0] is "show" or "movie"
                && int.TryParse(teile[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int zahl)
                && zahl > 0)
            {
                LastStatus = 200;
                _trace?.Invoke($"addic7ed Nummer {zahl} für \"{name}\" aus dem Regal (F-M1142)");
                return new Addic7edResolve(teile[0], zahl, teile.Length > 2 ? teile[2] : string.Empty, 200, "remembered (F-M1142)");
            }
        }

        string adresse = BaseUrl + "/search.php?search=" + Uri.EscapeDataString(name.Trim());
        using HttpResponseMessage antwort = await SendeAsync(
            adresse, BaseUrl + "/", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        LastStatus = (int)antwort.StatusCode;

        if (!antwort.IsSuccessStatusCode)
        {
            return Addic7edResolve.Nichts(LastStatus, "addic7ed.com answered HTTP " + LastStatus.ToString(CultureInfo.InvariantCulture));
        }

        string pfad = antwort.RequestMessage?.RequestUri?.AbsolutePath ?? "/search.php";

        if (pfad.StartsWith(ShowPfad, StringComparison.Ordinal)
            && int.TryParse(pfad[ShowPfad.Length..].Trim('/'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int showId)
            && showId > 0)
        {
            // F-M1142: the number the site named is kept — the next episode of this series reads it
            // instead of paying the same 10 to 38 s again.
            SiteNumberCache.PutValue("addic7ed", name, null, "show|" + showId.ToString(CultureInfo.InvariantCulture));
            return new Addic7edResolve("show", showId, string.Empty, LastStatus, "series " + showId.ToString(CultureInfo.InvariantCulture));
        }

        if (pfad.StartsWith(MoviePfad, StringComparison.Ordinal)
            && int.TryParse(pfad[MoviePfad.Length..].Trim('/'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int movieId)
            && movieId > 0)
        {
            SiteNumberCache.PutValue("addic7ed", name, null, "movie|" + movieId.ToString(CultureInfo.InvariantCulture)); // F-M1142
            return new Addic7edResolve("movie", movieId, string.Empty, LastStatus, "film " + movieId.ToString(CultureInfo.InvariantCulture));
        }

        // The site answered the search page: the flat list of episodes (50 rows at most).
        string html = await antwort.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!isSeries)
        {
            // The list carries episode lines; a film that lands here was not resolved to a film page.
            return Addic7edResolve.Nichts(LastStatus, "the result list carries no film page");
        }

        IReadOnlyList<(string Slug, int Season, int Episode, string Text)> zeilen = ParseSuche(html);
        var passend = zeilen
            .Where(z => z.Season == season && z.Episode == episode)
            .ToList();

        if (passend.Count == 0)
        {
            return Addic7edResolve.Nichts(
                LastStatus,
                zeilen.Count.ToString(CultureInfo.InvariantCulture) + " result row(s), none for S"
                + season.ToString(CultureInfo.InvariantCulture) + "E" + episode.ToString(CultureInfo.InvariantCulture));
        }

        // Several series may carry the same S/E; the one whose line carries the wanted name wins,
        // otherwise the site's first. Compared in the punctuation-free form (F-M1154): the printed row
        // carries the episode title behind a colon and a dash.
        string gesucht = Addic7edLanguages.TitelForm(name);
        string slug = passend.FirstOrDefault(z =>
            Addic7edLanguages.TitelForm(z.Text).Contains(gesucht, StringComparison.Ordinal)).Slug;
        bool benannt = !string.IsNullOrEmpty(slug);
        if (!benannt)
        {
            slug = passend[0].Slug;
        }

        // F-M1154: only a slug the site named FOR THIS TITLE is kept — the next episode of this title
        // then reads it instead of paying the same search again. The fallback row (several series on
        // the same S/E, none carrying our name) is a guess and is never remembered.
        if (benannt)
        {
            SiteNumberCache.PutValue("addic7ed", name, null, "slug|" + slug);
        }

        return new Addic7edResolve("slug", 0, slug, LastStatus, "result list → " + slug);
    }

    /// <summary>
    /// Reads the season table of one series in one language — ONE request for the whole season.
    /// </summary>
    /// <param name="showId">The series number.</param>
    /// <param name="season">The season.</param>
    /// <param name="languageId">The NUMERIC id of the language.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The rows of the season, unfiltered by episode.</returns>
    public async Task<Addic7edAnswer> SeasonAsync(int showId, int season, string languageId, CancellationToken ct)
    {
        ResetStatus();
        string langs = "|" + languageId + "|";
        string adresse = BaseUrl + "/ajax_loadShow.php?show=" + showId.ToString(CultureInfo.InvariantCulture)
            + "&season=" + season.ToString(CultureInfo.InvariantCulture)
            + "&langs=" + Uri.EscapeDataString(langs)
            + "&hd=-1&hi=-1";

        // F-M1145 (Betreiber 23.12.2026: "Dann addicted verbessern"): the season table is a page about
        // the SERIES and the season, not about the file — measured the same day: 6,3 s for German and
        // 7,5 s for English, paid again for every single episode of that season. It therefore goes into
        // the answer shelf (one hour, as every other page answer), and an episode of the same season
        // reads it instead of asking again.
        string seitenSchluessel = showId.ToString(CultureInfo.InvariantCulture) + "|"
            + season.ToString(CultureInfo.InvariantCulture) + "|" + languageId;

        // F-M1162: the season page is a page like any other — it goes through the one shelf, so the
        // private season scope of F-M1145 is gone. The key is the URL, not a composed triple.
        string referer = BaseUrl + ShowPfad + showId.ToString(CultureInfo.InvariantCulture);
        HtmlShelf.Fetch geholt = await SeiteMitRegalAsync(adresse, referer, ct).ConfigureAwait(false);
        LastStatus = geholt.Status;

        if (geholt.Status < 200 || geholt.Status > 299 || geholt.Body is null)
        {
            return new Addic7edAnswer(
                Array.Empty<Addic7edRow>(), LastStatus, "addic7ed.com answered HTTP " + LastStatus.ToString(CultureInfo.InvariantCulture));
        }

        _trace?.Invoke($"addic7ed Staffelseite {seitenSchluessel} gelesen (F-M1162)");
        return new Addic7edAnswer(ParseStaffel(geholt.Body), LastStatus, null);
    }

    /// <summary>
    /// Reads a page that carries subtitle blocks — the film page (<c>/movie/&lt;id&gt;</c>) or an episode
    /// page (<c>/serie/&lt;Slug&gt;/&lt;S&gt;/&lt;E&gt;/&lt;lang&gt;</c>).
    /// </summary>
    /// <param name="pagePath">The path on the site, starting with a slash.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The rows of the page.</returns>
    public async Task<Addic7edAnswer> SeiteAsync(string pagePath, CancellationToken ct)
    {
        ResetStatus();
        if (string.IsNullOrWhiteSpace(pagePath) || !pagePath.StartsWith('/'))
        {
            return new Addic7edAnswer(Array.Empty<Addic7edRow>(), 0, "no page");
        }

        string adresse = BaseUrl + pagePath;
        HtmlShelf.Fetch geholt = await SeiteMitRegalAsync(adresse, BaseUrl + "/", ct).ConfigureAwait(false);
        LastStatus = geholt.Status;

        if (geholt.Status == (int)HttpStatusCode.NotFound)
        {
            // "Addic7ed - You shouldn't be here" — a page the site does not know, no network fault.
            return new Addic7edAnswer(Array.Empty<Addic7edRow>(), LastStatus, null);
        }

        if (geholt.Status < 200 || geholt.Status > 299 || geholt.Body is null)
        {
            return new Addic7edAnswer(
                Array.Empty<Addic7edRow>(), LastStatus, "addic7ed.com answered HTTP " + LastStatus.ToString(CultureInfo.InvariantCulture));
        }

        return new Addic7edAnswer(ParseSeite(geholt.Body), LastStatus, null);
    }

    /// <summary>
    /// Fetches one file. Without a <c>Referer</c> the site answers 302 onto the episode page and no file
    /// comes back (measured) — the handle therefore names the page the row came from.
    /// </summary>
    /// <param name="downloadPath">The path of the file (<c>/updated/11/42883/19</c>).</param>
    /// <param name="refererPath">The page the row came from, or empty for the site's root.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Bytes and name.</returns>
    public async Task<Addic7edDownload> LadenAsync(string downloadPath, string refererPath, CancellationToken ct)
    {
        ResetStatus();
        if (string.IsNullOrWhiteSpace(downloadPath) || !downloadPath.StartsWith('/'))
        {
            return new Addic7edDownload(Array.Empty<byte>(), string.Empty, 0, "no download path");
        }

        string referer = refererPath.StartsWith('/') ? BaseUrl + refererPath : BaseUrl + "/";
        string adresse = BaseUrl + downloadPath;
        using HttpResponseMessage antwort = await SendeAsync(
            adresse, referer, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        LastStatus = (int)antwort.StatusCode;

        if (!antwort.IsSuccessStatusCode)
        {
            return new Addic7edDownload(
                Array.Empty<byte>(), string.Empty, LastStatus, "addic7ed.com answered HTTP " + LastStatus.ToString(CultureInfo.InvariantCulture));
        }

        // F-M1126: the site's content-type LIES — it says `text/srt; charset=` (empty) resp.
        // `charset=ASCII` on a file that is UTF-8 without a BOM. The bytes are therefore handed on
        // unchanged; the run's own decoder decides.
        byte[] roh = await antwort.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);

        string name = string.Empty;
        if (antwort.Content.Headers.TryGetValues("Content-Disposition", out IEnumerable<string>? werte))
        {
            Match m = DateiName.Match(string.Join(" ", werte));
            if (m.Success)
            {
                name = m.Groups[1].Value.Trim();
            }
        }

        return new Addic7edDownload(roh, name, LastStatus, roh.Length == 0 ? "the site delivered nothing" : null);
    }

    /// <summary>
    /// Reads the 11-column table of a season
    /// (<c>S | E | Title | Language | Version | Completed | HI | Corr | HD | Download | Checkbox</c>).
    /// </summary>
    /// <param name="html">The answer of <c>ajax_loadShow.php</c>.</param>
    /// <returns>One row per file, in the site's order.</returns>
    public static IReadOnlyList<Addic7edRow> ParseStaffel(string html)
    {
        var zeilen = new List<Addic7edRow>();
        if (string.IsNullOrEmpty(html))
        {
            return zeilen;
        }

        foreach (Match treffer in TabellenZeile.Matches(html))
        {
            var zellen = Zelle.Matches(treffer.Groups[1].Value)
                .Select(m => m.Groups[1].Value)
                .ToList();

            if (zellen.Count < 9)
            {
                continue;
            }

            Match link = DownloadLink.Match(zellen[9]);
            if (!link.Success)
            {
                continue;
            }

            string pfad = "/" + link.Groups[1].Value;
            zeilen.Add(new Addic7edRow(
                Zahl(zellen[0]),
                Zahl(zellen[1]),
                Text(zellen[3]),
                Text(zellen[4]),
                SubIdOf(pfad),
                pfad,
                zellen[5].Contains("Completed", StringComparison.OrdinalIgnoreCase),
                Haken(zellen[7]),
                Haken(zellen[6]),

                // The season table names no fetch counter and no uploader — the page of a single
                // episode does. Nothing is invented here.
                0,
                string.Empty));
        }

        return zeilen;
    }

    /// <summary>
    /// Reads the blocks of a page — a film page or an episode page. One block starts with
    /// <c>Version &lt;NAME&gt;, Duration:</c> and carries language, download link and the marks of THIS
    /// file (HI, Corrected, Completed, fetches, uploader) inside it.
    /// </summary>
    /// <param name="html">The page.</param>
    /// <returns>One row per file, in the site's order.</returns>
    public static IReadOnlyList<Addic7edRow> ParseSeite(string html)
    {
        var zeilen = new List<Addic7edRow>();
        if (string.IsNullOrEmpty(html))
        {
            return zeilen;
        }

        MatchCollection bloecke = Block.Matches(html);
        for (var i = 0; i < bloecke.Count; i++)
        {
            Match kopf = bloecke[i];
            int ende = i + 1 < bloecke.Count ? bloecke[i + 1].Index : html.Length;
            string block = html[kopf.Index..ende];

            Match link = DownloadLink.Match(block);
            if (!link.Success)
            {
                continue;
            }

            string pfad = "/" + link.Groups[1].Value;
            Match sprache = SprachZelle.Match(block);
            Match abrufe = Abrufe.Match(block);
            Match hochlader = Hochlader.Match(block);

            zeilen.Add(new Addic7edRow(
                0,
                0,
                sprache.Success ? WebUtility.HtmlDecode(sprache.Groups[1].Value.Trim()) : string.Empty,
                Text(kopf.Groups[1].Value),
                SubIdOf(pfad),
                pfad,
                block.Contains("<b>Completed", StringComparison.OrdinalIgnoreCase),
                block.Contains("title=\"Corrected\"", StringComparison.OrdinalIgnoreCase),
                block.Contains("title=\"Hearing Impaired\"", StringComparison.OrdinalIgnoreCase),
                abrufe.Success ? Zahl64(abrufe.Groups[1].Value) : 0,
                hochlader.Success ? WebUtility.HtmlDecode(hochlader.Groups[1].Value.Trim()) : string.Empty));
        }

        return zeilen;
    }

    /// <summary>
    /// Reads the flat result list of the name search — one line per EPISODE, capped at 50 rows
    /// (measured: <c>&lt;b&gt;50 results found&lt;/b&gt;</c> for <c>game of</c>).
    /// </summary>
    /// <param name="html">The answer of <c>search.php</c>.</param>
    /// <returns>Slug, season, episode and the printed line.</returns>
    public static IReadOnlyList<(string Slug, int Season, int Episode, string Text)> ParseSuche(string html)
    {
        var zeilen = new List<(string, int, int, string)>();
        var gesehen = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(html))
        {
            return zeilen;
        }

        foreach (Match m in TrefferZeile.Matches(html))
        {
            string slug = m.Groups["slug"].Value;
            int staffel = Zahl(m.Groups["s"].Value);
            int folge = Zahl(m.Groups["e"].Value);
            string text = WebUtility.HtmlDecode(m.Groups["text"].Value.Trim());
            if (slug.Length == 0 || !gesehen.Add(slug + "/" + staffel.ToString(CultureInfo.InvariantCulture) + "/" + folge.ToString(CultureInfo.InvariantCulture)))
            {
                continue;
            }

            zeilen.Add((slug, staffel, folge, text));
        }

        return zeilen;
    }

    /// <summary>
    /// The file number of a download path — <c>/updated/11/42883/19</c> and <c>/original/105322/3</c>
    /// both carry it, only the second number is a FILE index and no language (measured: the same id
    /// delivered English and German under two different second numbers).
    /// </summary>
    /// <param name="downloadPath">The path.</param>
    /// <returns>The file number, or the whole path when it cannot be read.</returns>
    public static string SubIdOf(string downloadPath)
    {
        Match m = Regex.Match(downloadPath ?? string.Empty, "/(?:original|updated)/(?:\\d+/)?(\\d+)/");
        return m.Success ? m.Groups[1].Value : string.Empty;
    }

    /// <summary>Strips the tags of a cell, decodes the entities and collapses the blanks.</summary>
    /// <param name="html">The cell.</param>
    /// <returns>The plain text.</returns>
    public static string Text(string? html)
        => string.Join(
            " ",
            WebUtility.HtmlDecode(Tags.Replace(html ?? string.Empty, " "))
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim();

    /// <summary>Is the check mark of a flag column set? The site writes it as an HTML entity (code 10004).</summary>
    /// <param name="zelle">The cell.</param>
    /// <returns>True when the mark stands there.</returns>
    private static bool Haken(string zelle)
        => zelle.Contains("10004", StringComparison.Ordinal) || zelle.Contains("\u2714", StringComparison.Ordinal);

    /// <summary>Reads a number out of a cell; a thousands separator is dropped (<c>1,234</c>).</summary>
    /// <param name="text">The cell.</param>
    /// <returns>The number, 0 when there is none.</returns>
    private static int Zahl(string? text)
        => int.TryParse(
            new string((text ?? string.Empty).Where(char.IsDigit).ToArray()),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out int n)
            ? n
            : 0;

    /// <summary>Reads a fetch counter out of a block (<c>46723 Downloads</c>).</summary>
    /// <param name="text">The number as printed.</param>
    /// <returns>The number, 0 when there is none.</returns>
    private static long Zahl64(string? text)
        => long.TryParse(
            new string((text ?? string.Empty).Where(char.IsDigit).ToArray()),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out long n)
            ? n
            : 0;

    /// <summary>
    /// F-M1162: every page of this client goes through the one shelf. The season page and the episode
    /// page are the same kind of read — same URL, same lifetime, one row.
    /// </summary>
    /// <param name="adresse">The full address.</param>
    /// <param name="referer">The referer the site expects.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The status and the page text.</returns>
    private async Task<HtmlShelf.Fetch> SeiteMitRegalAsync(string adresse, string referer, CancellationToken ct)
        => await HtmlShelf.GetAsync(
            "addic7ed",
            adresse,
            async token =>
            {
                using HttpResponseMessage antwort = await SendeAsync(
                    adresse, referer, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false);
                int stand = (int)antwort.StatusCode;
                if (!antwort.IsSuccessStatusCode)
                {
                    return new HtmlShelf.Fetch(stand, null);
                }

                return new HtmlShelf.Fetch(stand, await antwort.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            },
            ct,
            _logger).ConfigureAwait(false);

    private async Task<HttpResponseMessage> SendeAsync(
        string adresse, string referer, HttpCompletionOption modus, CancellationToken ct)
    {
        using var anfrage = new HttpRequestMessage(HttpMethod.Get, adresse);

        // The site answers a trimmed page without a browser user agent and needs no login for what this
        // source does; the referer is mandatory for a download (measured) and harmless elsewhere.
        anfrage.Headers.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (X11; Linux aarch64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120 Safari/537.36");
        anfrage.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9,de;q=0.8");
        anfrage.Headers.TryAddWithoutValidation("Referer", referer);
        _trace?.Invoke("addic7ed GET " + adresse);

        return await _http.SendAsync(anfrage, modus, ct).ConfigureAwait(false);
    }
}
