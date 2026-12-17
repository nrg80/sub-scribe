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

namespace Jellyfin.Plugin.SubScribe.Sources.Subf2m;

/// <summary>
/// Der Client dieser Seite. Sie hat KEINE Schnittstelle — alles ist HTML, und drei Dinge daran sind
/// gemessen und für den Umbau wichtig:
/// <list type="number">
/// <item>Die Suche ist ein Freitextfeld (<c>/subtitles/searchbytitle?query=…</c>) und löst eine
/// <b>IMDb-Kennung</b> (<c>tt…</c>) exakt auf; eine nackte Zahl liefert fremde Titel.</item>
/// <item>Eine Serie führt ihre Staffeln als eigene Seiten. Die Seite benennt sie aus
/// (<c>-seventh-season</c>) und gibt sie in beliebiger Reihenfolge zurück — die Staffel wird deshalb
/// über die Ziffer und, wenn die fehlt, über das Ordinalwort gesucht.</item>
/// <item>Eine unbekannte Sprachkennung antwortet <b>nicht</b> mit 404, sondern liefert die ganze
/// Filmliste unter fremden Sprachpfaden. Der Leser findet dort nichts (er prüft den Pfad), und der
/// Client prüft zusätzlich den ausgeschriebenen Sprachnamen.</item>
/// </list>
/// </summary>
public sealed class Subf2mClient
{
    /// <summary>Die Adresse der Seite.</summary>
    public const string BaseUrl = "https://subf2m.co";

    /// <summary>Ordinalwörter der Staffelseiten, wie die Seite sie schreibt.</summary>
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

    /// <summary>
    /// Initializes a new instance of the <see cref="Subf2mClient"/> class.
    /// </summary>
    /// <param name="http">Der HttpClient des Laufs — gereicht, nie selbst gebaut.</param>
    /// <param name="trace">Optionaler Mitschreiber (nur für Diagnose).</param>
    public Subf2mClient(HttpClient http, Action<string>? trace = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _trace = trace;
    }

    /// <summary>Gets der Status der letzten Antwort (0 = kein Abruf).</summary>
    public int LastStatus { get; private set; }

    /// <summary>
    /// Setzt den Status auf null. F-M769: ohne diesen Nullpunkt erbt eine Suche, die gar keine Anfrage
    /// schickt, den Status der letzten und behauptet eine Antwort, die sie nie bekommen hat.
    /// </summary>
    public void ResetStatus() => LastStatus = 0;

    /// <summary>
    /// Sucht Zielseiten zu einem Suchbegriff — Freitext oder IMDb-Kennung. Die Reihenfolge ist die der
    /// Seite.
    /// </summary>
    /// <param name="begriff">Suchbegriff (bevorzugt <c>tt…</c>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die Zielseiten; leer, wenn die Suche nichts findet.</returns>
    public async Task<IReadOnlyList<Subf2mTreffer>> SearchAsync(string begriff, CancellationToken ct)
    {
        string adresse = BaseUrl + "/subtitles/searchbytitle?query="
            + Uri.EscapeDataString(begriff.Trim());
        string? html = await GetStringAsync(adresse, ct).ConfigureAwait(false);
        return html is null ? Array.Empty<Subf2mTreffer>() : ParseTreffer(html);
    }

    /// <summary>
    /// Liest die Treffer aus der Suchseite. Jeder Block beginnt mit einer Überschrift
    /// (<c>Exact</c>/<c>Popular</c>) und trägt die Links darunter.
    /// </summary>
    /// <param name="html">Die Seite.</param>
    /// <returns>Die Treffer in der Reihenfolge der Seite.</returns>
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
            // Rückfall: alle Links der Seite, ohne Gliederung.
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
    /// Wählt aus den Treffern die Seite zur gewünschten Staffel. Die Seite benennt Staffeln aus und
    /// gibt sie in beliebiger Reihenfolge zurück — erst zählt die Ziffer, dann das Ordinalwort.
    /// </summary>
    /// <param name="treffer">Die Treffer der Suche.</param>
    /// <param name="staffel">Die Staffel, oder null für einen Film.</param>
    /// <param name="name">Der Titelname — für den Rückfall, wenn keine Staffelseite passt.</param>
    /// <returns>Der Slug der Zielseite, oder null.</returns>
    public static string? SeiteWaehlen(IReadOnlyList<Subf2mTreffer> treffer, int? staffel, string name)
        => SeitenKandidaten(treffer, staffel, name).FirstOrDefault();

    /// <summary>
    /// Alle Seiten, die den gesuchten Film tragen können, in der Reihenfolge, in der sie zu fragen
    /// sind. Die Seite führt denselben Film zweimal: einmal als <c>the-matrix</c> und einmal als
    /// <c>the-matrix-1999</c>, wobei eine der beiden eine leere Hülle ohne Einträge ist. Gemessen am
    /// 09.12.2026: <c>the-matrix-1999</c> hatte 0 Einträge in jeder Sprache, <c>the-matrix</c> 47
    /// arabische, 4 russische, 100 englische und 4 deutsche. Die Suche listet die leere Hülle zuerst,
    /// deshalb reicht ein einzelner Slug nicht (F-M937).
    /// </summary>
    /// <param name="treffer">Die Treffer der Suche.</param>
    /// <param name="staffel">Die Staffel, oder null für einen Film.</param>
    /// <param name="name">Der Titelname.</param>
    /// <returns>Die Slugs in Frage-Reihenfolge; leer, wenn keiner passt.</returns>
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

            // 1. Der Slug, der der Titel ohne Jahreszahl ist: die volle Seite, nicht die Hülle.
            foreach (Subf2mTreffer t in treffer)
            {
                if (genau.Length > 0 && t.Slug.Equals(genau, StringComparison.OrdinalIgnoreCase) && !liste.Contains(t.Slug))
                {
                    liste.Add(t.Slug);
                }
            }

            // 2. Jeder weitere Slug, der zum Namen passt — der KÜRZESTE zuerst. Gemessen am
            // 09.12.2026: zu "Matrix" nennt die Seite "matrix-runs-on-windows-xp", "matrix-dezionized"
            // und "the-matrix-1999"; die volle Seite heißt "the-matrix" und ist der kürzeste Slug mit
            // dem Wort im Namen. Die Seitenreihenfolge führt hier in die Irre, die Länge nicht.
            foreach (Subf2mTreffer t in treffer
                .Where(t => Aehnlich(t.Slug, name) && !liste.Contains(t.Slug))
                .OrderBy(t => t.Slug.Length)
                .ThenBy(t => treffer.ToList().IndexOf(t)))
            {
                liste.Add(t.Slug);
            }

            // 3. Zuletzt der Rest in Seitenreihenfolge (F-M938): gefragt wurde mit der IMDb-Kennung,
            // die Seite hat also schon geantwortet. Der Name ordnet nur noch, er wirft nichts weg —
            // sonst faellt eine richtige Seite weg, bloss weil ihr Slug anders heißt als der Titel.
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

    /// <summary>Der Slug, den der Titel ohne Jahreszahl und ohne Satzzeichen ergibt.</summary>
    /// <param name="name">Der Titelname.</param>
    /// <returns>Der Slug, oder eine leere Zeichenkette.</returns>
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
    /// Liest die Einträge einer Sprachseite. Die Seite blättert nicht — alles steht auf einer.
    /// <para>
    /// Ein unbekannter Slug liefert die ganze Filmliste: der Leser prüft den Pfad
    /// (<c>&lt;slug&gt;/&lt;sprache&gt;/&lt;id&gt;</c>) und findet dort keinen Eintrag, und der
    /// ausgeschriebene Sprachname muss zur gewünschten Sprache passen (<see cref="SprachePasst"/>).
    /// </para>
    /// </summary>
    /// <param name="slug">Der Slug der Film- oder Staffelseite.</param>
    /// <param name="siteCode">Die Kennung der Sprache im Pfad.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die Einträge; leer, wenn die Seite für diese Sprache nichts führt.</returns>
    public async Task<IReadOnlyList<Subf2mEintrag>> EntriesAsync(
        string slug, string siteCode, CancellationToken ct)
    {
        string html = await GetStringAsync(
            BaseUrl + "/subtitles/" + slug + "/" + siteCode, ct).ConfigureAwait(false) ?? string.Empty;
        return ParseEintraege(html, slug, siteCode);
    }

    /// <summary>
    /// Liest die Einträge aus dem HTML einer Sprachseite.
    /// </summary>
    /// <param name="html">Die Seite.</param>
    /// <param name="slug">Der Slug der Film- oder Staffelseite.</param>
    /// <param name="siteCode">Die Kennung der Sprache im Pfad.</param>
    /// <returns>Die Einträge in der Reihenfolge der Seite.</returns>
    /// <summary>F-M1087: die drei festen Muster der Seite — einmal gebaut.</summary>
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
    /// Stimmt der ausgeschriebene Sprachname der Einträge mit der gewünschten Sprache überein?
    /// </summary>
    /// <param name="eintraege">Die gelesenen Einträge.</param>
    /// <param name="siteCode">Die gewünschte Kennung im Pfad.</param>
    /// <returns>Wahr, wenn die Seite diese Sprache führt (auch bei leerer Liste).</returns>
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
    /// Holt den Download eines Eintrags. Er ist ein ZIP (ein oder mehrere Untertitel) oder — selten —
    /// eine lose Datei; das entscheidet der Inhalt, nicht die Endung.
    /// </summary>
    /// <param name="eintrag">Der Eintrag.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// Die Untertiteldateien (Name, Bytes), die Zahl der ZIP-Einträge, der Status — und das ROHE
    /// Behälterband, sobald es ein echtes ZIP mit mehr als einer Datei war (F-M933 l: nur so kann die
    /// Engine es in die gemeinsame Ablage legen; ein Einzelabruf bekommt hier <c>null</c>).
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

        // F-M968: Grenze statt ungebremstem Lesen — ein 2-GB-Rumpf tötet den Prozess.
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
                // Kein lesbares ZIP: als lose Datei behandeln, der Inhalt entscheidet.
                return (new[] { new Subf2mDatei(eintrag.Labelfrei(), roh) }, 1, LastStatus, null);
            }
        }

        return (new[] { new Subf2mDatei(eintrag.Labelfrei(), roh) }, 1, LastStatus, null);
    }

    /// <summary>Ist die Endung eine Untertiteldatei?</summary>
    /// <param name="name">Der Dateiname.</param>
    /// <returns>Wahr für srt, ass, ssa, sub, vtt, smi, txt.</returns>
    public static bool IstUntertitel(string name)
    {
        string endung = Path.GetExtension(name ?? string.Empty).ToLowerInvariant();
        return endung is ".srt" or ".ass" or ".ssa" or ".sub" or ".vtt" or ".smi" or ".idx" or ".txt";
    }

    /// <summary>Alle Folgenkennungen eines Releasenamens als <c>S01E03</c>.</summary>
    /// <param name="text">Der Releasename.</param>
    /// <returns>Die Kennungen in der Reihenfolge des Textes.</returns>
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

    /// <summary>Prüft die Erreichbarkeit der Seite (eine Suchseite, keine Zugangsdaten).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Der Status, oder 0 ohne Antwort.</returns>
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
        using var antwort = await SendeAsync(adresse, ct).ConfigureAwait(false);
        LastStatus = (int)antwort.StatusCode;
        if (!antwort.IsSuccessStatusCode)
        {
            return null;
        }

        return await antwort.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendeAsync(string adresse, CancellationToken ct)
    {
        // F-M967 (CodeQL cs/local-not-disposed): die Anfrage wurde nie freigegeben. Nach dem
        // Abschluss von SendAsync haelt sie nur noch Kopfzeilen und Adresse — genau dann ist sie
        // entbehrlich, und `using` gibt sie frei.
        using var anfrage = new HttpRequestMessage(HttpMethod.Get, adresse);
        // Die Seite liefert ohne Browserkennung eine andere Fassung; gemessen ist diese hier tragfähig.
        anfrage.Headers.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (X11; Linux aarch64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120 Safari/537.36");
        anfrage.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        _trace?.Invoke("subf2m GET " + adresse);
        return await _http.SendAsync(anfrage, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
    }
}

/// <summary>Eine Zielseite der Suche.</summary>
/// <param name="Slug">Der Slug der Film- oder Staffelseite.</param>
/// <param name="Name">Der Name, wie die Seite ihn schreibt.</param>
/// <param name="Art">Die Überschrift des Blocks (<c>Exact</c>, <c>Popular</c>).</param>
public sealed record Subf2mTreffer(string Slug, string Name, string Art);

/// <summary>Ein Eintrag einer Sprachseite.</summary>
public sealed class Subf2mEintrag
{
    /// <summary>Initializes a new instance of the <see cref="Subf2mEintrag"/> class.</summary>
    /// <param name="id">Die Kennung im Pfad des Downloads.</param>
    /// <param name="slug">Der Slug der Film- oder Staffelseite.</param>
    /// <param name="siteCode">Die Sprachkennung im Pfad.</param>
    /// <param name="releases">Die Namen, die der Eintrag auflistet.</param>
    /// <param name="bewertung">Die Bewertung der Seite (<c>good</c>, <c>bad</c>, leer).</param>
    /// <param name="spracheText">Die Sprache, ausgeschrieben wie die Seite sie nennt.</param>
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

    /// <summary>Gets die Kennung im Pfad des Downloads.</summary>
    public string Id { get; }

    /// <summary>Gets der Slug der Film- oder Staffelseite.</summary>
    public string Slug { get; }

    /// <summary>Gets die Sprachkennung im Pfad.</summary>
    public string SiteCode { get; }

    /// <summary>Gets die Namen, die der Eintrag auflistet.</summary>
    public IReadOnlyList<string> Releases { get; }

    /// <summary>Gets die Bewertung der Seite (<c>good</c>, <c>bad</c> oder leer).</summary>
    public string Bewertung { get; }

    /// <summary>Gets die Sprache, ausgeschrieben wie die Seite sie nennt.</summary>
    public string SpracheText { get; }

    /// <summary>Gets oder setzt die Folgenkennungen der Namen (<c>S01E03</c>).</summary>
    public IReadOnlyList<string> Folgen { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Gets or sets ein Hinweis auf einen Behälter — MEHR ALS EIN NAME oder ein Staffelwort. Der
    /// Beweis ist erst das ZIP (mehr als eine Untertiteldatei), der Hinweis entscheidet nichts.
    /// </summary>
    public bool PackHinweis { get; init; }

    /// <summary>Gets die Sprache des Eintrags als ISO-Kennzeichen des Bestands.</summary>
    /// <returns>Das Kennzeichen, oder null.</returns>
    public string? LanguageOf()
        => Subf2mLanguages.FromSite(SpracheText.Length > 0 ? SpracheText : SiteCode);

    /// <summary>Ein Name für Logzeilen, wenn die Seite keinen Releasenamen führt.</summary>
    /// <returns>Der erste Release-Name oder die Kennung.</returns>
    public string Labelfrei()
        => Releases.Count > 0 ? Releases[0] : Slug + " " + Id;
}

/// <summary>Eine Untertiteldatei aus einem Download.</summary>
/// <param name="Name">Der Name im Archiv.</param>
/// <param name="Bytes">Der Inhalt, unverändert.</param>
public sealed record Subf2mDatei(string Name, byte[] Bytes);
