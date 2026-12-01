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
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Subsource;

/// <summary>
/// Der Client der fünften Quelle: subsource.net über seine REST-Schnittstelle
/// (<c>https://api.subsource.net/api/v1</c>). Wie die vierte Quelle ist das eine echte API mit JSON —
/// kein HTML, das gelesen wird.
/// <para>
/// GEMESSEN am 30.11.2026 mit dem echten Schlüssel, nicht aus der Dokumentation geraten: jede Anfrage
/// trägt <c>X-API-Key</c>, und jede Antwort trägt <c>x-ratelimit-limit/-remaining/-reset/-window</c>
/// (dazu die Stunde und den Tag). Die Suche ist <c>GET /movies/search?searchType=imdb&amp;imdb=tt…</c>
/// oder <c>?searchType=text&amp;q=NAME</c>; die Einträge einer Staffel sind
/// <c>GET /subtitles?movieId=…&amp;language=…&amp;page=N&amp;limit=20</c>; die Bytes sind
/// <c>GET /subtitles/{id}/download</c> und kommen als ZIP (<c>content-type: application/zip</c>).
/// </para>
/// <para>
/// DIE VIER FALLSTRICKE DIESER SCHNITTSTELLE, alle gemessen:
/// <list type="number">
/// <item><description>Eine SERIE ist EIN Eintrag JE STAFFEL — <c>Dark</c> S1 = 29047, S2 = 29171,
/// S3 = 29185, alle mit derselben IMDb-Kennung. Wer die Staffel nicht mitprüft, sucht in Staffel 1,
/// wenn Staffel 3 gefragt war.</description></item>
/// <item><description>Die Sprache ist der NAME der Seite (<c>german</c>), nicht ISO. Ein unbekannter
/// Wert liefert NULL Einträge, nicht alle (<c>language=de</c> → 0 bei 338 vorhandenen). Jeder Eintrag
/// trägt seine Sprache selbst — sie wird deshalb IMMER am Eintrag geprüft.</description></item>
/// <item><description>Es gibt KEINEN Folgen-Parameter: <c>episode=1</c> und <c>episode=6</c> liefern
/// dieselben Zeilen. Die Folge steht im Releasenamen (<c>releaseInfo[0]</c>, z. B.
/// <c>06 In der Hoehle des Loewen</c>) — dort liest <see cref="SubsourceEngine"/> sie.</description></item>
/// <item><description>Ein Staffelpack ist NICHT an <c>files</c> erkennbar (dort steht auch bei einem
/// echten Pack <c>null</c>); das Merkmal ist der Releasename, der eine Staffel und keine Folge
/// nennt.</description></item>
/// </list>
/// </para>
/// <para>
/// DIE BREMMSE IST EINE SONDERLOCKE DIESER QUELLE (F-M830): eine 429 wird EINMAL ausgesessen — bis zum
/// Reset aus der Antwort plus einer frisch gewürfelten Zugabe je Fenster
/// (<see cref="SubsourceBackoff"/>) — und dann wiederholt. Nur ein erschöpftes TAGES-KONTINGENT der
/// Abrufe wird nicht ausgesessen: es ist keine Fenster-Grenze, sondern die Quelle für heute
/// (F-M829). Der Client sagt das am Ausgang; was der Lauf daraus macht, ist nicht seine Sache.
/// </para>
/// </summary>
public sealed class SubsourceClient
{
    /// <summary>Die Adresse der Schnittstelle, mit Versionspfad — so, wie sie jede Anfrage trägt.</summary>
    public const string BaseUrl = "https://api.subsource.net/api/v1";

    /// <summary>Die Kopfzeile, die den Schlüssel trägt (gemessen).</summary>
    public const string ApiKeyHeader = "X-API-Key";

    /// <summary>
    /// Die Zahl der Wiederholungen, die dieser Client einer 429 zugesteht, bevor er die Antwort an den
    /// Lauf zurückgibt: EINMAL aussitzen (F-M830) — dieselbe Regel wie im Text oben, als Zahl, damit
    /// sie an einer Stelle steht.
    /// </summary>
    private const int WaitedRetries = 1;

    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly ILogger? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SubsourceClient"/> class.
    /// </summary>
    /// <param name="http">Der HttpClient des Laufs — gereicht, nie selbst gebaut (Grenzregel b).</param>
    /// <param name="clock">Der Zeitgeber des Laufs, für die Frist der Antwort.</param>
    /// <param name="logger">Der Logger, oder null (die Wartezeit wird protokolliert).</param>
    public SubsourceClient(HttpClient http, TimeProvider? clock = null, ILogger? logger = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>Gets or sets der Schlüssel (<c>X-API-Key</c>). Er kommt aus der Datei der Quelle.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Gets der Status der letzten Anfrage; 0, wenn keine Antwort kam.</summary>
    public int LastStatus { get; private set; }

    /// <summary>
    /// Gets die Frist der letzten 429, wenn die Quelle eine genannt hat — die Zeit, bis zu der das
    /// Fenster der Antwort läuft.
    /// </summary>
    public DateTime? LastResetUtc { get; private set; }

    /// <summary>
    /// F-M814: der Debug-Kanal dieses Clients. Jede Anfrage schreibt zwei Zeilen („API call", „API
    /// response → 200") über <see cref="SiteTrace"/>; die Abfrage-Zeichenkette fällt dabei weg, damit
    /// weder Schlüssel noch Suchwort in ein Protokoll geraten.
    /// </summary>
    public event Action<string>? DebugTrace;

    /// <summary>
    /// Sucht Titel und Staffeln. Die Antwort einer Suche nach einer IMDb-Kennung führt bei einer Serie
    /// EINEN Eintrag JE STAFFEL (<c>season</c>).
    /// </summary>
    /// <param name="imdbId">Die IMDb-Kennung (<c>tt…</c>), wenn bekannt.</param>
    /// <param name="name">Der Name, wenn keine Kennung vorliegt.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die Einträge, oder der Grund.</returns>
    public async Task<SubsourceLookup> SearchTitlesAsync(string? imdbId, string? name, CancellationToken ct)
    {
        // F-M866: die Suche beginnt ohne Status — „0 Treffer" und „keine Antwort" bleiben zwei Aussagen.
        LastStatus = 0;

        string pfad = string.IsNullOrWhiteSpace(imdbId)
            ? "/movies/search?searchType=text&q=" + Uri.EscapeDataString((name ?? string.Empty).Trim())
            : "/movies/search?searchType=imdb&imdb=" + Uri.EscapeDataString(imdbId.Trim());

        Raw antwort = await SendAsync(pfad, ct).ConfigureAwait(false);
        if (antwort.Status is < 200 or >= 300)
        {
            return new SubsourceLookup(false, antwort.Status, Array.Empty<SubsourceTitle>(), antwort.Reason);
        }

        var titel = new List<SubsourceTitle>();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(antwort.Body);
            if (!doc.RootElement.TryGetProperty("data", out JsonElement data)
                || data.ValueKind != JsonValueKind.Array)
            {
                return new SubsourceLookup(true, antwort.Status, titel, null);
            }

            foreach (JsonElement eintrag in data.EnumerateArray())
            {
                int movieId = Zahl(eintrag, "movieId");
                if (movieId <= 0)
                {
                    continue;
                }

                titel.Add(new SubsourceTitle(
                    movieId,
                    Text(eintrag, "title") ?? string.Empty,
                    Text(eintrag, "type") ?? string.Empty,
                    Zahl(eintrag, "season"),
                    Text(eintrag, "imdbId"),
                    Zahl(eintrag, "releaseYear"),
                    Zahl(eintrag, "subtitleCount")));
            }
        }
        catch (JsonException ex)
        {
            return new SubsourceLookup(false, antwort.Status, Array.Empty<SubsourceTitle>(), ex.Message);
        }

        return new SubsourceLookup(true, antwort.Status, titel, null);
    }

    /// <summary>
    /// Liest EINE Seite der Einträge eines Titels (bei einer Serie: EINER Staffel).
    /// </summary>
    /// <param name="movieId">Die Nummer des Titels bei der Seite — bei einer Serie die der Staffel.</param>
    /// <param name="siteLanguage">Der Name der Sprache, wie die Seite sie führt, oder null für alle.</param>
    /// <param name="page">Die Seite, ab 1.</param>
    /// <param name="limit">Einträge je Seite (die Seite nimmt 20 als Vorgabe).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die Einträge dieser Seite, die Zahl der Seiten und der Grund bei einem Fehler.</returns>
    public async Task<SubsourcePage> SubtitlesAsync(
        int movieId, string? siteLanguage, int page, int limit, CancellationToken ct)
    {
        // F-M866: die Seite beginnt ohne Status; was sie nicht abruft, ist keine Antwort.
        LastStatus = 0;

        var pfad = new StringBuilder("/subtitles?movieId=")
            .Append(movieId.ToString(CultureInfo.InvariantCulture))
            .Append("&page=").Append(Math.Max(1, page).ToString(CultureInfo.InvariantCulture))
            .Append("&limit=").Append(Math.Clamp(limit, 1, 50).ToString(CultureInfo.InvariantCulture));

        if (!string.IsNullOrWhiteSpace(siteLanguage))
        {
            pfad.Append("&language=").Append(Uri.EscapeDataString(siteLanguage.Trim()));
        }

        Raw antwort = await SendAsync(pfad.ToString(), ct).ConfigureAwait(false);
        if (antwort.Status is < 200 or >= 300)
        {
            return new SubsourcePage(false, antwort.Status, Array.Empty<SubsourceEntry>(), 0, antwort.Reason);
        }

        var eintraege = new List<SubsourceEntry>();
        int seiten = 0;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(antwort.Body);
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("pagination", out JsonElement pagination)
                && pagination.ValueKind == JsonValueKind.Object)
            {
                seiten = Zahl(pagination, "pages");
            }

            if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            {
                return new SubsourcePage(true, antwort.Status, eintraege, seiten, null);
            }

            foreach (JsonElement eintrag in data.EnumerateArray())
            {
                int subtitleId = Zahl(eintrag, "subtitleId");
                if (subtitleId <= 0)
                {
                    continue;
                }

                eintraege.Add(new SubsourceEntry(
                    subtitleId,
                    Zahl(eintrag, "movieId"),
                    Text(eintrag, "language") ?? string.Empty,
                    Lesen(eintrag, "releaseInfo"),
                    eintrag.TryGetProperty("hearingImpaired", out JsonElement hi)
                        && hi.ValueKind == JsonValueKind.True,
                    Zahl(eintrag, "files"),
                    Rate(eintrag, "framerate"),
                    Zahl(eintrag, "downloads")));
            }
        }
        catch (JsonException ex)
        {
            return new SubsourcePage(false, antwort.Status, Array.Empty<SubsourceEntry>(), 0, ex.Message);
        }

        return new SubsourcePage(true, antwort.Status, eintraege, seiten, null);
    }

    /// <summary>
    /// Holt die Bytes EINES Eintrags. Die Quelle antwortet mit einem ZIP (<c>application/zip</c>), in
    /// dem der Untertitel liegt — entpackt wird in der Engine, weil der Behälter dort gegen die
    /// gewünschte Folge gehalten wird.
    /// </summary>
    /// <param name="subtitleId">Die Kennung des Eintrags (<c>subtitleId</c>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Das Archiv, sein Name aus der Antwort und der Status.</returns>
    public async Task<SubsourceFile> DownloadAsync(int subtitleId, CancellationToken ct)
    {
        if (subtitleId <= 0)
        {
            return new SubsourceFile(0, Array.Empty<byte>(), null, "no subtitle id");
        }

        string pfad = "/subtitles/" + subtitleId.ToString(CultureInfo.InvariantCulture) + "/download";
        Raw antwort = await SendAsync(pfad, ct).ConfigureAwait(false);
        if (antwort.Status is < 200 or >= 300)
        {
            return new SubsourceFile(antwort.Status, Array.Empty<byte>(), null, antwort.Reason);
        }

        return new SubsourceFile(antwort.Status, antwort.Body, antwort.FileName, null);
    }

    /// <summary>
    /// Die Sonde der Ampel: EIN Abruf der letzten Zugänge (<c>/subtitles/recent?limit=1</c>) — der
    /// billigste Weg, den Schlüssel zu prüfen (gemessen: 200 mit Schlüssel, 401 ohne gültigen).
    /// Sie merkt sich NICHTS: jede Prüfung ist eine Anfrage (F-M828).
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Der HTTP-Status; 0, wenn keine Antwort kam.</returns>
    public async Task<int> ProbeAsync(CancellationToken ct)
    {
        Raw antwort = await SendAsync("/subtitles/recent?limit=1", ct).ConfigureAwait(false);
        return antwort.Status;
    }

    /// <summary>
    /// F-M835: die drei Töpfe, wie die Quelle sie in ihren Kopfzeilen nennt — mit dem billigsten Aufruf
    /// gelesen (<c>/subtitles/recent?limit=1</c>, derselbe Weg wie die Ampel). Damit weiß der Lauf VOR
    /// dem nächsten Aufruf, ob die Quelle pausieren muss; gewartet wird nur auf das Minutenfenster.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Status und die gelesenen Töpfe.</returns>
    public async Task<SubsourceQuota> CountersAsync(CancellationToken ct)
    {
        Raw antwort = await SendAsync("/subtitles/recent?limit=1", ct).ConfigureAwait(false);
        return new SubsourceQuota(
            antwort.Status,
            antwort.WindowSeconds,
            antwort.ResetUtc,
            antwort.HourRemaining,
            antwort.DayRemaining,
            antwort.HourLimit,
            antwort.DayLimit);
    }

    /// <summary>
    /// Der EINE Weg nach draußen: Kopfzeilen setzen, senden, die Fenster-Grenze aus den Kopfzeilen
    /// lesen und — bei einer 429, die KEIN aufgebrauchtes Tages-Kontingent ist — einmal aussitzen und
    /// wiederholen (F-M830).
    /// </summary>
    /// <param name="pfad">Pfad samt Abfrage, ab <c>/</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Status, Rumpf, Frist, Fenster und der Klartext der Quelle.</returns>
    private async Task<Raw> SendAsync(string pfad, CancellationToken ct)
    {
        Raw antwort = await AttemptAsync(pfad, ct).ConfigureAwait(false);

        for (int versuch = 0; versuch < WaitedRetries; versuch++)
        {
            // F-M835 (Betreiberansage 30.11.2026: „Im Tages oder stundenlimit geht subsource dann für
            // den lauf in pause. Minutenlimit aussitzen aber plus 2 plus 5 Sekunden jitter dann"): nur
            // das MINUTENFENSTER wird ausgesessen. Steht der Stunden- oder der Tages-Topf auf 0, gibt die
            // Quelle auf — kein Warten, kein Wiederholen; der Lauf nimmt sie für den Rest aus der Kette
            // (F-M829), und der nächste Anker holt sie wieder.
            if (antwort.Status != 429 || TageskontingentErschoepft(antwort.Body)
                || AntwortStehtAufNull(antwort) || !SubsourceBackoff.WirdAusgesessen(antwort.WindowSeconds))
            {
                break;
            }

            LastResetUtc = antwort.ResetUtc;
            await SubsourceBackoff.WaitAsync(
                "subsource", antwort.WindowSeconds, antwort.ResetUtc, _clock, _logger, null, ct)
                .ConfigureAwait(false);

            antwort = await AttemptAsync(pfad, ct).ConfigureAwait(false);
        }

        return antwort;
    }

    /// <summary>
    /// EIN Abruf ohne Wiederholung. Die Frist und das Fenster der Antwort werden mitgelesen, weil die
    /// Wartezeit der Sonderlocke aus ihnen kommt.
    /// </summary>
    /// <param name="pfad">Pfad samt Abfrage.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die Antwort.</returns>
    private async Task<Raw> AttemptAsync(string pfad, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + pfad);
        request.Headers.TryAddWithoutValidation(ApiKeyHeader, ApiKey);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        string adresse = BaseUrl + pfad;
        DebugTrace?.Invoke(SiteTrace.Call("GET", adresse));

        using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        byte[] body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        LastStatus = (int)response.StatusCode;

        int fenster = SubsourceBackoff.WindowOf(Header(response, "x-ratelimit-window"));
        DateTime? frist = ResetOf(Header(response, "x-ratelimit-reset"));

        DebugTrace?.Invoke(SiteTrace.Response(
            "GET", adresse, LastStatus,
            LastStatus == 200
                ? body.Length.ToString(CultureInfo.InvariantCulture) + " bytes"
                : null));

        // F-M835: die Quelle nennt alle drei Töpfe in derselben Antwort — Stunde und Tag werden
        // mitgelesen, damit der Lauf VOR dem nächsten Aufruf weiß, ob die Quelle pausieren muss.
        return new Raw(
            LastStatus,
            body,
            fenster,
            frist,
            ReasonOf(body),
            string.IsNullOrWhiteSpace(Header(response, "content-disposition"))
                ? null
                : FileNameOf(Header(response, "content-disposition")),
            Zahl(Header(response, "x-ratelimit-remaining-hour")),
            Zahl(Header(response, "x-ratelimit-remaining-day")),
            Zahl(Header(response, "x-ratelimit-limit-hour")),
            Zahl(Header(response, "x-ratelimit-limit-day")));
    }

    /// <summary>
    /// Nennt die Antwort ein aufgebrauchtes TAGES-KONTINGENT der Abrufe? Das ist die eine 429, auf die
    /// NICHT gewartet wird (F-M829): sie geht erst morgen wieder auf, und ein Warten von 30 bis 300
    /// Minuten (F-M830) endet in derselben Antwort.
    /// <para>
    /// Erkannt wird sie am Klartext der Antwort, weil die Schnittstelle dafür kein eigenes Feld und
    /// keine eigene Kopfzeile führt (gemessen an allen Antworten des 30.11.2026: es gibt nur die
    /// Anfrage-Fenster <c>x-ratelimit-*</c>). Ein aufgebrauchtes Abruf-Kontingent ließ sich NICHT
    /// herbeiführen, ohne den Tag zu verbrauchen — die Erkennung ist deshalb eine Lesart des Textes und
    /// keine Messung; sie ist bewusst eng („download" UND ein Wort für „aufgebraucht").
    /// </para>
    /// </summary>
    /// <param name="body">Der Rumpf der Antwort.</param>
    /// <returns>Wahr, wenn die Quelle ein aufgebrauchtes Abruf-Kontingent nennt.</returns>
    private static bool TageskontingentErschoepft(byte[] body)
    {
        if (body.Length == 0)
        {
            return false;
        }

        string text = Encoding.UTF8.GetString(body);
        if (text.IndexOf("download", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }

        return text.Contains("limit", StringComparison.OrdinalIgnoreCase)
            || text.Contains("quota", StringComparison.OrdinalIgnoreCase)
            || text.Contains("exceed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("reached", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Der Klartext einer Absage: die Quelle schreibt <c>{"error":…,"message":…}</c>. Ohne lesbaren
    /// Rumpf bleibt der erste Teil des Textes, gekürzt.
    /// </summary>
    /// <param name="body">Der Rumpf.</param>
    /// <returns>Der Grund, oder null.</returns>
    private static string? ReasonOf(byte[] body)
    {
        if (body.Length == 0)
        {
            return null;
        }

        string text = Encoding.UTF8.GetString(body);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(text);
            foreach (string feld in new[] { "message", "error" })
            {
                if (doc.RootElement.TryGetProperty(feld, out JsonElement wert)
                    && wert.ValueKind == JsonValueKind.String
                    && wert.GetString() is { Length: > 0 } satz)
                {
                    return satz;
                }
            }
        }
        catch (JsonException)
        {
            // Kein JSON (etwa eine HTML-Fehlerseite von Cloudflare) — der Text selbst ist die Auskunft.
        }

        string kurz = text.Trim();
        return kurz.Length == 0
            ? null
            : kurz.Length > 300 ? kurz[..300] : kurz;
    }

    /// <summary>Liest eine Kopfzeile der Antwort, oder null.</summary>
    /// <param name="response">Die Antwort.</param>
    /// <param name="name">Der Name der Kopfzeile.</param>
    /// <returns>Der Wert, oder null.</returns>
    private static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out IEnumerable<string>? werte)
            ? werte.FirstOrDefault()
            : null;

    /// <summary>
    /// Die Frist aus <c>x-ratelimit-reset</c> — gemessen im Format <c>2026-11-30T08:59:48.454Z</c>.
    /// </summary>
    /// <param name="wert">Der Wert der Kopfzeile, oder null.</param>
    /// <returns>Die Frist in UTC, oder null.</returns>
    /// <summary>
    /// F-M835: Steht der Stunden- oder der Tages-Topf dieser Antwort auf 0? Dann ist die Quelle für den
    /// Rest des Laufs in Pause — gewartet wird darauf nicht.
    /// </summary>
    /// <param name="antwort">Die Antwort samt gelesener Kopfzeilen.</param>
    /// <returns>Wahr, wenn Stunde oder Tag erschöpft sind.</returns>
    private static bool AntwortStehtAufNull(Raw antwort)
        => antwort.HourRemaining is 0 || antwort.DayRemaining is 0;

    /// <summary>
    /// Liest eine ganze Zahl aus einer Kopfzeile; alles Unlesbare ist <c>null</c> (keine Zahl).
    /// </summary>
    /// <param name="wert">Der Wert der Kopfzeile, oder null.</param>
    /// <returns>Die Zahl, oder null.</returns>
    private static int? Zahl(string? wert)
        => int.TryParse(wert, NumberStyles.Integer, CultureInfo.InvariantCulture, out int zahl) ? zahl : null;

    private static DateTime? ResetOf(string? wert)
        => DateTime.TryParse(
            wert,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out DateTime frist)
            ? frist
            : null;

    /// <summary>
    /// Der Dateiname aus <c>content-disposition</c> —
    /// <c>attachment; filename="dark-season-1_german_2242718-[SubSource].zip"</c> (gemessen).
    /// </summary>
    /// <param name="wert">Der Wert der Kopfzeile.</param>
    /// <returns>Der Name, oder null.</returns>
    private static string? FileNameOf(string? wert)
    {
        if (string.IsNullOrWhiteSpace(wert))
        {
            return null;
        }

        int start = wert.IndexOf('"', StringComparison.Ordinal);
        int ende = start < 0 ? -1 : wert.IndexOf('"', start + 1);
        return start >= 0 && ende > start ? wert[(start + 1)..ende] : null;
    }

    /// <summary>Eine Zahl aus einem JSON-Objekt; 0, wenn sie fehlt oder keine Zahl ist.</summary>
    /// <param name="objekt">Das Objekt.</param>
    /// <param name="name">Der Feldname.</param>
    /// <returns>Die Zahl.</returns>
    private static int Zahl(JsonElement objekt, string name)
        => objekt.TryGetProperty(name, out JsonElement wert) && wert.ValueKind == JsonValueKind.Number
            && wert.TryGetInt32(out int zahl)
            ? zahl
            : 0;

    /// <summary>Ein Text aus einem JSON-Objekt; null, wenn er fehlt.</summary>
    /// <param name="objekt">Das Objekt.</param>
    /// <param name="name">Der Feldname.</param>
    /// <returns>Der Text.</returns>
    private static string? Text(JsonElement objekt, string name)
        => objekt.TryGetProperty(name, out JsonElement wert) && wert.ValueKind == JsonValueKind.String
            ? wert.GetString()
            : null;

    /// <summary>
    /// Eine Bildrate aus einem JSON-Objekt. Die Quelle schreibt sie als Text und nennt „N/A", wenn sie
    /// keine weiß — beides ist 0, nicht geraten.
    /// </summary>
    /// <param name="objekt">Das Objekt.</param>
    /// <param name="name">Der Feldname.</param>
    /// <returns>Die Rate, oder 0.</returns>
    private static double Rate(JsonElement objekt, string name)
    {
        if (!objekt.TryGetProperty(name, out JsonElement wert))
        {
            return 0;
        }

        if (wert.ValueKind == JsonValueKind.Number && wert.TryGetDouble(out double zahl))
        {
            return zahl;
        }

        return wert.ValueKind == JsonValueKind.String
            && double.TryParse(wert.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double roh)
            ? roh
            : 0;
    }

    /// <summary>
    /// Ein Feld, das eine LISTE von Zeichenketten ist (<c>releaseInfo</c>), als Liste — leer, wenn es
    /// fehlt. Die Liste ist der einzige Ort, an dem die Seite eine Folge nennt.
    /// </summary>
    /// <param name="objekt">Das Objekt.</param>
    /// <param name="name">Der Feldname.</param>
    /// <returns>Die Zeichenketten in der Reihenfolge der Quelle.</returns>
    private static IReadOnlyList<string> Lesen(JsonElement objekt, string name)
    {
        if (!objekt.TryGetProperty(name, out JsonElement wert) || wert.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        var liste = new List<string>();
        foreach (JsonElement eintrag in wert.EnumerateArray())
        {
            if (eintrag.ValueKind == JsonValueKind.String && eintrag.GetString() is { Length: > 0 } satz)
            {
                liste.Add(satz);
            }
        }

        return liste;
    }

    /// <summary>Eine rohe Antwort: Status, Rumpf, Fenster, Frist, Klartext und der Name aus der Antwort.</summary>
    /// <param name="Status">Der HTTP-Status.</param>
    /// <param name="Body">Der Rumpf.</param>
    /// <param name="WindowSeconds">Das Fenster aus <c>x-ratelimit-window</c>.</param>
    /// <param name="ResetUtc">Die Frist aus <c>x-ratelimit-reset</c>.</param>
    /// <param name="Reason">Der Klartext der Quelle.</param>
    /// <param name="FileName">Der Name aus <c>content-disposition</c>.</param>
    /// <summary>
    /// F-M835: die zwei großen Töpfe einer Antwort, wie sie in den Kopfzeilen stehen
    /// (<c>x-ratelimit-remaining-hour</c>, <c>-day</c>); <c>null</c> heißt: die Antwort nannte keine Zahl.
    /// </summary>
    /// <param name="Status">Der HTTP-Status des Aufrufs, mit dem sie gelesen wurden.</param>
    /// <param name="WindowSeconds">Das Fenster der Antwort, in Sekunden.</param>
    /// <param name="ResetUtc">Die Frist aus <c>x-ratelimit-reset</c>, wenn die Antwort eine nannte.</param>
    /// <param name="HourRemaining">Der Rest im Stunden-Topf, oder null.</param>
    /// <param name="DayRemaining">Der Rest im Tages-Topf, oder null.</param>
    public sealed record SubsourceQuota(
        int Status, int WindowSeconds, DateTime? ResetUtc, int? HourRemaining, int? DayRemaining,
        int? HourLimit = null, int? DayLimit = null);

    private sealed record Raw(
        int Status, byte[] Body, int WindowSeconds, DateTime? ResetUtc, string? Reason, string? FileName,
        int? HourRemaining = null, int? DayRemaining = null,
        // F-M839: die GRENZEN der beiden großen Töpfe — ohne sie kann kein Balken stimmen. Gemessen
        // 30.11.2026: x-ratelimit-limit-hour = 1800, x-ratelimit-limit-day = 7200.
        int? HourLimit = null, int? DayLimit = null);
}

/// <summary>
/// Ein Titel der Suche — bei einer Serie EIN Eintrag JE STAFFEL (<c>season</c>).
/// </summary>
/// <param name="MovieId">Die Nummer des Titels bei der Seite (bei einer Serie die der Staffel).</param>
/// <param name="Title">Der Titel, wie die Seite ihn schreibt.</param>
/// <param name="Type">Die Art der Seite: <c>movie</c> oder <c>tvseries</c>.</param>
/// <param name="Season">Die Staffel (0, wenn der Eintrag keine nennt).</param>
/// <param name="ImdbId">Die IMDb-Kennung, wenn die Seite eine nennt.</param>
/// <param name="ReleaseYear">Das Jahr, wenn die Seite eines nennt.</param>
/// <param name="SubtitleCount">Die Zahl der Untertitel, die die Seite für den Eintrag nennt.</param>
public sealed record SubsourceTitle(
    int MovieId, string Title, string Type, int Season, string? ImdbId, int ReleaseYear, int SubtitleCount);

/// <summary>
/// EIN Eintrag der Untertitel-Liste. <see cref="ReleaseInfo"/> ist die Liste der Releasenamen — der
/// einzige Ort, an dem die Seite eine Folge nennt.
/// </summary>
/// <param name="SubtitleId">Die Kennung des Eintrags (der Griff des Abrufs).</param>
/// <param name="MovieId">Die Nummer des Titels, zu dem er gehört.</param>
/// <param name="Language">Der Name der Sprache, wie die Seite ihn führt.</param>
/// <param name="ReleaseInfo">Die Releasenamen in der Reihenfolge der Quelle.</param>
/// <param name="HearingImpaired">Wahr für die gehörlosenfreundliche Fassung.</param>
/// <param name="Files">Die Zahl der Dateien, die der Eintrag nennt (0 = keine Angabe; auch ein Pack
/// nennt hier gemessen oft <c>null</c>).</param>
/// <param name="Fps">Die Bildrate, die der Eintrag nennt (0 = keine Angabe).</param>
/// <param name="Downloads">Die Zahl der Abrufe, die der Eintrag nennt.</param>
public sealed record SubsourceEntry(
    int SubtitleId,
    int MovieId,
    string Language,
    IReadOnlyList<string> ReleaseInfo,
    bool HearingImpaired,
    int Files,
    double Fps,
    long Downloads);

/// <summary>Die Antwort einer Titelsuche.</summary>
/// <param name="Ok">Wahr, wenn die Quelle mit 2xx geantwortet hat.</param>
/// <param name="Status">Der HTTP-Status.</param>
/// <param name="Titles">Die Einträge.</param>
/// <param name="Reason">Der Klartext der Quelle, wenn etwas schiefging.</param>
public sealed record SubsourceLookup(bool Ok, int Status, IReadOnlyList<SubsourceTitle> Titles, string? Reason);

/// <summary>Die Antwort einer Seite der Untertitel-Liste.</summary>
/// <param name="Ok">Wahr, wenn die Quelle mit 2xx geantwortet hat.</param>
/// <param name="Status">Der HTTP-Status.</param>
/// <param name="Entries">Die Einträge dieser Seite.</param>
/// <param name="Pages">Die Zahl der Seiten, die die Antwort nennt.</param>
/// <param name="Reason">Der Klartext der Quelle, wenn etwas schiefging.</param>
public sealed record SubsourcePage(
    bool Ok, int Status, IReadOnlyList<SubsourceEntry> Entries, int Pages, string? Reason);

/// <summary>Die Antwort auf einen Abruf: das ZIP, sein Name aus der Antwort, Status und Grund.</summary>
/// <param name="Status">Der HTTP-Status.</param>
/// <param name="Bytes">Die Bytes des ZIP.</param>
/// <param name="FileName">Der Name aus <c>content-disposition</c>, wenn die Antwort einen nennt.</param>
/// <param name="Reason">Der Klartext der Quelle, wenn etwas schiefging.</param>
public sealed record SubsourceFile(int Status, byte[] Bytes, string? FileName, string? Reason)
{
    /// <summary>Gets a value indicating whether die Antwort verwertbare Bytes trägt.</summary>
    public bool Ok => Status is >= 200 and < 300 && Bytes.Length > 0;
}
