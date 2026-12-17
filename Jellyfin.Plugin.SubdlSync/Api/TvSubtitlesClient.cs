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
/// "kein Anbieter verbaut" (F-M478) until a caller exists. Keeping the client separate from the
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

    /// <summary>F-M995: Ablage-Bereich der Staffelseite — eine Zeile je Serie und Staffel.</summary>
    public const string SeasonScope = "page:tvst:season:1";

    /// <summary>F-M995: die Staffelseite haelt zwei Stunden; neue Folgen erscheinen langsam.</summary>
    private static readonly TimeSpan SeasonPageLifetime = TimeSpan.FromMinutes(120);

    /// <summary>
    /// F-M678: die Browser-Kennung, die dieses Modul auch in einer eigenen Sitzung mitschickt. Die
    /// Seite liefert ohne sie keine Formularseiten aus.
    /// </summary>
    private const string UserAgentString =
        "Mozilla/5.0 (X11; Linux aarch64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120 Safari/537.36";

    /// <summary>
    /// F-M516: das Formular, mit dem eine Serie angelegt wird. Am 16.11.2026 wörtlich abgelesen:
    /// <c>&lt;form action="/add-tvshow1.php" method="post" enctype="multipart/form-data"&gt;</c> mit
    /// <c>name</c>, <c>year_s</c> (maxlength 4), <c>seasons</c> (maxlength 2), einem namenlosen
    /// Absende-Knopf und dem versteckten <c>go=1</c>. Es ist dieselbe kaputte Verschachtelung wie auf
    /// <c>/add.html</c> (<c>&lt;table&gt;&lt;form …&gt;</c>) — die Feldnamen gelten trotzdem.
    /// </summary>
    public const string AddShowFormUrl = BaseUrl + "/add-tvshow.php";

    /// <summary>F-M516: das Ziel des Anlege-Formulars.</summary>
    public const string AddShowPostUrl = BaseUrl + "/add-tvshow1.php";

    /// <summary>
    /// F-M516: der Erfolgsbeleg der Seite, gemessen am 16.11.2026 an einer echten Anlage: die Antwort
    /// ist <c>HTTP 302</c> mit leerem Rumpf und <c>Location: /add-tvshow.php?done=yes</c>; diese Seite
    /// druckt „TV-Show has been added. Thank you.". Mehr sagt die Seite nicht — **keine Id**.
    /// </summary>
    public const string AddShowDoneMarker = "done=yes";

    /// <summary>F-M516: derselbe Beleg als Text, für den Fall, dass der Aufrufer der Weiterleitung folgt.</summary>
    public const string AddShowThanksText = "TV-Show has been added.";

    /// <summary>Maximum season number the upload form accepts (its own select offers 1–22).</summary>
    public const int MaxSeason = 22;

    /// <summary>Maximum episode number the upload form accepts (its own select offers 0–100).</summary>
    public const int MaxEpisode = 100;

    /// <summary>
    /// F-M735: die Sprachtafel der Seite wohnt bei der Quelle (<c>Sources.Tvst.TvstLanguages</c>). Hier
    /// steht nur noch die Brücke für die Aufrufer, die den Abruf ohnehin in der Hand halten; gerechnet
    /// und entschieden wird dort.
    /// </summary>
    public static IReadOnlyDictionary<string, (string Name, string Iso3)> Languages =>
        Sources.Tvst.TvstLanguages.Site;

    /// <summary>
    /// F-M735: die Umrechnung selbst steht bei der Quelle — der Abruf kennt die Kürzel der Seite nicht
    /// mehr, er reicht weiter.
    /// </summary>
    /// <param name="code">Ein Sprachkennzeichen, in beliebiger Schreibweise.</param>
    /// <returns>Ein Kürzel der Seite, oder null.</returns>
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
    // F-M543 (16.11.2026): was in diesem Lauf schon gefragt wurde, wird nicht erneut gefragt.
    //
    // Gemessen am 16.11. im Upload-Zyklus 10:33-12:10: 1.988 Anfragen auf episode-<id>.html und 350 auf
    // tvshow-<show>-<season>.html. Ursache ist die Suche nach der Folgenseite: FindEpisodePageAsync
    // laeuft die Folgenliste der Staffel durch und holt von JEDER Kandidatenseite die Ueberschrift, um
    // (Staffel, Folge) zu lesen — fuer Folge 22 also 22 Anfragen, fuer eine Staffel quadratisch. Die
    // Ueberschrift einer Seite aendert sich nie, die Folgenliste nur, wenn WIR etwas anlegen; deshalb
    // werden beide gemerkt, und die Folgenliste hat dafuer einen eigenen Verwerfer.
    // ============================================================
    private readonly System.Collections.Generic.Dictionary<int, (int Season, int Episode)> _episodeLabels = new();
    private readonly System.Collections.Generic.Dictionary<(int ShowId, int Season), System.Collections.Generic.IReadOnlyList<int>> _seasonPages = new();
    private readonly System.Collections.Generic.Dictionary<(int ShowId, int Season, int Episode), int> _pageByEpisode = new();

    /// <summary>Obergrenze, damit ein langer Prozess nicht unbegrenzt sammelt.</summary>
    private const int MemoLimit = 20000;

    private static readonly Regex Flag = new(
        "images/flags/([a-z]{1,6})\\.gif", RegexOptions.CultureInvariant);

    /// <summary>
    /// F-M516: ein Treffer der Seitensuche (`/search2.php?qs=…`) — ein Link auf `tvshow-4240.html` mit
    /// dem Namen daneben. Die Suche ist der kürzeste Weg von einem Namen zu einer Id, und sie ist der
    /// einzige Weg, den die Seite nach einer Anlage anbietet (die Antwort auf den POST trägt keine Id).
    /// </summary>
    private static readonly Regex SearchHit = new(
        "<a href=\"/?(?:[a-z]{2}\\.)?tvshow-(\\d+)\\.html\">([^<]*)</a>",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    /// <summary>
    /// F-M516: die Seitensuche hängt an jeden Treffer den Ausstrahlungszeitraum
    /// (`Weissensee (2010-2026)`). Der Name für den engen Vergleich ist der Teil davor.
    /// </summary>
    private static readonly Regex YearRangeSuffix = new(
        @"\s*\(\d{4}(?:\s*-\s*\d{4})?\)\s*$", RegexOptions.CultureInvariant);

    /// <summary>
    /// F-M498: die Seite kennt genau sieben Rip-Werte (WEB, HDTV, HEVC, DVDRip, DVDSCR, BDRip,
    /// BluRay). Release-Namen schreiben das aber anders — "WEB-DL", "WEBRip", "BRRip", "x265",
    /// "Blu-Ray". Gemessen 15.11.2026 im scharfen Lauf: jede Folge wurde mit
    /// "refused: rip must be one of …" abgelehnt, weil "WEB-DL" durchgereicht wurde und die
    /// Vorpruefung den Wert zu Recht verwarf. Die Zuordnung nimmt den ERSTEN Treffer, Quelle vor
    /// Codec: "WEB-DL x265" ist WEB, nicht HEVC. Findet sich nichts, bleibt das Feld leer — das
    /// ist ein erlaubter Wert, die Seite speichert dann keinen Rip.
    /// </summary>
    /// <param name="quality">Qualitaets-/Release-Angabe, wie sie im Dateinamen steht.</param>
    /// <returns>Ein Wert aus <see cref="Rips"/>.</returns>
    public static string RipFromQuality(string? quality)
    {
        var q = (quality ?? string.Empty).ToUpperInvariant();

        // Reihenfolge ist Absicht: erst die Quellen, dann der Codec als Rueckfall.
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
            // WEB-DL, WEBRip, WEB = dieselbe Schublade der Seite.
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

    // F-M501: die beiden Angleichungen der Namenssuche — "und" als eigenes Wort, und jede Folge von
    // Leerraum als ein Leerzeichen.
    private static readonly Regex WordUnd = new(@"\bund\b", RegexOptions.CultureInvariant);

    private static readonly Regex WhitespaceRun = new(@"\s+", RegexOptions.CultureInvariant);

    private readonly HttpClient _http;

    /// <summary>
    /// F-M665: der Archiv-Cache des Laufs, oder <c>null</c> (dann nur Merker). Es ist DIESELBE Instanz,
    /// die auch jede andere Engine benutzt — der Cache trennt die Quellen ueber den Schluessel,
    /// nicht ueber das Verzeichnis.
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
    /// F-M686: wie viele Einträge der LETZTEN Suche verworfen wurden, weil ein Feld dem Vokabular der
    /// Seite widersprach (F-M533). Der Zähler steht am CLIENT und nicht am Suchendpunkt, weil die Suche
    /// seit F-M686 hinter der Engine liegt: der Lauf liest ihn über denselben Client, den er der Engine
    /// reicht — eine zweite Zählstelle gäbe es sonst nicht mehr zu lesen.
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
    /// F-M523 (Operator-Anweisung 17.11.2026: „Die Serien und movieid von tvst speichern wir?" — ja,
    /// und zwar auch beim Download): die Nummer, die die letzte Suche in der Serienliste gefunden hat.
    /// <para>
    /// Warum sie hier steht: der Endpunkt löst die Nummer beim Suchen auf und brauchte sie bisher nur
    /// für den einen Abruf. Schreiben konnte sie nur der Upload-Weg (<c>die Seite der Titel-Frage</c>) — deshalb
    /// hatte Sample Series 512 aus dem Staffel-Upload im Store, Sample Show und eine dritte Serie aus dem
    /// Download aber nicht, und jeder Lauf holte die Serienliste erneut. Der Endpunkt legt die Nummer
    /// hier ab, die Download-Pipeline schreibt sie über denselben Weg wie die Filmnummer
    /// (<c>Registry.SetTvstShowId</c>, F-M517).
    /// </para>
    /// <para>
    /// <c>null</c> heißt „diese Suche hat keine Nummer aufgelöst" — der Wert wird am Anfang jeder Suche
    /// zurückgesetzt, damit nie die Nummer des vorigen Titels weiterlebt.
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
    /// Der Cache ist der BESTEHENDE (<see cref="ArchiveDiskCache"/>, F-M370) und er gehoert keiner
    /// Quelle: eine Ablage, eine Frist, eine Groessengrenze, die zwei vorhandenen GUI-Felder. Jede
    /// Engine bekommt dieselbe Instanz; welche Quelle eine Datei geliefert hat, steht im Schluessel
    /// (<see cref="ArchiveKey.ForTvstSeason"/>). Ein Client ohne Cache verhaelt sich wie vorher:
    /// die Staffel-ZIP lebt dann nur im Merker des Laufs.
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

        var html = await GetStringAsync(BaseUrl + "/add.html", null, cancellationToken).ConfigureAwait(false);
        var shows = ParseShows(html);
        if (shows.Count > 0)
        {
            _showsCache = shows;
        }

        return shows;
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
    /// F-M516: die Seitensuche — der Weg von einem Namen zu einer Id, den die Seite selbst anbietet.
    /// <para>
    /// Gemessen am 16.11.2026: das Suchformular jeder Seite postet <c>qs</c> an <c>/search2.php</c>;
    /// derselbe Aufruf als GET (<c>/search2.php?qs=Weissensee</c>) liefert dieselbe Trefferliste. Ein
    /// Treffer ist ein Link <c>/tvshow-&lt;id&gt;.html</c> mit dem Namen und dem Zeitraum daneben.
    /// </para>
    /// <para>
    /// DIE SUCHE IST WEICH — sie taugt zum FINDEN, nicht zum BEWEISEN. Gemessen: <c>Pagan Peak</c>
    /// liefert „Twin Peaks“ und „Peaky Blinders“, also Treffer, die kein Wort mit der Frage teilen.
    /// Deshalb wird ihr Ergebnis im Auflöser durch denselben engen Vergleich geschickt wie die
    /// Serienliste; „kein Treffer in der Suche“ heißt hier nichts und wird dort nicht als Beweis
    /// genommen.
    /// </para>
    /// </summary>
    /// <param name="query">Der Suchbegriff — in der Praxis der Show-Name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Id → Name ohne den Zeitraum; leer, wenn die Seite nichts findet.</returns>
    public async Task<IReadOnlyDictionary<int, string>> SearchShowsAsync(
        string query, CancellationToken cancellationToken = default)
    {
        var html = await GetStringAsync(
            BaseUrl + "/search2.php?qs=" + Uri.EscapeDataString(query ?? string.Empty), null, cancellationToken)
            .ConfigureAwait(false);
        return ParseShowSearch(html);
    }

    /// <summary>
    /// F-M516: parst eine Trefferliste der Seitensuche. Der Zeitraum in Klammern wird abgeschnitten,
    /// sonst fände der enge Vergleich den Namen nie wieder (`Weissensee (2010-2026)`).
    /// </summary>
    /// <param name="html">Die Seite.</param>
    /// <returns>Id → Name; leer bei „No results found“ oder einer unparsbaren Seite.</returns>
    /// <summary>F-M892: ein Treffer der Seitensuche MIT dem Zeitraum, den die Seite daneben schreibt.</summary>
    /// <param name="Id">Die Seriennummer der Seite.</param>
    /// <param name="Name">Der Name ohne den Zeitraum.</param>
    /// <param name="FromYear">Erstes Jahr des Zeitraums, oder null.</param>
    /// <param name="ToYear">Letztes Jahr des Zeitraums, oder null.</param>
    public readonly record struct ShowEntry(int Id, string Name, int? FromYear, int? ToYear);

    private static readonly Regex YearRangeInName = new(
        @"\(\s*(\d{4})\s*(?:-\s*(\d{4}))?\s*\)\s*$", RegexOptions.CultureInvariant);

    /// <summary>
    /// F-M892: die Trefferliste MIT Zeitraum. Die Serienliste der Seite (das Auswahlfeld auf
    /// <c>/add.html</c>) fuehrt NAEHMLICH KEIN Jahr — „Trinity“ (2009) und ein neues „Trinity“ (2026)
    /// sehen dort gleich aus. Nur die Seitensuche schreibt „Trinity (2009-2009)“ daneben, und genau
    /// daran laesst sich pruefen, ob der Treffer ueberhaupt unser Jahr fuehrt.
    /// </summary>
    /// <param name="html">Die Trefferseite.</param>
    /// <returns>Die Treffer in der Reihenfolge der Seite; leer, wenn nichts dasteht.</returns>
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
    /// F-M892: die Seitensuche mit Zeitraum — der Weg, an dem sich das Jahr pruefen laesst.
    /// </summary>
    /// <param name="query">Der Suchbegriff.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Die Treffer mit Zeitraum; leer, wenn die Seite nichts findet.</returns>
    public async Task<IReadOnlyList<ShowEntry>> SearchShowsWithYearsAsync(
        string query, CancellationToken cancellationToken = default)
    {
        var html = await GetStringAsync(
            BaseUrl + "/search2.php?qs=" + Uri.EscapeDataString(query ?? string.Empty), null, cancellationToken)
            .ConfigureAwait(false);
        return ParseShowSearchDetailed(html);
    }

    /// <summary>
    /// F-M892 (Operator-Entscheidung 03.12.2026, „beim Anlegen pruefen, ob die gefundene Serie das Jahr
    /// ueberhaupt fuehrt“): die Nummer zu einem Namen — aber nur, wenn der Treffer unser Jahr fuehrt.
    /// <para>
    /// Gemessen am 03.12.2026: die Serienliste fuehrt „Trinity“ (Nr. 531, Zeitraum 2009-2009) und
    /// „Trinity Blood“ (Nr. 4272, 2005-2026) ohne Jahr im Auswahlfeld. Unser Medium „Trinity“ von 2026
    /// fand dort also den Namensvetter von 2009 — ein Objekt, das eine andere Serie ist.
    /// </para>
    /// </summary>
    /// <param name="treffer">Die Treffer der Seitensuche mit Zeitraum.</param>
    /// <param name="name">Der gesuchte Name.</param>
    /// <param name="jahr">Unser Jahr, oder null wenn keines bekannt ist.</param>
    /// <returns>
    /// Die Nummer und kein Grund, oder null mit einem Grund, wenn ein Namensvetter das Jahr nicht
    /// fuehrt, oder null ohne Grund, wenn die Suche den Namen gar nicht nennt (dann entscheidet die
    /// Serienliste wie bisher).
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
            // Die Suche nennt den Namen nicht — sie ist weich, ihr Schweigen beweist nichts.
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
    /// F-M501 (Operator-Entscheidung 15.11.2026, nachgeschärft: „Doch Ähnlichkeitssuche. Aber
    /// groß/Kleinschreibung. And = und. Leerzeichen mehr oder weniger. Ähnlichkeit eng halten“): der
    /// Name, auf den zwei Seriennamen verglichen werden — und die EINZIGEN drei Angleichungen, die
    /// erlaubt sind.
    /// <list type="bullet">
    /// <item><description>Groß-/Kleinschreibung zählt nicht.</description></item>
    /// <item><description><c>&amp;</c>, <c>and</c> und <c>und</c> gelten als dasselbe Wort — als Wort,
    /// nicht als Buchstabenfolge: „Rundschau“ wird nicht zu „Randschau“.</description></item>
    /// <item><description>Mehrere oder fehlende Leerzeichen zählen nicht; jede Folge von Leerraum wird
    /// zu einem einzelnen Leerzeichen.</description></item>
    /// </list>
    /// <para>
    /// Was hier ABSICHTLICH NICHT passiert: führende Artikel werden nicht entfernt („Sample Series“ bleibt
    /// „Sample Series“), es gibt keinen Teilstring-Treffer („Sample Series“ findet „Sample Series Two“ nicht) und
    /// kein Ähnlichkeitsmaß (kein Levenshtein, keine Token-Quote, keine Jahres-Toleranz). Genau diese
    /// Grenze hält Doppeleinträge draußen: eine Schreibweise, die nur „ähnlich“ ist, ist eine andere
    /// Serie.
    /// </para>
    /// </summary>
    /// <param name="name">Der Name, wie er geschrieben steht.</param>
    /// <returns>Der Vergleichsschlüssel; leer, wenn der Name leer war.</returns>
    public static string NormalizeShowName(string? name)
    {
        var text = (name ?? string.Empty).Trim().ToLowerInvariant();
        if (text.Length == 0)
        {
            return string.Empty;
        }

        // "&" ist ein Wort fuer sich: aus "Rick&Morty" wird "rick and morty".
        text = text.Replace("&", " and ", StringComparison.Ordinal);

        // "und" NUR als eigenes Wort — sonst wuerde aus "Rundschau" ein "Randschau".
        text = WordUnd.Replace(text, "and");

        // Leerraum: eine Folge wird zu einem Leerzeichen, aussen bleibt nichts stehen.
        return WhitespaceRun.Replace(text, " ").Trim();
    }

    /// <summary>
    /// F-M501: der Name einer Serie, so eng verglichen, wie es die Seite erlaubt — die drei
    /// Angleichungen aus <see cref="NormalizeShowName"/> und sonst Gleichheit.
    /// <para>
    /// Die frühere „enthält“-Stufe ist WEG (Operator-Entscheidung 15.11.2026: „Ähnlichkeit eng halten“,
    /// „Tmdb titel führt auch für Doppeleinträge“). Sie war der Grund, warum ein TMDb-Titel, den die
    /// Seite anders schreibt, still auf einen NAMENSÄHNLICHEN Doppeleintrag zeigte — und damit auf die
    /// falsche Serie, deren Nummer dann im Store gestanden hätte.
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
        // F-M543: die Folgenliste einer Staffel wird je Lauf einmal geholt.
        lock (_episodeLabels)
        {
            if (_seasonPages.TryGetValue((showId, season), out var gemerkt))
            {
                return gemerkt;
            }
        }

        // F-M943: dieselbe Seite, EIN Abruf — die Sprachauskunft liest sie mit.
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
    /// F-M543: verwirft die gemerkte Folgenliste einer Staffel. Noetig, sobald WIR eine Folge oder eine
    /// Serie anlegen — dann ist die Liste, die wir vorher gelesen haben, nicht mehr wahr.
    /// </summary>
    /// <param name="showId">Show id.</param>
    /// <param name="season">Season number.</param>
    /// <summary>
    /// F-M543: verwirft alle gemerkten Folgenlisten. Wird nach einer Anlage aufgerufen, weil wir dann
    /// nicht wissen, welche Staffelseite die neue ist.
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
    /// F-M995: eine Zeile der Staffelseite — Folge, Folgenseite, Anzahl und die Sprachen, die es gibt.
    /// </summary>
    /// <param name="PageId">Die Kennung der Folgenseite.</param>
    /// <param name="Season">Die Staffel, wie die Seite sie schreibt.</param>
    /// <param name="Episode">Die Folge, wie die Seite sie schreibt.</param>
    /// <param name="Amount">Die Anzahl, die die Seite nennt.</param>
    /// <param name="Languages">Die Sprachen der Fahnen (leer heißt: keine).</param>
    public sealed record SeasonRow(
        int PageId, int Season, int Episode, int Amount, IReadOnlyList<string> Languages);

    /// <summary>
    /// F-M995: liest die Staffelseite Zeile für Zeile. Gemessen am 12.12.2026 an
    /// <c>/tvshow-4246-1.html</c>: je Folge eine Tabellenzeile mit <c>1x08</c>, einem Link auf
    /// <c>episode-87819.html</c>, einer Anzahl und je Sprache einer Fahne
    /// (<c>images/flags/en.gif</c>); <c>blank.gif</c> ist der leere Platz und zählt nicht.
    /// </summary>
    /// <param name="html">Die Staffelseite.</param>
    /// <returns>Die Zeilen in der Reihenfolge der Seite.</returns>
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
    /// F-M995: die Staffelseite selbst — erst aus der Ablage, sonst von der Seite. Sie ist der
    /// Onepager ueber alle Folgen und Sprachen einer Staffel (gemessen am 12.12.2026 an
    /// <c>/tvshow-4246-1.html</c>) und wird deshalb abgelegt, nicht nur erinnert.
    /// </summary>
    /// <param name="showId">Die Serie.</param>
    /// <param name="season">Die Staffel.</param>
    /// <param name="cancellationToken">Abbruch.</param>
    /// <returns>Die Seite als Text (leer, wenn sie nicht kommt).</returns>
    public async Task<string> SeasonHtmlAsync(int showId, int season, CancellationToken cancellationToken = default)
    {
        // F-M943: beide Leser (Sprachauskunft und Folgenliste) teilen EINEN Abruf je Lauf.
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
    /// F-M995: die Zeilen der Staffelseite — aus der Ablage, sonst von der Seite.
    /// </summary>
    /// <param name="showId">Die Serie.</param>
    /// <param name="season">Die Staffel.</param>
    /// <param name="cancellationToken">Abbruch.</param>
    /// <returns>Die Zeilen.</returns>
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
        // F-M543: die Ueberschrift einer Seite aendert sich nie — einmal lesen genuegt fuer den Lauf.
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

        // F-M995: die Staffelseite kann eine Folgenseite nennen, die es nicht mehr gibt. Das ist ein
        // Ergebnis („diese Folge fuehrt nichts") und kein Ausfall — 404 heisst leer, alles andere wirft.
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
        // F-M878: derselbe Grund-Satz wie bei SubDL — ein fehlender Parameter ist kein Urteil der Seite.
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

        // Die Seite bestätigt mit ihrem eigenen Satz („Thank you …"); alles andere ist keine Annahme.
        return body.Contains("thank", StringComparison.OrdinalIgnoreCase)
            ? new ScribeReportResult(ScribeReportOutcome.Accepted)
            : new ScribeReportResult(
                ScribeReportOutcome.Failed, $"page without confirmation: {Kurz(body)}");
    }

    /// <summary>F-M878: eine Seite in einer Zeile, damit der Grund lesbar bleibt.</summary>
    /// <param name="body">Der Rumpf der Antwort.</param>
    /// <returns>Die ersten 120 Zeichen, Zeilenumbrüche zu Leerzeichen.</returns>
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

        // F-M502: beide Seiten durch die Bruecke — der gesuchte Code kann ISO sein, der Eintrag traegt
        // das Kuerzel der Flagge. Nur wenn eine Seite unbekannt bleibt, gilt der rohe Wert.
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
        // F-M543: einmal gefundene Folgenseiten bleiben gemerkt; die Ueberschriften der Kandidaten
        // kosteten vorher je Suche eine Anfrage pro Kandidat.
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
    /// F-M662 (Bediener-Anweisung 21.11.2026: „bevorzugt staffelpacks von tvst und die dann auch cachen",
    /// „Auch auf tvst regulär und hi suchen"): the season archive of ONE language.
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

        // F-M678: die Download-Seite verlangt ein Cookie, das die Staffelseite setzt; ohne Sitzung
        // antwortet sie mit 171 Bytes "Your request could not be served … cookies disabled". Der
        // gemeinsame HttpClient dieses Clients haelt keine Cookies, deshalb lieferte Stufe 1 fuer JEDE
        // Sprache nichts und der Einzelweg der Folgenseite musste einspringen. Die Cookies der
        // Staffelseite werden darum aus ihren Set-Cookie-Koepfen gelesen und beim Download
        // mitgeschickt — ueber DENSELBEN Client, damit der Abruf im selben Handler bleibt.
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
            // F-M942: DAS ist die Aussage der Seite selbst — „fuer diese Sprache gibt es hier keine
            // Staffel-ZIP". Alle anderen null-Ausgaenge dieser Methode sind Uebersetzungs- oder
            // Netzwehen und werden NICHT gemerkt.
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
    /// F-M663 (21.11.2026): EIN Abruf je (Serie, Staffel, Sprache) pro Lauf.
    /// <para>
    /// Der Lauf fragt jede Folge EINZELN an (<c>SearchAsync</c> je Medium), die ZIP gilt aber fuer die
    /// ganze Staffel: bei Sample Show S02 sind das 9 Folgen je 610.807 B fuer dieselben 27 Dateien. Der
    /// Merker haelt die GELESENEN Eintraege samt Bytes, damit sowohl die naechste Folge (Suche) als
    /// auch der Abruf eines Treffers keine zweite Anfrage kosten.
    /// </para>
    /// <para>
    /// Ein Fehlschlag wird MITGEMERKT (leere Liste plus Grund): „ein Abruf je Staffel und Sprache" gilt
    /// auch dann, wenn er schiefgeht — sonst klopfte jede der neun Folgen erneut an eine Seite, die
    /// schon nicht geantwortet hat.
    /// </para>
    /// </summary>
    // F-M768 (Betreiber 26.11.2026: „Merker ganz streichen"): es gibt KEINEN Merker mehr. Weder Bytes
    // noch Namen werden gehalten: jeder Aufruf liest die Staffel-ZIP aus der Ablage auf der Platte (oder
    // holt sie EINMAL) und entpackt sie. Was das kostet, ist ein Lesevorgang plus Entpacken — keine
    // Anfrage. Ein Fehlschlag wird nicht gemerkt; er wird beim naechsten Aufruf erneut versucht.

    /// <summary>
    /// F-M663: warum die Staffel-ZIP des zuletzt gefragten (Serie, Staffel, Sprache) nicht nutzbar
    /// war — null, wenn sie gelesen wurde. Nur fuer die Logzeile des Laufs; hier wirft nichts.
    /// </summary>
    public string? LastSeasonPackError { get; private set; }

    /// <summary>
    /// F-M942: ob der letzte Griff auf die Staffel-ZIP daran scheiterte, dass die SEITE fuer diese
    /// Sprache keine ZIP traegt — nur dann lohnt ein Merker.
    /// </summary>
    public bool LastSeasonArchiveMissingOnSite { get; private set; }

    /// <summary>
    /// Gets a value indicating whether die zuletzt gelesene Staffel-ZIP aus der Ablage kam statt aus
    /// einem Abruf (F-M998). Ein Treffer kostet weder Anfrage noch Kontingent und zaehlt deshalb nicht
    /// als Download — die Engine reicht das Kennzeichen an ihr Ergebnis weiter.
    /// </summary>
    public bool LastSeasonArchiveFromCache { get; private set; }

    /// <summary>
    /// F-M943: die Sprachkuerzel, die die Staffelseite JE FOLGE als Verweis fuehrt
    /// (<c>episode-77929-en.html</c>, <c>subtitle-512-8-de.html</c>). Die Uebersicht ist damit die
    /// Auskunft darueber, welche Sprachen diese Staffel ueberhaupt traegt.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex LanguageLink = new(
        "(?:episode|subtitle)-\\d+(?:-\\d+)?-([a-z]{2,3})\\.html",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// F-M943: je Staffel die Sprachen, die ihre Uebersicht nennt — einmal je Lauf gelesen.
    /// </summary>
    private readonly Dictionary<(int ShowId, int Season), HashSet<string>> _seasonLanguages = new();

    /// <summary>
    /// F-M943: die Staffelseite selbst, je Lauf einmal geholt. Zwei Leser brauchen sie — die Folgenliste
    /// (F-M543) und die Sprachauskunft — und beide sollen dieselbe Antwort aus EINEM Abruf bekommen.
    /// </summary>
    private readonly Dictionary<(int ShowId, int Season), string> _seasonHtml = new();

    /// <summary>
    /// F-M942: der Merker des Laufs — (Serie, Staffel, Sprache) → bis wann der Versuch als
    /// aussichtslos gilt. Er lebt nur so lange wie dieser Client, also fuer einen Lauf; die Frist
    /// fuer den naechsten Lauf steht in <see cref="ArchiveDiskCache.TryGetSeasonMiss"/>.
    /// </summary>
    private readonly Dictionary<string, DateTime> _seasonMiss = new(StringComparer.Ordinal);

    /// <summary>
    /// F-M942: wie lange ein Staffel-Fehlschlag gemerkt wird. Null heisst „nur innerhalb dieses Laufs"
    /// — das ist der Fall bei Manual/Never, wo es keinen Takt gibt, an dem eine Frist haengen koennte.
    /// </summary>
    public TimeSpan SeasonMissTtl { get; set; }

    /// <summary>
    /// F-M944: der Melder dieser Quelle. Ohne ihn bleibt jede Anfrage unsichtbar; gesetzt wird er von
    /// der Engine, die den Client ohnehin haelt.
    /// </summary>
    public Microsoft.Extensions.Logging.ILogger? Logger { get; set; }


    /// <summary>
    /// F-M663: die Eintraege der Staffel-ZIP einer Sprache. Leer, wenn die Seite keine ZIP fuer diese
    /// Sprache traegt oder sie nicht lesbar ist; der Grund steht dann in
    /// <see cref="LastSeasonPackError"/>.
    /// <para>
    /// F-M665/F-M768: die ZIP liegt in <see cref="ArchiveDiskCache"/> — der Ablage, die jede Engine
    /// benutzt —, unter eigenem Schluesselraum je Quelle (<see cref="ArchiveKey.ForTvstSeason"/>) und
    /// unter der Frist und der Groessengrenze, die fuer die ganze Ablage gelten. Ein Treffer wird
    /// gelesen, nicht geholt: ein Lauf, der die Staffel schon bezahlt hat, zahlt sie im naechsten nicht
    /// wieder. Einen Merker gibt es nicht mehr — jeder Aufruf liest aus der Ablage und entpackt.
    /// </para>
    /// <para>
    /// Es wird NICHTS geworfen ausser einem echten Abbruch: Stufe 1 ist eine Abkuerzung, kein Muss —
    /// faellt sie aus, laeuft der Einzelweg der Folgenseite weiter.
    /// </para>
    /// </summary>
    /// <param name="showId">The site's show id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="language">The site's language code, e.g. <c>en</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>One entry per <c>.srt</c> member; empty when there is no usable archive.</returns>
    /// <summary>
    /// F-M1090: der Index einer Staffel-ZIP, einmal gelesen. Gemessen am 17.12.2026: 2.630 Fragen
    /// an diese Quelle in einem Lauf, und JEDE las die ganze ZIP von der Platte und entpackte sie
    /// neu — der einzige Posten, der die Spitze von +340 MB im Download erklaert. Gehalten wird nur
    /// die LISTE der Eintraege (Name, Staffel, Folge, Sprache, HI), nicht die Bytes und nicht der
    /// Text: wenige KB je Staffel statt zig MB je Frage.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<TvSubtitlesPackEntry>> PackIndex = new();

    /// <summary>
    /// F-M1090: der Index gilt je Client. Zwei Clients (Test, Neuaufbau der Quelle) teilen sich keinen
    /// Eintrag — sonst beantwortet ein fremder Client die Frage, ohne die Seite je gesehen zu haben.
    /// </summary>
    private readonly string _indexScope = Guid.NewGuid().ToString("N")[..8];

    /// <summary>F-M1090: wie viele Staffel-Indizes hoechstens gehalten werden.</summary>
    private const int PackIndexLimit = 128;

    /// <summary>
    /// F-M1094: die Bytes der zuletzt gelesenen Staffel-ZIP. Der Index (F-M1090) spart das Entpacken
    /// beim Suchen, aber <see cref="DownloadPackMemberAsync"/> holt je Folge die ZIP erneut von der
    /// Platte — gemessen am 17.12.2026: 26 Lesevorgaenge fuer 3 Behälter in einem Lauf ueber 10 Folgen.
    /// Gehalten werden hoechstens vier Behälter bis 4 MB, am Laufende freigegeben.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> PackBytes = new();
    private const int PackBytesLimit = 4;
    private const int PackBytesCeiling = 4 * 1024 * 1024;

    /// <summary>
    /// F-M1090: gibt die gehaltenen Staffel-Indizes frei. Wird am Laufende gerufen, damit zwischen
    /// zwei Laeufen nichts liegen bleibt.
    /// </summary>
    public static void ResetPackIndex()
    {
        PackIndex.Clear();
        PackBytes.Clear(); // F-M1094
    }

    /// <summary>F-M1094: haelt einen Behälter im Speicher, gedeckelt und ohne Fehler nach aussen.</summary>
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

        // F-M1090: derselbe Griff wird in einem Lauf hundertfach gestellt — der Index steht nach dem
        // ersten Mal.
        string indexKey = string.Format(CultureInfo.InvariantCulture, "{0}|{1}|{2}|{3}", _indexScope, showId, season, lang);
        if (PackIndex.TryGetValue(indexKey, out IReadOnlyList<TvSubtitlesPackEntry>? bekannt))
        {
            LastSeasonPackError = null;
            return bekannt;
        }

        // F-M768: kein Merker, kein Gedaechtnis. Die Bytes kommen aus der Ablage (oder aus EINEM Abruf)
        // und sind nach dem Entpacken wieder Freigabe; gehalten wird nur die Liste, die der Aufrufer
        // gerade braucht.
        IReadOnlyList<TvSubtitlesPackEntry> files = Array.Empty<TvSubtitlesPackEntry>();
        string? fehler = null;

        // F-M943: NICHT vorab. Ein Griff, der traegt, soll keinen Abruf mehr kosten als bisher — die
        // Uebersicht wird erst gefragt, wenn der Griff leer blieb, und beantwortet dann, ob es sich
        // lohnt, ueberhaupt weiterzumachen.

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
                // F-M663: kaputte ZIP, halbe Antwort, was auch immer — EINE Zeile Grund, kein Abbruch.
                fehler = ex.GetType().Name + ": " + ex.Message;
            }
        }

        LastSeasonPackError = fehler;
        if (fehler is null && files.Count > 0)
        {
            if (PackIndex.Count >= PackIndexLimit)
            {
                PackIndex.Clear(); // einfach und gedeckelt — ein Lauf braucht selten mehr als eine Handvoll
            }

            PackIndex[indexKey] = files;
        }

        return files;
    }

    /// <summary>
    /// F-M766: die Bytes der Staffel-ZIP — aus dem Platten-Cache, sonst EIN Abruf. Nichts wird gehalten:
    /// der Aufrufer liest, was er braucht, und die Bytes sind danach Freigabe.
    /// </summary>
    /// <param name="showId">The site's show id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="language">Language code, already lower-cased.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The archive bytes, or null with the reason in <see cref="LastSeasonPackError"/>.</returns>
    private async Task<byte[]?> SeasonArchiveAsync(
        int showId, int season, string language, CancellationToken cancellationToken)
    {
        // F-M665: eigener Schluesselraum je Quelle, gebildet aus dem, was den Abruf bestimmt — Serie,
        // Staffel, Sprache. Welche Quelle geliefert hat, steht im Praefix, nicht im Verzeichnis.
        string? schluessel = ArchiveKey.ForTvstSeason(showId, season, language);
        LastSeasonArchiveMissingOnSite = false;
        LastSeasonArchiveFromCache = false;

        // F-M1094: der Behälter steht schon im Speicher — kein Plattenzugriff, kein Entpacken.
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
                // Treffer: die Bytes kommen von der Platte, es geht KEINE Anfrage raus. Und ein alter
                // Merker hat sich damit erledigt (F-M942).
                VergissSeasonMiss(schluessel);
                LastSeasonArchiveFromCache = true;
                MerkeBytes(schluessel, gespeichert); // F-M1094
                return gespeichert;
            }

            // F-M942: dann der Merker. Steht hier „fuer diese Sprache traegt die Staffel keine ZIP",
            // kostet das KEINE Anfrage — genau die 132 Seitenabrufe eines Laufs, die dasselbe sagten.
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

            // F-M943 (e) (Betreiber-Anweisung 09.12.2026: „Erst sehen was da ist, dann zugreifen"): die
            // Uebersicht zuerst. Nennt sie die Sprache nicht, wird die Staffel-ZIP gar nicht erst
            // verlangt — kein Griff auf eine Taste, die die Seite selbst nicht führt.
            if (!await SeasonCarriesLanguageAsync(showId, season, language, cancellationToken).ConfigureAwait(false))
            {
                MerkeSeasonMiss(schluessel);
                return null;
            }

            byte[]? zip = await DownloadSeasonArchiveAsync(showId, season, language, cancellationToken).ConfigureAwait(false);

            // Nur ein gelungener Abruf wird abgelegt. Ein Fehlschlag landet NICHT auf der Platte.
            if (zip is not null)
            {
                _archives?.Put(schluessel, zip);
                VergissSeasonMiss(schluessel);
                return zip;
            }

            // F-M942: „die Seite traegt fuer diese Sprache keine ZIP" ist eine Auskunft und wird
            // gemerkt — ein Netzfehler oder eine unlesbare ZIP dagegen nicht.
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
            // F-M663: kaputte ZIP, halbe Antwort, was auch immer — EINE Zeile Grund, kein Abbruch.
            LastSeasonPackError = ex.GetType().Name + ": " + ex.Message;
            return null;
        }
    }

    /// <summary>
    /// F-M944 (Betreiber-Anweisung 09.12.2026: „Soll ich diese eine Diagnose-Zeile bauen"): eine Zeile je
    /// Anfrage, die diese Quelle stellt — mit dem Pfad und der Kennung. Ohne sie laesst sich nicht
    /// zuordnen, ob eine Staffel wieder gefragt wurde oder nur die Folgenliste gelesen.
    /// </summary>
    /// <param name="ziel">Die vollstaendige Adresse.</param>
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
    /// F-M943 (Betreiber-Anweisung 09.12.2026: „Wenn de doch gar nicht bei tvst geführt wird in der
    /// Übersicht"): welche Sprachen trägt diese Staffel überhaupt? Die Staffelseite führt sie JE FOLGE
    /// als eigene Verweise (<c>episode-77929-en.html</c>) — EIN Blick auf die Seite, die der Lauf für
    /// die Folgenliste ohnehin holt, beantwortet die Frage für alle Folgen und alle Sprachen.
    /// <para>
    /// Gemessen an „The Middle" Staffel 8: die Übersicht nennt nur <c>en</c> (24 Folgen) und <c>fr</c>
    /// (23) — Deutsch kommt nicht vor. Der Lauf fragte trotzdem 44-mal die deutsche Staffel-ZIP.
    /// </para>
    /// <para>
    /// Eine leere Menge heißt „die Seite war nicht lesbar" und sperrt NICHTS: dann entscheidet wie
    /// bisher der Griff selbst.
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
    /// F-M943: führt die Übersicht dieser Staffel die Sprache? Ist sie nicht lesbar, lautet die
    /// Antwort „ja" — dann entscheidet der Griff selbst, nie die Lücke einer Seite.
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
            // Der Grund fuer die Zeile des Laufs — gesetzt an EINER Stelle, damit Staffel-ZIP und
            // Folgenseite denselben Satz tragen (F-M943).
            LastSeasonPackError = "die Uebersicht dieser Staffel fuehrt kein " + gesucht + " (F-M943)";
        }

        return da;
    }

    /// <summary>
    /// F-M942: gilt fuer diesen Gegenstand noch der Vermerk „keine ZIP fuer diese Sprache"? Gefragt
    /// werden beide Ablagen — der Merker des Laufs zuerst (kein Plattenzugriff), dann die Platte.
    /// </summary>
    /// <param name="schluessel">Archivschluessel der Staffel-ZIP.</param>
    /// <param name="bis">Bis wann der Vermerk gilt.</param>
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
            // Der Plattenvermerk wandert in den Merker des Laufs: die naechste Folge derselben Staffel
            // soll nicht wieder die Platte lesen.
            _seasonMiss[schluessel] = platte;
            return true;
        }

        return false;
    }

    /// <summary>
    /// F-M942: merkt einen Fehlschlag. Die Frist ist <see cref="SeasonMissTtl"/> — der Takt des
    /// Eintrags minus drei Stunden, den der Ablauf setzt. Ist sie null (Manual/Never: es gibt keinen
    /// Takt), gilt der Vermerk nur fuer diesen Lauf.
    /// </summary>
    /// <param name="schluessel">Archivschluessel der Staffel-ZIP.</param>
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
    /// F-M942: nimmt den Vermerk weg, sobald doch eine ZIP vorliegt.
    /// </summary>
    /// <param name="schluessel">Archivschluessel der Staffel-ZIP.</param>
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
    /// F-M663: EIN Mitglied der gemerkten Staffel-ZIP, ohne zweite Anfrage — der Treffer der Stufe 1
    /// traegt nur seine Nummer im Archiv, die Bytes liegen im Merker.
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

        // F-M766: die Bytes stehen NICHT im Merker. Sie kommen aus dem Platten-Cache (oder aus genau
        // einem Abruf) und werden hier gelesen, nicht gehalten. Gesucht wird ueber den Namen, weil der
        // Merker nur ihn kennt; die Position dient als Rueckfall, wenn ein Archiv sich umsortiert hat.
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
            // F-M663: kaputte ZIP — Grund nennen, nicht werfen; der Einzelweg laeuft weiter.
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
    /// F-M481/F-M574: der Kommentar eines Uploads. Kennungen und Zusatz, sonst nichts — der frueher
    /// hier gebaute Client-Tag (Produktname plus laufende Version) ist am 20.11.2026 entfallen: er
    /// wurde von keiner Stelle gesendet, und F-M641 verbietet Version und Client-Namen im Kommentar.
    /// </summary>
    /// <param name="tmdbId">The TMDb id, when known.</param>
    /// <param name="imdbId">The IMDb id, when known.</param>
    /// <param name="extra">Optional text, placed after the ids.</param>
    /// <returns>The comment line, e.g. <c>TMDb: 1422 / IMDb: tt1442464</c>.</returns>
    public static string Comment(long? tmdbId, string? imdbId, string? extra = null)
    {
        // F-M574: es gibt EINEN Kommentar-Bauer (Api.Endpoints.UploadComment). Diese Fassung bleibt fuer
        // Aufrufer ohne Titel und liefert dieselbe Schreibweise: Kennungen, dann der Zusatz, kein Client-Tag.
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
            // F-M498: der Text prueft den ganzen Payload, nicht showId — der Parametername stand
            // falsch und haengte sich an jede Meldung an ("rip must be one of … (Parameter 'showId')").
            throw new ArgumentException(string.Join("; ", problems), "upload");
        }

        // F-M574: drei Zeilen — Kennungen, Folge mit Serien- und Folgentitel, Jahr.
        var comment = Api.Endpoints.UploadComment.Series(
            imdbId, tmdbId?.ToString(CultureInfo.InvariantCulture), season, episode,
            showTitle, episodeTitle, year);
        return Payload(
            showId, season, episode, SiteLanguage(language)!, rip, release, comment,
            doubleEpisode, hearingImpaired, fileName, data);
    }

    /// <summary>
    /// F-M641 (Betreiber-Vorgabe 20.11.2026): der Upload eines STAFFEL-PACKS an dieselbe Adresse
    /// (<c>/add1.php</c>). Der Staffel-Slot der Seite ist <c>episode=0</c> — ihre Pack-Seite heisst
    /// <c>episode-&lt;show&gt;-&lt;staffel&gt;.html</c>, also ist 0 die Staffel und keine Folge. Gesendet
    /// wird EIN Zip mit den Folgen-SRTs; <c>release</c> traegt den Pack-Namen, der Kommentar die
    /// Staffelzeile (<see cref="Api.Endpoints.UploadComment.Season"/>). Version und Client-Name stehen
    /// nirgends im Kommentar.
    /// <para>
    /// Ein Pack ist immer genau eine Sprache und eine Variante: <paramref name="hearingImpaired"/> gilt
    /// fuer den GANZEN Container. <c>hi</c> geht deshalb nur mit, wenn der Pack ausschliesslich HI ist —
    /// HI und Nicht-HI werden nie gemischt, der Aufrufer bildet je (Sprache, Variante) ein eigenes Paket.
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

        // F-M641: die Seite legt in den Staffel-Slot, was als Datei kommt. Eine einzelne .srt dort
        // waere eine Folge ohne Folgennummer — deshalb ist ein Nicht-Zip hier eine Absage und keine
        // stille Fehlablage.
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

        // F-M641: die Staffelzeile statt der Folge — „IMDb: … / TMDb: … — S02: Serie — 2025".
        var comment = Api.Endpoints.UploadComment.Season(
            imdbId, tmdbId?.ToString(CultureInfo.InvariantCulture), season, showTitle, year);
        return Payload(
            showId, season, 0, SiteLanguage(language)!, rip, release, comment,
            doubleEpisode: false, hearingImpaired, fileName, data);
    }

    /// <summary>
    /// F-M641: die Folgennummern, die in einem Pack-Zip stecken — gelesen aus den Namen der Eintraege
    /// (<c>…S01E03…</c>), aufsteigend und ohne Dubletten. Die Pack-Zeile im Store schreibt sie mit;
    /// was der Zip nicht nennt, wird nicht geraten (dann bleibt die Liste leer).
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
            // Kein lesbarer Zip: die Folgenliste bleibt leer, der Upload laeuft weiter. Die Zahlen
            // sind eine Zugabe zur Zeile, keine Bedingung fuer den Upload.
            return Array.Empty<int>();
        }
    }

    /// <summary>F-M641: die Folge in einem Dateinamen eines Packs — <c>S01E03</c>, Staffel ungenutzt.</summary>
    private static readonly Regex EpisodeInName = new(
        "[sS][0-9]{1,2}[eE]([0-9]{1,4})", RegexOptions.CultureInvariant);

    /// <summary>
    /// F-M480/F-M641: die Pruefungen, die fuer Einzel- und Pack-Upload gleichermassen gelten — eine
    /// Stelle, damit ein Pack nicht an einer Pruefung vorbeikommt, die die Einzelfolge passieren muss.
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

        // F-M502: die Pruefung laeuft ueber die Bruecke, nicht ueber die Tabelle — ein ISO-Code
        // (gre, cze, chi, jpn, deu …) oder ein Code mit Region (pt-BR) wird auf das Kuerzel der Seite
        // gezogen. Was die Bruecke nicht kennt, ist unbekannt und wird nicht geraten.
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
    /// F-M480/F-M641: die Feldliste eines Uploads in der Reihenfolge des Formulars. Einzel und Pack
    /// teilen sie — der einzige Unterschied ist die Folgennummer (0 beim Pack) und der Kommentar.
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
            // F-M498: "hi" ist im Formular ein Kontrollkaestchen mit value="1" (am 15.11.2026 am
            // echten /add.html abgelesen). Ein nicht angehaktes Kaestchen wird gar nicht gesendet —
            // deshalb hier nur bei true, und niemals "hi=0": die Seite kennt keinen Gegenwert.
            fields.Add(new KeyValuePair<string, string>("hi", "1"));
        }

        // F-M502: die Sprache des Eintrags kommt von der Flagge und ist schon ein Seiten-Kuerzel; der
        // gesuchte Code kann dagegen ISO sein ("gre"). Beide laufen deshalb durch dieselbe Bruecke —
        // sonst faende die Ruecklesung einen Eintrag nicht, den der Upload gerade angelegt hat.
        return new TvSubtitlesUpload(
            fields, name, data,
            Languages[siteLanguage].Name, Languages[siteLanguage].Iso3);
    }

    /// <summary>
    /// F-M480: builds the payload that creates a new show (<c>/add-tvshow1.php</c>). The page itself asks
    /// to check first — "Before adding new TV-Show please check if it already exist" — so a caller
    /// resolves the name through <see cref="ResolveShow"/> before it gets here.
    /// <para>
    /// F-M516 (am 16.11.2026 am echten <c>/add-tvshow.php</c> abgelesen): die Feldliste ist
    /// <c>name</c>, <c>year_s</c> (maxlength 4), <c>seasons</c> (maxlength 2), <c>go</c> — in dieser
    /// Reihenfolge, mehr Felder hat das Formular nicht (kein Kommentar, keine Kennung, kein Captcha).
    /// Der Absende-Knopf trägt <b>keinen</b> Namen und geht deshalb nicht mit; gesendet wird
    /// <c>multipart/form-data</c>, weil das Formular genau das als <c>enctype</c> angibt.
    /// </para>
    /// <para>
    /// F-M501: die Staffelzahl ist auf <see cref="MaxSeason"/> (1–22) begrenzt, weil die Seite genau so
    /// viele kennt — ihr Auswahlfeld bietet 1..22. Die frühere Grenze 1..100 war unsere eigene Prüfung
    /// und liess einen Wert durch, den das Formular stillschweigend auf seinen letzten Eintrag zieht:
    /// eine Serie mit 30 Staffeln wäre als 22-Staffel-Serie angelegt worden.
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
    /// F-M516: steht in dieser Seite die Bestätigung der Anlage? Gemessen am 16.11.2026 lautet sie
    /// `<c>&lt;div class="subtitle2"&gt;&lt;b&gt;TV-Show has been added. Thank you.&lt;/b&gt;&lt;/div&gt;</c>`;
    /// das Formular selbst steht auf derselben Seite, die Meldung ist also das einzige Kennzeichen.
    /// </summary>
    /// <param name="html">Die Antwort der Seite (oder die Seite hinter der Weiterleitung).</param>
    /// <returns>True, wenn die Seite die Anlage bestätigt.</returns>
    public static bool AddShowConfirmed(string? html) =>
        !string.IsNullOrEmpty(html)
        && html.Contains(AddShowThanksText, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// F-M516: was die Antwort auf einen Anlege-POST bedeutet — und was sie NICHT bedeutet.
    /// <para>
    /// Belegt ist genau ein Fall: <b>Erfolg</b> = <c>HTTP 302</c> mit leerem Rumpf und
    /// <c>Location: /add-tvshow.php?done=yes</c> (dort steht dann „TV-Show has been added. Thank you.“).
    /// Folgt der Aufrufer der Weiterleitung, kommt dasselbe Kennzeichen als Text an — beide Wege werden
    /// erkannt (Ziel-URL oder Text).
    /// </para>
    /// <para>
    /// NICHT belegt ist die Antwort auf „gibt es schon“ und auf eine Ablehnung: dafür hätte man ein
    /// zweites Mal senden müssen, und eine Anlage ist auf dieser Seite nicht rückholbar. Deshalb wird
    /// hier NUR der Erfolg behauptet. Alles andere ist <see cref="TvstAddShowOutcome.Unclear"/> oder —
    /// bei einem Fehlerstatus — <see cref="TvstAddShowOutcome.Refused"/>; die Wahrheit über das
    /// Ergebnis liefert die Serie selbst (Suche/Liste), nie der Wortlaut.
    /// </para>
    /// </summary>
    /// <param name="status">Der HTTP-Status, null wenn nichts gesendet wurde.</param>
    /// <param name="location">Der <c>Location</c>-Kopf, falls die Weiterleitung nicht verfolgt wurde.</param>
    /// <param name="finalUrl">Die Adresse, bei der die Antwort tatsächlich landete.</param>
    /// <param name="text">Der Text der Antwort, Tags entfernt.</param>
    /// <returns>Einer der Werte aus <see cref="TvstAddShowOutcome"/>.</returns>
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
    /// Die Antwort wird <b>klassifiziert</b>, nicht geglaubt: siehe <see cref="ClassifyAddShow"/>. Eine
    /// Id steht in keiner Antwort — sie kommt aus <see cref="SearchShowsAsync"/> oder
    /// <see cref="ShowsAsync"/>, und beides entscheidet der Aufrufer.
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

        // F-M543: dasselbe fuer die Folgenlisten — eine angelegte Serie bringt neue Staffelseiten.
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
    /// F-M537 (operator order 16.11.2026: „Dann schicken wir doch einfach den Client an tvst mit.
    /// Schadet nicht oder?"): the client identifies itself on EVERY request to the site, as a query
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
        // F-M968: Grenze statt ungebremstem Lesen.
        return await BodyLimit.ReadAsync(response, BodyLimit.SingleSubtitle, cancellationToken).ConfigureAwait(false)
               ?? throw new IOException("file larger than " + BodyLimit.Describe(BodyLimit.SingleSubtitle));
    }

    /// <summary>
    /// F-M678: derselbe GET wie <see cref="GetBytesAsync"/>, aber er liefert die Cookies zurueck, die
    /// die Antwort gesetzt hat, und schickt uebergebene Cookies mit — die Staffel-ZIP gibt es nur,
    /// wenn die Cookies der Staffelseite mitgehen.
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
        // F-M968: Grenze statt ungebremstem Lesen.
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
/// F-M766: ein Eintrag der Staffel-ZIP, wie ihn der MERKER traegt — Name und Nummern, keine Bytes.
/// <see cref="TvSubtitlesPackFile"/> bleibt der Eintrag mit Inhalt, entsteht aber nur fuer die Dauer
/// eines Aufrufs.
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
/// F-M516: was die Seite auf eine Anlage geantwortet hat — roh und gedeutet.
/// </summary>
/// <param name="Sent">False im Trockenlauf; dann ist nichts hinausgegangen.</param>
/// <param name="Status">Der HTTP-Status, null im Trockenlauf.</param>
/// <param name="Location">Der <c>Location</c>-Kopf (die gemessene Erfolgsantwort ist eine 302 dorthin).</param>
/// <param name="FinalUrl">Die Adresse, bei der die Antwort landete — bei verfolgter Weiterleitung die Erfolgsseite.</param>
/// <param name="Response">Der Antworttext ohne Tags, null im Trockenlauf.</param>
/// <param name="BodyBytes">Die Größe des Rumpfes, der gesendet wurde (oder würde).</param>
/// <param name="Outcome">Einer der Werte aus <see cref="TvstAddShowOutcome"/>.</param>
public sealed record TvSubtitlesAddShowResult(
    bool Sent, int? Status, string? Location, string? FinalUrl, string? Response, int BodyBytes, string Outcome);

/// <summary>
/// F-M516: die drei Ausgänge einer Anlage, die die Seite belegen kann — mehr behauptet der Client nicht.
/// </summary>
public static class TvstAddShowOutcome
{
    /// <summary>Die Seite hat die Anlage bestätigt (302 auf <c>?done=yes</c> bzw. deren Text).</summary>
    public const string Created = "created";

    /// <summary>Die Seite hat mit einem Fehlerstatus geantwortet — angelegt ist damit nichts belegt.</summary>
    public const string Refused = "refused";

    /// <summary>Kein Beleg in der Antwort: weder bestätigt noch abgelehnt. Die Serie entscheidet, nicht der Text.</summary>
    public const string Unclear = "unclear";

    /// <summary>Der Trockenlauf: der Rumpf wurde gebaut, gesendet wurde nichts.</summary>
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
