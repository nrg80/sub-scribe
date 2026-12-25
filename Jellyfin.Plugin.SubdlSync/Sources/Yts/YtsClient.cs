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
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;

namespace Jellyfin.Plugin.SubScribe.Sources.Yts;

/// <summary>
/// One row of a film page — one subtitle file the site offers.
/// </summary>
/// <param name="Slug">The site's slug (<c>the-matrix-1999-german-yify-119081</c>).</param>
/// <param name="Language">The house language code, or empty when the row names none this table knows.</param>
/// <param name="Printed">The language as the row prints it (<c>German</c>).</param>
/// <param name="Rating">The site's own rating of the file (0 = none).</param>
/// <param name="Uploader">Who put it there.</param>
public sealed record YtsRow(string Slug, string Language, string Printed, int Rating, string Uploader);

/// <summary>
/// The answer of a film page.
/// </summary>
/// <param name="Rows">The rows in the site's order.</param>
/// <param name="Status">The HTTP status (0 = no request went out).</param>
/// <param name="Found">Did the site know this id at all?</param>
/// <param name="Error">Why it failed, when it did.</param>
public sealed record YtsAnswer(IReadOnlyList<YtsRow> Rows, int Status, bool Found, string? Error);

/// <summary>
/// The answer of a download.
/// </summary>
/// <param name="Bytes">The subtitle file, already unpacked.</param>
/// <param name="FileName">The name inside the ZIP.</param>
/// <param name="Status">The HTTP status (0 = no request went out).</param>
/// <param name="Error">Why it failed, when it did.</param>
public sealed record YtsDownload(byte[] Bytes, string FileName, int Status, string? Error);

/// <summary>
/// The client of yts-subs.com — a subtitle archive for YIFY/YTS releases with NO API. Measured on
/// 20.12.2026, and every one of these four facts shapes the code below:
/// <list type="number">
/// <item><b>It is addressed by IMDb id.</b> <c>/movie-imdb/tt0133093</c> answers a table with one row
/// per file; a series id asks 404 (the site carries films only, measured on tt0944947 and tt0903747).
/// The page carries all languages at once, so one request serves every target language.</item>
/// <item><b>The download is a ZIP whose address is derivable.</b> The detail page hands the same link
/// out base64-encoded, but it is always
/// <c>https://subtitles.yts-subs.com/subtitles/&lt;slug&gt;.zip</c> — measured for two films, the
/// encoded and the derived address were identical. That saves the extra page per candidate.</item>
/// <item><b>The ZIP holds exactly one subtitle file</b> (measured: <c>Inception-German.srt</c>, 139.956 B).
/// There is no season pack here, so nothing is treated as a container.</item>
/// <item><b>The rows print no hearing-impaired mark.</b> The columns are rating, language, release,
/// uploader, download — a row that claims a variant would be an invention.</item>
/// </list>
/// </summary>
public sealed class YtsClient
{
    /// <summary>The site's address.</summary>
    public const string BaseUrl = "https://yts-subs.com";

    /// <summary>Where the archives come from.</summary>
    public const string FileBase = "https://subtitles.yts-subs.com";

    /// <summary>One table row, from <c>data-id</c> to the closing tag.</summary>
    private static readonly Regex Zeile = new(
        "<tr\\s+data-id=\"(\\d+)\".*?</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase);

    /// <summary>The language the row prints.</summary>
    private static readonly Regex SprachName = new(
        "<span class=\"sub-lang\">([^<]+)</span>", RegexOptions.IgnoreCase);

    /// <summary>The slug of the file.</summary>
    private static readonly Regex Slug = new(
        "href=\"(/subtitles/[^\"]+)\"", RegexOptions.IgnoreCase);

    /// <summary>The site's own rating of the file.</summary>
    private static readonly Regex Bewertung = new(
        "<span class=\"label[^\"]*\">(\\d+)</span>", RegexOptions.IgnoreCase);

    /// <summary>Who uploaded the file.</summary>
    private static readonly Regex Hochlader = new(
        "<td class=\"uploader-cell\">([^<]*)</td>", RegexOptions.IgnoreCase);

    private readonly HttpClient _http;
    private readonly Action<string>? _trace;
    private readonly Microsoft.Extensions.Logging.ILogger? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="YtsClient"/> class.
    /// </summary>
    /// <param name="http">The run's HttpClient — passed in, never built here (F-M547).</param>
    /// <param name="trace">Optional recorder (diagnostics only).</param>
    /// <param name="logger">For the page shelf's read and write lines (F-M1162).</param>
    public YtsClient(HttpClient http, Action<string>? trace = null,
        Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _trace = trace;
        _logger = logger;
    }

    /// <summary>Gets the status of the last response (0 = no fetch).</summary>
    public int LastStatus { get; private set; }

    /// <summary>
    /// F-M769: sets the status back to null — a search that sends no request must not inherit the
    /// status of the previous one.
    /// </summary>
    public void ResetStatus() => LastStatus = 0;

    /// <summary>
    /// Reads the film page of one id. One request carries every language the site offers for it.
    /// </summary>
    /// <param name="imdbId">The IMDb id (<c>tt…</c>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The rows and the status.</returns>
    public async Task<YtsAnswer> SearchAsync(string imdbId, CancellationToken ct)
    {
        ResetStatus();
        string adresse = BaseUrl + "/movie-imdb/" + Uri.EscapeDataString(imdbId.Trim());

        // F-M1162: the film page goes through the one shelf — the same page is otherwise read again
        // on every run, although nothing about it changed within the hour.
        HtmlShelf.Fetch geholt = await HtmlShelf.GetAsync(
            "yts",
            adresse,
            async token =>
            {
                using HttpResponseMessage a = await SendeAsync(adresse, token).ConfigureAwait(false);
                int stand = (int)a.StatusCode;
                if (!a.IsSuccessStatusCode)
                {
                    return new HtmlShelf.Fetch(stand, null);
                }

                return new HtmlShelf.Fetch(stand, await a.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            },
            ct,
            _logger).ConfigureAwait(false);

        LastStatus = geholt.Status;

        if (geholt.Status == (int)System.Net.HttpStatusCode.NotFound)
        {
            // Not an error: the site simply carries no film under this id. A series id lands here
            // too — that is the measured behaviour and the engine reports it as such.
            return new YtsAnswer(Array.Empty<YtsRow>(), LastStatus, Found: false, Error: null);
        }

        if (geholt.Status != 200 || geholt.Body is null)
        {
            return new YtsAnswer(
                Array.Empty<YtsRow>(), LastStatus, Found: false, Error: "yts-subs.com answered HTTP " + LastStatus);
        }

        IReadOnlyList<YtsRow> zeilen = ParseFilmSeite(geholt.Body);
        return new YtsAnswer(zeilen, LastStatus, Found: true, Error: null);
    }

    /// <summary>
    /// Reads the rows of a film page.
    /// </summary>
    /// <param name="html">The page.</param>
    /// <returns>One row per file, in the site's order.</returns>
    public static IReadOnlyList<YtsRow> ParseFilmSeite(string html)
    {
        var zeilen = new List<YtsRow>();
        var gesehen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match treffer in Zeile.Matches(html))
        {
            string block = treffer.Value;
            Match sprache = SprachName.Match(block);
            Match link = Slug.Match(block);
            if (!link.Success)
            {
                continue;
            }

            string slug = link.Groups[1].Value["/subtitles/".Length..];
            if (!gesehen.Add(slug))
            {
                continue;
            }

            string gedruckt = sprache.Success ? sprache.Groups[1].Value.Trim() : string.Empty;
            string code = YtsLanguages.FromSite(gedruckt) ?? string.Empty;

            // The printed name is the primary evidence; when it is missing or unknown the slug
            // carries the same word (<c>…-german-yify-119081</c>).
            if (code.Length == 0)
            {
                code = YtsLanguages.FromSite(Sprachteil(slug)) ?? string.Empty;
            }

            Match note = Bewertung.Match(block);
            Match hochlader = Hochlader.Match(block);

            zeilen.Add(new YtsRow(
                slug,
                code,
                gedruckt,
                note.Success && int.TryParse(note.Groups[1].Value, out int n) ? n : 0,
                hochlader.Success ? hochlader.Groups[1].Value.Trim() : string.Empty));
        }

        return zeilen;
    }

    /// <summary>
    /// The language word inside a slug: the part that stands directly before <c>-yify-</c>.
    /// </summary>
    /// <param name="slug">The slug.</param>
    /// <returns>The site's spelling, or empty when the slug has none.</returns>
    public static string Sprachteil(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return string.Empty;
        }

        // The longest known spelling wins: "chinese-simplified" must not be read as "chinese".
        foreach (string bekannt in YtsLanguages.Supported.OrderByDescending(k => k.Length))
        {
            if (slug.EndsWith("-" + bekannt + "-yify-" + Ziffern(slug), StringComparison.OrdinalIgnoreCase))
            {
                return bekannt;
            }
        }

        Match m = Regex.Match(slug, "-(?<wort>[a-z0-9\\-]+)-yify-\\d+$", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups["wort"].Value : string.Empty;
    }

    /// <summary>
    /// Fetches one file. The address follows from the slug, so no page has to be read first.
    /// </summary>
    /// <param name="slug">The slug of the file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The unpacked subtitle and the status.</returns>
    public async Task<YtsDownload> DownloadAsync(string slug, CancellationToken ct)
    {
        ResetStatus();
        if (string.IsNullOrWhiteSpace(slug))
        {
            return new YtsDownload(Array.Empty<byte>(), string.Empty, 0, "no slug");
        }

        string adresse = FileBase + "/subtitles/" + Uri.EscapeDataString(slug.Trim()) + ".zip";
        using HttpResponseMessage antwort = await SendeAsync(adresse, ct).ConfigureAwait(false);
        LastStatus = (int)antwort.StatusCode;
        if (!antwort.IsSuccessStatusCode)
        {
            return new YtsDownload(
                Array.Empty<byte>(), string.Empty, LastStatus, "yts-subs.com answered HTTP " + LastStatus);
        }

        byte[] roh = await antwort.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        (byte[] datei, string name) = Entpacke(roh);
        return new YtsDownload(datei, name, LastStatus, datei.Length == 0 ? "no subtitle in the archive" : null);
    }

    /// <summary>
    /// Unpacks the archive and returns the subtitle file it carries. A body that is not a ZIP is
    /// passed through — the site has answered a plain file before on other paths, and a downloaded
    /// body is only discarded when it carries no subtitle at all.
    /// </summary>
    /// <param name="roh">The body.</param>
    /// <returns>The file and its name.</returns>
    public static (byte[] Bytes, string Name) Entpacke(byte[] roh)
    {
        if (roh.Length < 4 || roh[0] != (byte)'P' || roh[1] != (byte)'K')
        {
            // No ZIP. A body is only taken when it really IS a subtitle — the cue arrow or the
            // ASS header — so an error page or an empty answer never lands on disk as a file.
            string anfang = System.Text.Encoding.UTF8.GetString(roh, 0, Math.Min(roh.Length, 4000));
            bool untertitel = anfang.Contains("-->", StringComparison.Ordinal)
                || anfang.Contains("[Script Info]", StringComparison.Ordinal);
            return (untertitel ? roh : Array.Empty<byte>(), untertitel ? "download.srt" : string.Empty);
        }

        try
        {
            using var archiv = new ZipArchive(new MemoryStream(roh), ZipArchiveMode.Read);
            foreach (ZipArchiveEntry eintrag in archiv.Entries)
            {
                if (eintrag.FullName.EndsWith('/') || !IstUntertitel(eintrag.Name))
                {
                    continue;
                }

                using Stream strom = eintrag.Open();
                using var puffer = new MemoryStream();
                strom.CopyTo(puffer);
                return (puffer.ToArray(), eintrag.Name);
            }

            return (Array.Empty<byte>(), string.Empty);
        }
        catch (InvalidDataException)
        {
            return (Array.Empty<byte>(), string.Empty);
        }
    }

    /// <summary>Is this a subtitle file by its name?</summary>
    /// <param name="name">The name.</param>
    /// <returns>True for .srt, .ass, .ssa, .sub and .vtt.</returns>
    public static bool IstUntertitel(string name)
    {
        string n = name.Trim().ToLowerInvariant();
        return n.EndsWith(".srt", StringComparison.Ordinal)
            || n.EndsWith(".ass", StringComparison.Ordinal)
            || n.EndsWith(".ssa", StringComparison.Ordinal)
            || n.EndsWith(".sub", StringComparison.Ordinal)
            || n.EndsWith(".vtt", StringComparison.Ordinal);
    }

    private static string Ziffern(string slug)
    {
        Match m = Regex.Match(slug, "-(\\d+)$");
        return m.Success ? m.Groups[1].Value : "\u0000";
    }

    private async Task<HttpResponseMessage> SendeAsync(string adresse, CancellationToken ct)
    {
        using var anfrage = new HttpRequestMessage(HttpMethod.Get, adresse);

        // Without a browser user agent the site answers with a trimmed page; measured, this one is
        // workable and the site carries no login that could be forgotten.
        anfrage.Headers.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (X11; Linux aarch64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120 Safari/537.36");
        anfrage.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9,de;q=0.8");
        _trace?.Invoke("yts GET " + adresse);

        return await _http.SendAsync(anfrage, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
    }
}
