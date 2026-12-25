// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the Free
// Software Foundation, either version 3 of the License, or (at your option)
// any later version.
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
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;

namespace Jellyfin.Plugin.SubScribe.Sources.Subf2m;

/// <summary>
/// This site's client. It has NO API — everything is HTML, and three things about that are
/// measured and important for the rework:
/// <list type="number">
/// <item>The search is a free-text field (<c>/subtitles/searchbytitle?query=…</c>) and resolves an
/// <b>IMDb id</b> (<c>tt…</c>) exactly; a bare number returns foreign titles.</item>
/// <item>A series carries its seasons as pages of their own. The site names them
/// (<c>-seventh-season</c>) and returns them in arbitrary order — the season is therefore
/// searched via the digit and, when that is missing, via the ordinal word.</item>
/// <item>An unknown language code does <b>not</b> answer 404 but returns the whole
/// movie list under foreign language paths. The reader finds nothing there (it checks the path), and the
/// client additionally checks the spelled-out language name.</item>
/// </list>
/// </summary>
public sealed class Subf2mClient
{
    /// <summary>The site's address.</summary>
    public const string BaseUrl = "https://subf2m.co";



    /// <summary>Ordinal words of the season pages, as the site writes them.</summary>
    private static readonly string[] Ordinal =
    {
        "first", "second", "third", "fourth", "fifth", "sixth", "seventh", "eighth", "ninth", "tenth"
    };

    private static readonly Regex TrefferLink = new(
        "href=[\"'](/subtitles/[a-z0-9_\\-]+)[\"'][^>]*>(.*?)</a>", RegexOptions.Singleline);

    private static readonly Regex TrefferLinkNur = new("href=[\"'](/subtitles/[a-z0-9_\\-]+)[\"']");

    private static readonly Regex FolgeMuster = new(@"[Ss](\d{1,2})[\s._-]?[Ee](\d{1,3})|(\d{1,2})x(\d{2})");

    private static readonly Regex PackMuster = new(
        @"S\d{1,2}\s*COMPLETE|COMPLETE\s*SEASON|SEASON\s*\d|COMPLETE\.|\bS\d{1,2}\b(?!E)",
        RegexOptions.IgnoreCase);

    private readonly HttpClient _http;
    private readonly Action<string>? _trace;
    private readonly Microsoft.Extensions.Logging.ILogger? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="Subf2mClient"/> class.
    /// </summary>
    /// <param name="http">The run's HttpClient — passed in, never built here.</param>
    /// <param name="trace">Optional recorder (diagnostics only).</param>
    /// <param name="logger">The logger — F-M1162 needs it for the shelf's read/write lines.</param>
    public Subf2mClient(HttpClient http, Action<string>? trace = null, Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _trace = trace;
        _logger = logger;
    }

    /// <summary>Gets the status of the last response (0 = no fetch).</summary>
    public int LastStatus { get; private set; }

    /// <summary>
    /// Sets the status to null. F-M769: without this null point, a search that sends no request at all
    /// inherits the status of the previous one and claims an answer it never received.
    /// </summary>
    public void ResetStatus() => LastStatus = 0;

    /// <summary>
    /// Searches target pages for a search term — free text or IMDb id. The order is the
    /// site's order.
    /// </summary>
    /// <param name="begriff">Search term (prefers <c>tt…</c>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The target pages; empty when the search finds nothing.</returns>
    public async Task<IReadOnlyList<Subf2mTreffer>> SearchAsync(string begriff, CancellationToken ct)
    {
        string adresse = BaseUrl + "/subtitles/searchbytitle?query="
            + Uri.EscapeDataString(begriff.Trim());
        string? html = await GetStringAsync(adresse, ct).ConfigureAwait(false);
        return html is null ? Array.Empty<Subf2mTreffer>() : ParseTreffer(html);
    }

    /// <summary>
    /// Reads the hits from the search page. Every block begins with a heading
    /// (<c>Exact</c>/<c>Popular</c>) and carries the links below it.
    /// </summary>
    /// <param name="html">The page.</param>
    /// <returns>The hits in the site's order.</returns>
    public static IReadOnlyList<Subf2mTreffer> ParseTreffer(string html)
    {
        var treffer = new List<Subf2mTreffer>();
        var gesehen = new HashSet<string>(StringComparer.Ordinal);
        string[] bloecke = Regex.Split(html, "<h2[^>]*>");
        foreach (string block in bloecke.Skip(1))
        {
            int ende = block.IndexOf("</h2>", StringComparison.Ordinal);
            string art = ende > 0 ? OhneMarkup(block[..ende]) : string.Empty;
            foreach (Match m in TrefferLink.Matches(block))
            {
                string slug = m.Groups[1].Value[(m.Groups[1].Value.LastIndexOf('/') + 1)..];
                if (!gesehen.Add(slug))
                {
                    continue;
                }

                string name = OhneMarkup(m.Groups[2].Value);
                treffer.Add(new Subf2mTreffer(slug, name.Length > 0 ? name : slug, art));
            }
        }

        if (treffer.Count == 0)
        {
            // Fallback: all links of the page, without structure.
            foreach (Match m in TrefferLinkNur.Matches(html))
            {
                string slug = m.Groups[1].Value[(m.Groups[1].Value.LastIndexOf('/') + 1)..];
                if (slug != "search" && gesehen.Add(slug))
                {
                    treffer.Add(new Subf2mTreffer(slug, slug, string.Empty));
                }
            }
        }

        return treffer;
    }

    /// <summary>
    /// Picks the page for the wanted season from the hits. The site names seasons and
    /// returns them in arbitrary order — first the digit counts, then the ordinal word.
    /// </summary>
    /// <param name="treffer">The hits of the search.</param>
    /// <param name="staffel">The season, or null for a movie.</param>
    /// <param name="name">The title name — for the fallback when no season page fits.</param>
    /// <returns>The slug of the target page, or null.</returns>
    public static string? SeiteWaehlen(IReadOnlyList<Subf2mTreffer> treffer, int? staffel, string name)
        => SeitenKandidaten(treffer, staffel, name).FirstOrDefault();

    /// <summary>
    /// All pages that can carry the wanted movie, in the order in which they are to be
    /// asked. The site carries the same movie twice: once as <c>the-matrix</c> and once as
    /// <c>the-matrix-1999</c>, where one of the two is an empty shell without entries. Measured on
    /// 09.12.2026: <c>the-matrix-1999</c> had 0 entries in every language, <c>the-matrix</c> 47
    /// Arabic, 4 Russian, 100 English and 4 German. The search lists the empty shell first,
    /// which is why a single slug is not enough (F-M937).
    /// </summary>
    /// <param name="treffer">The hits of the search.</param>
    /// <param name="staffel">The season, or null for a movie.</param>
    /// <param name="name">The title name.</param>
    /// <returns>The slugs in question order; empty when none fits.</returns>
    public static IReadOnlyList<string> SeitenKandidaten(IReadOnlyList<Subf2mTreffer> treffer, int? staffel, string name)
    {
        if (treffer.Count == 0)
        {
            return Array.Empty<string>();
        }

        if (staffel is not { } nummer || nummer < 1)
        {
            var liste = new List<string>();
            string genau = Normalisiert(name);

            // 1. The slug that is the title without a year: the full page, not the shell.
            foreach (Subf2mTreffer t in treffer)
            {
                if (genau.Length > 0 && t.Slug.Equals(genau, StringComparison.OrdinalIgnoreCase) && !liste.Contains(t.Slug))
                {
                    liste.Add(t.Slug);
                }
            }

            // 2. Every further slug that fits the name — the SHORTEST first. Measured on
            // 09.12.2026: for "Matrix" the site names "matrix-runs-on-windows-xp", "matrix-dezionized"
            // and "the-matrix-1999"; the full page is called "the-matrix" and is the shortest slug with
            // the word in the name. The page order misleads here, the length does not.
            foreach (Subf2mTreffer t in treffer
                .Where(t => Aehnlich(t.Slug, name) && !liste.Contains(t.Slug))
                .OrderBy(t => t.Slug.Length)
                .ThenBy(t => treffer.ToList().IndexOf(t)))
            {
                liste.Add(t.Slug);
            }

            // 3. Last the rest in page order (F-M938): the query used the IMDb id,
            // so the site has already answered. The name only orders now, it discards nothing —
            // otherwise a correct page would drop out merely because its slug is spelled differently from the title.
            foreach (Subf2mTreffer t in treffer.Where(t => !liste.Contains(t.Slug)))
            {
                liste.Add(t.Slug);
            }

            return liste.Take(4).ToList();
        }

        foreach (Subf2mTreffer t in treffer)
        {
            if (t.Slug.Contains("-season-" + nummer.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                return new[] { t.Slug };
            }
        }

        if (nummer <= Ordinal.Length)
        {
            string wort = "-" + Ordinal[nummer - 1] + "-season";
            foreach (Subf2mTreffer t in treffer)
            {
                if (t.Slug.Contains(wort, StringComparison.Ordinal))
                {
                    return new[] { t.Slug };
                }
            }
        }

        return Array.Empty<string>();
    }

    /// <summary>The slug the title yields without year and without punctuation.</summary>
    /// <param name="name">The title name.</param>
    /// <returns>The slug, or an empty string.</returns>
    private static string Normalisiert(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder();
        foreach (char c in name.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
            }
            else if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }
        }

        return sb.ToString().Trim('-');
    }

    /// <summary>
    /// Reads the entries of a language page. The site does not paginate — everything is on one page.
    /// <para>
    /// An unknown slug returns the whole movie list: the reader checks the path
    /// (<c>&lt;slug&gt;/&lt;language&gt;/&lt;id&gt;</c>) and finds no entry there, and the
    /// spelled-out language name must match the wanted language (<see cref="SprachePasst"/>).
    /// </para>
    /// </summary>
    /// <param name="slug">The slug of the movie or season page.</param>
    /// <param name="siteCode">The language code in the path.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The entries; empty when the page carries nothing for this language.</returns>
    public async Task<IReadOnlyList<Subf2mEintrag>> EntriesAsync(
        string slug, string siteCode, CancellationToken ct)
    {
        // F-M1162: the language page is served by the one shelf inside GetStringAsync — the private
        // page scope of F-M1157 is gone with it, so there is exactly ONE place that can ask the site.
        string html = await GetStringAsync(
            BaseUrl + "/subtitles/" + slug + "/" + siteCode, ct).ConfigureAwait(false) ?? string.Empty;

        return ParseEintraege(html, slug, siteCode);
    }

    /// <summary>
    /// Reads the entries from the HTML of a language page.
    /// </summary>
    /// <param name="html">The page.</param>
    /// <param name="slug">The slug of the movie or season page.</param>
    /// <param name="siteCode">The language code in the path.</param>
    /// <returns>The entries in the site's order.</returns>
    /// <summary>F-M1087: the site's three fixed patterns — built once.</summary>
    private static readonly Regex NamenMuster = new("<li>([^<]{3,200})</li>", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BewertungMuster = new("class='rate ([a-z ]+)'", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex SpracheMuster = new("class='language[^']*'>([^<]+)<", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static IReadOnlyList<Subf2mEintrag> ParseEintraege(string html, string slug, string siteCode)
    {
        var liste = new List<Subf2mEintrag>();
        string kennungsMuster = "/subtitles/" + Regex.Escape(slug) + "/" + Regex.Escape(siteCode) + "/(\\d+)";
        var kennung = new Regex(kennungsMuster, RegexOptions.None, TimeSpan.FromSeconds(1));
        var namen = NamenMuster; // F-M1087
        var bewertung = BewertungMuster;
        var sprache = SpracheMuster;

        string[] bloecke = Regex.Split(html, "<li class='item");
        foreach (string block in bloecke.Skip(1))
        {
            Match id = kennung.Match(block);
            if (!id.Success)
            {
                continue;
            }

            var releases = namen.Matches(block)
                .Select(m => Regex.Replace(m.Groups[1].Value, "\\s+", " ").Trim())
                .Where(n => n.Length > 0)
                .ToList();
            Match note = bewertung.Match(block);
            Match sprachName = sprache.Match(block);
            var folgen = releases.SelectMany(FolgenAus).Distinct(StringComparer.Ordinal)
                .OrderBy(f => f, StringComparer.Ordinal).ToList();

            liste.Add(new Subf2mEintrag(
                id.Groups[1].Value,
                slug,
                siteCode,
                releases,
                note.Success ? note.Groups[1].Value.Trim() : string.Empty,
                sprachName.Success ? sprachName.Groups[1].Value.Trim() : string.Empty)
            {
                Folgen = folgen,
                PackHinweis = PackMuster.IsMatch(string.Join(' ', releases)),
            });
        }

        return liste;
    }

    /// <summary>
    /// Does the entries' spelled-out language name match the wanted language?
    /// </summary>
    /// <param name="eintraege">The entries read.</param>
    /// <param name="siteCode">The wanted code in the path.</param>
    /// <returns>True when the page carries this language (also for an empty list).</returns>
    public static bool SprachePasst(IReadOnlyList<Subf2mEintrag> eintraege, string siteCode)
    {
        if (eintraege.Count == 0)
        {
            return true;
        }

        string? gewuenscht = Subf2mLanguages.FromSite(siteCode);
        var angezeigt = eintraege
            .Where(e => e.SpracheText.Length > 0)
            .Select(e => e.LanguageOf())
            .Where(iso => iso is not null)
            .ToHashSet(StringComparer.Ordinal);

        return angezeigt.Count == 0 || (gewuenscht is not null && angezeigt.Contains(gewuenscht));
    }

    /// <summary>
    /// Fetches the download of an entry. It is a ZIP (one or more subtitles) or — rarely —
    /// a loose file; the content decides, not the extension.
    /// </summary>
    /// <param name="eintrag">The entry.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// The subtitle files (name, bytes), the number of ZIP entries, the status — and the RAW
    /// container bytes as soon as it was a real ZIP with more than one file (F-M933 l: only then can the
    /// engine place it in the shared store; a single fetch gets <c>null</c> here).
    /// </returns>
    public async Task<(IReadOnlyList<Subf2mDatei> Dateien, int ImZip, int Status, byte[]? Archiv)> DownloadAsync(
        Subf2mEintrag eintrag, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(eintrag);
        string adresse = BaseUrl + "/subtitles/" + eintrag.Slug + "/" + eintrag.SiteCode + "/"
            + eintrag.Id + "/download";
        using var antwort = await SendeAsync(adresse, ct).ConfigureAwait(false);
        LastStatus = (int)antwort.StatusCode;
        if (!antwort.IsSuccessStatusCode)
        {
            return (Array.Empty<Subf2mDatei>(), 0, LastStatus, null);
        }

        // F-M968: a limit instead of unthrottled reading — a 2 GB body kills the process.
        byte[]? roh = await Jellyfin.Plugin.SubScribe.Api.BodyLimit.ReadAsync(
            antwort, Jellyfin.Plugin.SubScribe.Api.BodyLimit.SingleSubtitle, ct).ConfigureAwait(false);
        if (roh is null)
        {
            return (Array.Empty<Subf2mDatei>(), 0, LastStatus, null);
        }

        if (roh.Length == 0)
        {
            return (Array.Empty<Subf2mDatei>(), 0, LastStatus, null);
        }

        if (roh.Length > 1 && roh[0] == (byte)'P' && roh[1] == (byte)'K')
        {
            try
            {
                using var archiv = new ZipArchive(new MemoryStream(roh), ZipArchiveMode.Read);
                var dateien = new List<Subf2mDatei>();
                int imZip = 0;
                foreach (ZipArchiveEntry eintragImZip in archiv.Entries)
                {
                    imZip++;
                    if (eintragImZip.FullName.EndsWith('/'))
                    {
                        continue;
                    }

                    if (!IstUntertitel(eintragImZip.Name))
                    {
                        continue;
                    }

                    using Stream strom = await eintragImZip.OpenAsync(ct).ConfigureAwait(false);
                    using var puffer = new MemoryStream();
                    await strom.CopyToAsync(puffer, ct).ConfigureAwait(false);
                    dateien.Add(new Subf2mDatei(eintragImZip.Name, puffer.ToArray()));
                }

                return (dateien, imZip, LastStatus, imZip > 1 ? roh : null);
            }
            catch (InvalidDataException)
            {
                // Not a readable ZIP: treat as a loose file, the content decides.
                return (new[] { new Subf2mDatei(eintrag.Labelfrei(), roh) }, 1, LastStatus, null);
            }
        }

        return (new[] { new Subf2mDatei(eintrag.Labelfrei(), roh) }, 1, LastStatus, null);
    }

    /// <summary>Is the extension a subtitle file?</summary>
    /// <param name="name">The file name.</param>
    /// <returns>True for srt, ass, ssa, sub, vtt, smi, txt.</returns>
    public static bool IstUntertitel(string name)
    {
        string endung = Path.GetExtension(name ?? string.Empty).ToLowerInvariant();
        return endung is ".srt" or ".ass" or ".ssa" or ".sub" or ".vtt" or ".smi" or ".idx" or ".txt";
    }

    /// <summary>All episode codes of a release name as <c>S01E03</c>.</summary>
    /// <param name="text">The release name.</param>
    /// <returns>The codes in the order of the text.</returns>
    public static IEnumerable<string> FolgenAus(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            yield break;
        }

        foreach (Match m in FolgeMuster.Matches(text).ToList())
        {
            if (m.Groups[1].Success)
            {
                yield return "S" + Zahl(m.Groups[1].Value) + "E" + Zahl(m.Groups[2].Value);
            }
            else
            {
                yield return "S" + Zahl(m.Groups[3].Value) + "E" + Zahl(m.Groups[4].Value);
            }
        }
    }

    /// <summary>Checks the site's reachability (a search page, no credentials).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The status, or 0 without a response.</returns>
    public async Task<int> ProbeAsync(CancellationToken ct)
    {
        try
        {
            using var antwort = await SendeAsync(BaseUrl + "/", ct).ConfigureAwait(false);
            LastStatus = (int)antwort.StatusCode;
            return LastStatus;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            LastStatus = 0;
            return 0;
        }
    }

    private static string Zahl(string text)
        => int.Parse(text, CultureInfo.InvariantCulture).ToString("00", CultureInfo.InvariantCulture);

    private static string OhneMarkup(string html)
        => Regex.Replace(Regex.Replace(html ?? string.Empty, "<[^>]+>", " "), "\\s+", " ").Trim();

    private static bool Aehnlich(string slug, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        string[] worte = name.ToLowerInvariant()
            .Split(new[] { ' ', '-', ':', '.', ',', '\'' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length > 2)
            .Take(2)
            .ToArray();
        return worte.Length > 0 && worte.All(w => slug.Contains(w, StringComparison.Ordinal));
    }

    private async Task<string?> GetStringAsync(string adresse, CancellationToken ct)
    {
        // F-M1162: every HTML read of this client goes through the one shelf — the search page was
        // the last one that asked the site on every call.
        HtmlShelf.Fetch geholt = await HtmlShelf.GetAsync(
            "subf2m",
            adresse,
            async token =>
            {
                using var antwort = await SendeAsync(adresse, token).ConfigureAwait(false);
                int stand = (int)antwort.StatusCode;
                if (!antwort.IsSuccessStatusCode)
                {
                    return new HtmlShelf.Fetch(stand, null);
                }

                return new HtmlShelf.Fetch(stand, await antwort.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            },
            ct,
            _logger).ConfigureAwait(false);

        LastStatus = geholt.Status;
        return geholt.Body;
    }

    private async Task<HttpResponseMessage> SendeAsync(string adresse, CancellationToken ct)
    {
        // F-M967 (CodeQL cs/local-not-disposed): the request was never released. After
        // SendAsync completes it holds only headers and address — exactly then it is
        // dispensable, and `using` releases it.
        using var anfrage = new HttpRequestMessage(HttpMethod.Get, adresse);
        // Without a browser user agent the site serves a different version; measured, this one is workable.
        anfrage.Headers.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (X11; Linux aarch64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120 Safari/537.36");
        anfrage.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        _trace?.Invoke("subf2m GET " + adresse);
        return await _http.SendAsync(anfrage, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
    }
}

/// <summary>A target page of the search.</summary>
    /// <param name="Slug">The slug of the movie or season page.</param>
    /// <param name="Name">The name as the site writes it.</param>
    /// <param name="Art">The heading of the block (<c>Exact</c>, <c>Popular</c>).</param>
public sealed record Subf2mTreffer(string Slug, string Name, string Art);

/// <summary>An entry of a language page.</summary>
public sealed class Subf2mEintrag
{
    /// <summary>Initializes a new instance of the <see cref="Subf2mEintrag"/> class.</summary>
    /// <param name="id">The code in the download's path.</param>
    /// <param name="slug">The slug of the movie or season page.</param>
    /// <param name="siteCode">The language code in the path.</param>
    /// <param name="releases">The names the entry lists.</param>
    /// <param name="bewertung">The site's rating (<c>good</c>, <c>bad</c>, empty).</param>
    /// <param name="spracheText">The language spelled out as the site names it.</param>
    public Subf2mEintrag(
        string id,
        string slug,
        string siteCode,
        IReadOnlyList<string> releases,
        string bewertung,
        string spracheText)
    {
        Id = id;
        Slug = slug;
        SiteCode = siteCode;
        Releases = releases;
        Bewertung = bewertung;
        SpracheText = spracheText;
    }

    /// <summary>Gets the code in the download's path.</summary>
    public string Id { get; }

    /// <summary>Gets the slug of the movie or season page.</summary>
    public string Slug { get; }

    /// <summary>Gets the language code in the path.</summary>
    public string SiteCode { get; }

    /// <summary>Gets the names the entry lists.</summary>
    public IReadOnlyList<string> Releases { get; }

    /// <summary>Gets the site's rating (<c>good</c>, <c>bad</c> or empty).</summary>
    public string Bewertung { get; }

    /// <summary>Gets the language spelled out as the site names it.</summary>
    public string SpracheText { get; }

    /// <summary>Gets or sets the episode codes of the names (<c>S01E03</c>).</summary>
    public IReadOnlyList<string> Folgen { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Gets or sets a hint at a container — MORE THAN ONE NAME or a season word. The
    /// proof is only the ZIP (more than one subtitle file); the hint decides nothing.
    /// </summary>
    public bool PackHinweis { get; init; }

    /// <summary>Gets the entry's language as the store's ISO code.</summary>
    /// <returns>The code, or null.</returns>
    public string? LanguageOf()
        => Subf2mLanguages.FromSite(SpracheText.Length > 0 ? SpracheText : SiteCode);

    /// <summary>A name for log lines when the site carries no release name.</summary>
    /// <returns>The first release name or the code.</returns>
    public string Labelfrei()
        => Releases.Count > 0 ? Releases[0] : Slug + " " + Id;
}

    /// <summary>A subtitle file from a download.</summary>
    /// <param name="Name">The name inside the archive.</param>
    /// <param name="Bytes">The content, unchanged.</param>
public sealed record Subf2mDatei(string Name, byte[] Bytes);
