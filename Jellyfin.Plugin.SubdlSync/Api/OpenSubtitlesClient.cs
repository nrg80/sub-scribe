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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// Der Client der vierten Quelle: OpenSubtitles.com, die REST-Schnittstelle
/// (<c>https://api.opensubtitles.com/api/v1</c>). Anders als tvsubtitles.net und moviesubtitles.org ist
/// das eine echte API mit JSON und nicht eine Webseite, die gelesen wird.
/// <para>
/// GEMESSEN am 29.11.2026, nicht aus der Dokumentation geraten: jede Anfrage trägt <c>Api-Key</c>,
/// <c>Accept: application/json</c> und einen <c>User-Agent</c> der Form „App vX.Y"; nach
/// <c>POST /login</c> zusätzlich <c>Authorization: Bearer &lt;jwt&gt;</c>. Das JWT gilt 24 Stunden; ein
/// 401 wird EINMAL mit einer neuen Anmeldung wiederholt.
/// </para>
/// <para>
/// DER WICHTIGSTE FALLSTRICK DIESER QUELLE: <c>data[].id</c> ist die SATZ-Kennung, nicht die
/// Download-Kennung. <c>POST /download</c> will <c>data[].attributes.files[0].file_id</c>. Mit der
/// Satz-Kennung kommt KEIN Fehler — HTTP 200, gültiges SRT, das Kontingent wird abgezogen, aber es ist
/// ein völlig fremder Untertitel (gemessen: „Sanford and Son", „Street Fighter", „Duck Soup" statt des
/// gesuchten Films). Deshalb nimmt <see cref="DownloadAsync"/> ausschließlich eine Datei-Kennung, und
/// der Suchtreffer trägt sie als eigenes Feld (<see cref="OsHit.FileId"/>).
/// </para>
/// <para>
/// DER ZWEITE FALLSTRICK: der <c>link</c> aus <c>POST /download</c> liegt auf
/// <c>www.opensubtitles.com</c> und antwortet auf einen Abruf OHNE User-Agent mit <c>403</c> (17 Bytes
/// Text). Mit demselben User-Agent wie die API kommen die SRT-Bytes (gemessen: 80.735 Bytes, deutscher
/// Text). <see cref="FetchAsync"/> setzt den Kopf deshalb ausdrücklich.
/// </para>
/// <para>
/// DIE SPRACHEN: <c>GET /infos/languages</c> existiert und führt 105 Kennzeichen mit genau zwei Feldern
/// (<c>language_code</c>, <c>language_name</c>) — gemessen. Es sind die Zweisteller der Seite
/// (<c>de</c>, <c>en</c>, <c>pt-pt</c>, <c>pt-br</c>, <c>zh-cn</c>). Die Umrechnung unser ISO-Kennzeichen
/// auf diese Codes steht in <see cref="Sources.Os.OsLanguages"/>; dieser Client bekommt sie fertig.
/// </para>
/// <para>
/// WO NACHZULESEN IST, WAS HIER STEHT. Jede Behauptung dieses Clients ist an einer der beiden Quellen
/// des Anbieters zu prüfen, nicht an diesem Kommentar: die Dokumentation liegt unter
/// <c>https://opensubtitles.stoplight.io/</c> (Einstieg, Anmeldung, Kontingent und je Route eine Seite
/// unter <c>…/docs/opensubtitles-api/</c>), und die maßgebliche Liste der Routen und Parameter ist die
/// OpenAPI-Datei des Projekts
/// (<c>https://stoplight.io/api/v1/projects/opensubtitles/opensubtitles-api/nodes/open_api.json</c>).
/// Gelesen am 29.11.2026. Was GEMESSEN ist und was DOKUMENTIERT ist, steht getrennt im Papier dieser
/// Quelle (<c>docs/OPENSUBTITLES.md</c>).
/// </para>
/// </summary>
public sealed class OpenSubtitlesClient
{
    /// <summary>Die Adresse der Schnittstelle, mit Versionspfad — so, wie sie jede Anfrage trägt.</summary>
    public const string BaseUrl = "https://api.opensubtitles.com/api/v1";

    /// <summary>
    /// Der User-Agent, den dieser Build sendet, wenn die Quelle keinen eigenen nennt.
    /// <para>
    /// F-M921 (Betreiber-Auftrag 06.12.2026: „Ja gerne", nachdem er gemessen hatte, dass hier eine
    /// veraltete Kennung steht): Die API verlangt die Form „App vX.Y" — der Wert war bis hierher der
    /// feste Text „SubScribe v0.1", die Schreibweise aus der Zeit vor der Umbenennung, ohne die
    /// LAUFENDE Version. Jede Release meldete sich damit als 0.1, genau wie es bei SubDL bis zum
    /// 10.10.2026 war (siehe <see cref="ScribeApiClient.DefaultUserAgent"/>). Jetzt nennt die Kennung
    /// Produkt und echte Assembly-Version; ein Versionssprung braucht keine zweite Zeile und kann
    /// nicht auseinanderlaufen. Die Form „Name vX.Y" bleibt erhalten — opensubtitles.com prüft sie.
    /// </para>
    /// </summary>
    public static string DefaultUserAgent { get; } =
        "Sub Scribe v" + (typeof(OpenSubtitlesClient).Assembly.GetName().Version?.ToString() ?? "0.0.0.0");

    /// <summary>F-M625: die Tagesgrenze eines normalen Kontos, wie die Quelle sie nennt (20).</summary>
    public const int FreeDownloadsPerDay = 20;

    /// <summary>F-M625: die Tagesgrenze eines VIP-Kontos, wie die Quelle sie nennt (1000).</summary>
    public const int VipDownloadsPerDay = 1000;

    /// <summary>Wie lange ein Anmelde-Token gilt — gemessen 24 Stunden; hier fünf Minuten Sicherheitsabstand.</summary>
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(24) - TimeSpan.FromMinutes(5);

    /// <summary>
    /// Die zuletzt gültigen Tokens JE KONTO, für die Dauer des Prozesses.
    /// <para>
    /// GEMESSEN am 29.11.2026: <c>/login</c> ist gedrosselt — zwei Anmeldungen kurz hintereinander
    /// ergeben <c>429</c>, während die Suche zwischen ihnen weiterläuft. Und die Selbstauskunft
    /// (<see cref="Sources.Os.OsStatus"/>) baut sich je Aufruf einen eigenen Client, die Engine ebenso:
    /// ohne diesen Speicher meldet sich das Plugin bei jedem Seitenaufruf neu an und läuft in die
    /// Drosselung. Der Schlüssel ist ein Hash über Verbraucher-Schlüssel und Kontonamen — kein Geheimnis
    /// steht im Speicher, nur das Token selbst, und das ist ein Sitzungswert.
    /// </para>
    /// </summary>
    private static readonly ConcurrentDictionary<string, (string Token, DateTimeOffset Until)> TokenCache =
        new(StringComparer.Ordinal);

    private readonly HttpClient _http;
    private readonly TimeProvider _clock;

    private string? _token;
    private DateTimeOffset _tokenUntil;

    /// <summary>
    /// Initializes a new instance of the <see cref="OpenSubtitlesClient"/> class.
    /// </summary>
    /// <param name="http">Der HttpClient des Laufs — gereicht, nie selbst gebaut (Grenzregel b).</param>
    /// <param name="clock">Der Zeitgeber des Laufs, für die Gültigkeit des Tokens.</param>
    public OpenSubtitlesClient(HttpClient http, TimeProvider? clock = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Gets or sets der Verbraucher-Schlüssel (<c>Api-Key</c>). Er kommt aus der Datei der Quelle.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Gets or sets der Kontoname der Anmeldung.</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Gets or sets das Kontopasswort der Anmeldung.</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>Gets or sets der User-Agent jeder Anfrage.</summary>
    public string UserAgent { get; set; } = DefaultUserAgent;

    /// <summary>Gets der Status der letzten Anfrage; 0, wenn keine Antwort kam.</summary>
    public int LastStatus { get; private set; }

    /// <summary>Gets a value indicating whether ein Token vorliegt (angemeldet oder anonym).</summary>
    public bool HasToken => !string.IsNullOrEmpty(_token) && _clock.GetUtcNow() < _tokenUntil;

    /// <summary>Gets a value indicating whether Zugangsdaten hinterlegt sind, mit denen eine Anmeldung ginge.</summary>
    public bool HasCredentials => Username.Length > 0 && Password.Length > 0;

    /// <summary>
    /// Meldet das Konto an und legt das Token ab. Ohne Zugangsdaten wird nichts gesendet — Suche und
    /// Abruf gehen auch anonym (dann 5 Abrufe am Tag je Verbraucher-Schlüssel statt 20).
    /// <para>
    /// Der Satz der Antwort bei falschen Zugangsdaten ist ein 401; das wird hier NICHT geworfen, sondern
    /// als <c>false</c> gemeldet — die Engine entscheidet, was sie daraus macht (AuthFailed).
    /// </para>
    /// </summary>
    /// <param name="force">Wahr, um ein vorhandenes Token zu verwerfen und neu anzumelden.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Wahr, wenn danach ein Token gilt.</returns>
    /// <summary>
    /// F-M814 (Betreiber-Frage 29.11.2026: „Haben wir debug für os eingeführt?"): derselbe Kanal, den
    /// die drei anderen Quellen führen — je Anfrage eine Zeile beim Absenden und eine mit dem Status.
    /// <para>
    /// WARUM ES IHN JETZT GIBT. OpenSubtitles schrieb bis hierher NICHTS: 0 Protokollaufrufe im Client
    /// und in der Engine, während <see cref="ScribeApiClient"/> 23 hat und die beiden Seiten-Clients über
    /// <see cref="SiteTrace"/> zwei Zeilen je Anfrage schreiben. Damit war „opensubtitles.com wurde
    /// gefragt" im Protokoll nicht belegbar — die Zeile „0 candidate(s)" sah genauso aus wie ein Lauf,
    /// in dem die Adresse überhaupt nicht angesprochen wurde; jede Untersuchung brauchte ein eigenes
    /// Testgerüst (osfetch, osprobe) statt eines Blicks ins Protokoll.
    /// </para>
    /// <para>
    /// Die Zeilen gehen durch <see cref="SiteTrace"/>, also ohne Abfrage-Zeichenkette: weder der
    /// API-Schlüssel noch das Kennwort noch ein Suchwort kann in eine Protokolldatei geraten. Die Stufe
    /// ist Debug (F-M24a) — im Normalbetrieb kostet der Kanal keine Zeile.
    /// </para>
    /// </summary>
    public event Action<string>? DebugTrace;

    private void TraceCall(string method, string url) => DebugTrace?.Invoke(SiteTrace.Call(method, url));

    private void TraceResponse(string method, string url, int status, string? detail = null)
        => DebugTrace?.Invoke(SiteTrace.Response(method, url, status, detail));

    /// <summary>
    /// Die Adresse für die Protokollzeile: <see cref="BaseUrl"/> samt Pfad. Übergeben wird bewusst die
    /// VOLLE Adresse und nicht der nackte Pfad — <see cref="SiteTrace.Short"/> soll Host und Pfad zeigen,
    /// und ein relativer Pfad wurde am 29.11.2026 als Datei gelesen (siehe <see cref="SiteTrace"/>).
    /// </summary>
    /// <param name="pfad">Der Pfad samt Abfrage, wie ihn die Anfrage trägt.</param>
    /// <returns>Die Adresse für die Zeile im Protokoll.</returns>
    private static string TraceUrl(string pfad) => BaseUrl + pfad;

    /// <summary>
    /// F-M816: darf dieser Verbraucherschlüssel überhaupt abgeben?
    /// <para>
    /// WARUM ES KEIN ANDERES MITTEL GIBT. <c>GET /infos/user</c> führt die Erlaubnis NICHT: gemessen am
    /// 29.11.2026 nennt es <c>allowed_downloads</c>, <c>allowed_translations</c>, <c>downloads_count</c>,
    /// <c>ext_installed</c>, <c>level</c>, <c>remaining_downloads</c>, <c>reset_time</c>,
    /// <c>reset_time_utc</c>, <c>user_id</c>, <c>username</c>, <c>vip</c> — und sonst nichts. Die Erlaubnis
    /// zeigt sich nur an der Abgabe-Route selbst, und sie prüft SIE VOR DEM INHALT: eine Anfrage mit
    /// <b>leerem Auftrag</b> bekommt <c>403 uploads_not_enabled</c>, wenn die Erlaubnis fehlt, und eine
    /// Feld-Absage (400/422), wenn sie vorhanden ist.
    /// </para>
    /// <para>
    /// Deshalb ist die Sonde der leere Auftrag: er kann nichts speichern, weil kein <c>subcontent</c> und
    /// kein <c>moviehash</c> mitgeht. Sie kostet einen API-Aufruf (Takt, F-M812) und KEIN Kontingent —
    /// Abrufe zählen, Anfragen nicht.
    /// </para>
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die Erlaubnis, wie die Route sie zeigt.</returns>
    public async Task<OsUploadPermission> CheckUploadPermissionAsync(CancellationToken ct)
    {
        if (ApiKey.Length == 0)
        {
            return OsUploadPermission.Unknown;
        }

        // KEINE Anmeldung nötig — gemessen am 29.11.2026: die Erlaubnis hängt am VERBRAUCHERSCHLÜSSEL,
        // nicht am Konto. Alle fünf Schlüssel antworten `403 uploads_not_enabled` auch ohne Merkzeichen,
        // und zwar bevor eine Anmeldung geprüft würde. Das spart einen Aufruf und die Anmeldegrenze
        // (1/s, 10/min, 30/h) — und es heißt: ein falsches Kontokennwort kann diese Auskunft nicht
        // verfälschen (zwei der fünf Konten antworten beim Anmelden 401, siehe F-M816).
        using HttpRequestMessage request = Message(HttpMethod.Post, "/subtitles/upload", "{}");
        // Der Zusatz „probe" steht im Nachtrag der ANTWORTZEILE, nicht im Pfad: ein Pfad mit Klammern
        // wird in der Kurzform prozent-kodiert (gemessen: `…/upload%20(probe,%20empty%20payload)`) und
        // liest sich dann wie eine kaputte Adresse. Zwei Zeilen je Anfrage bleiben es trotzdem (F-M24a).
        TraceCall("POST", TraceUrl("/subtitles/upload"));
        using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        LastStatus = (int)response.StatusCode;
        TraceResponse("POST", TraceUrl("/subtitles/upload"), LastStatus, "probe, empty payload");

        if (LastStatus == 403 && body.Contains("uploads_not_enabled", StringComparison.OrdinalIgnoreCase))
        {
            return OsUploadPermission.NotEnabled;
        }

        // Jede andere Absage ist eine Antwort auf den INHALT, nicht auf die Erlaubnis — also darf der
        // Schlüssel senden. Ein 200/201 gibt es für einen leeren Auftrag nicht; käme es, wäre es dieselbe
        // Auskunft.
        return LastStatus is 400 or 422 or 200 or 201
            ? OsUploadPermission.Granted
            : OsUploadPermission.Unknown;
    }

    /// <summary>Anmelden und das Merkzeichen holen.</summary>
    /// <param name="force">Auch dann neu anmelden, wenn ein gültiges Merkzeichen im Speicher liegt.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Wahr, wenn ein Merkzeichen vorliegt.</returns>
    public async Task<bool> SignInAsync(bool force, CancellationToken ct)
    {
        if (!HasCredentials)
        {
            return false;
        }

        if (!force && HasToken)
        {
            return true;
        }

        // Ein Token aus einem früheren Client dieses Prozesses gilt weiter: die Quelle drosselt
        // Anmeldungen, und die Selbstauskunft fragt bei jedem Seitenaufruf.
        string cacheSchluessel = CacheKey();
        if (!force && TokenCache.TryGetValue(cacheSchluessel, out (string Token, DateTimeOffset Until) gemerkt)
            && _clock.GetUtcNow() < gemerkt.Until)
        {
            _token = gemerkt.Token;
            _tokenUntil = gemerkt.Until;
            return true;
        }

        // KEINE SPERRE UM DIE ANMELDUNG: die Aufträge dieser Engine laufen nacheinander (und die
        // Selbstauskunft baut sich einen eigenen Client). Zwei Anmeldungen gleichzeitig würden eine
        // Anfrage mehr kosten und nichts kaputtmachen — eine Sperre wäre ein Zustand, der aufgeräumt
        // werden müsste, für einen Fall, den es hier nicht gibt.
        using HttpRequestMessage request = Message(
            HttpMethod.Post,
            "/login",
            JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["username"] = Username,
                ["password"] = Password,
            }));

        TraceCall("POST", TraceUrl("/login"));
        using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        LastStatus = (int)response.StatusCode;
        TraceResponse("POST", TraceUrl("/login"), LastStatus);

        if (!response.IsSuccessStatusCode)
        {
            _token = null;
            TokenCache.TryRemove(cacheSchluessel, out _);
            return false;
        }

        using JsonDocument doc = JsonDocument.Parse(body);
        _token = doc.RootElement.TryGetProperty("token", out JsonElement token)
            ? token.GetString()
            : null;
        _tokenUntil = _clock.GetUtcNow() + TokenLifetime;
        if (!string.IsNullOrEmpty(_token))
        {
            TokenCache[cacheSchluessel] = (_token!, _tokenUntil);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Der Schlüssel des Token-Speichers: ein SHA-256 über Verbraucher-Schlüssel und Kontonamen, gekürzt.
    /// Damit steht kein Geheimnis in einem Wörterbuch-Schlüssel, und zwei Konten mit demselben Schlüssel
    /// teilen sich kein Token.
    /// </summary>
    /// <returns>Der Schlüssel.</returns>
    private string CacheKey()
        => Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(ApiKey + "\n" + Username)))[..32];

    /// <summary>
    /// Sucht Untertitel. Genau EIN Schlüssel je Aufruf (<see cref="OsQuery.By"/>); die Reihenfolge, in
    /// der eine Engine mehrere Schlüssel versucht, entscheidet die Engine — hier steht nur der eine
    /// Abruf und seine Auswertung.
    /// <para>
    /// Gemessene Formen: <c>imdb_id=101414&amp;languages=de&amp;type=movie</c> (7 Treffer),
    /// <c>tmdb_id=862&amp;languages=de&amp;type=movie</c> (4), <c>query=Hook&amp;year=1991&amp;type=movie</c>
    /// (9), <c>parent_imdb_id=13875494&amp;season_number=1&amp;episode_number=1&amp;languages=de</c> (1) und
    /// <c>moviehash=&lt;16 hex&gt;</c> (1 Treffer für eine echte Datei). Eine Serien-IMDb allein ergibt 0.
    /// </para>
    /// </summary>
    /// <param name="query">Was gesucht wird.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die Treffer samt Status; ein Fehler steht im Grund, nicht in einer Ausnahme.</returns>
    public async Task<OsSearchPage> SearchAsync(OsQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        // F-M866: die Suche beginnt ohne Status — sonst erbte eine Suche ohne Anfrage den Status der
        // Anmeldung, und „0 Treffer" wäre von „keine Antwort" nicht zu unterscheiden.
        LastStatus = 0;

        var felder = new List<string>();
        switch (query.By)
        {
            case OsSearchBy.Imdb:
                felder.Add("imdb_id=" + Digits(query.Value));
                break;
            case OsSearchBy.ParentImdb:
                felder.Add("parent_imdb_id=" + Digits(query.Value));
                break;
            case OsSearchBy.Tmdb:
                felder.Add("tmdb_id=" + Digits(query.Value));
                break;
            case OsSearchBy.Name:
                felder.Add("query=" + Uri.EscapeDataString(query.Value.Trim()));
                break;
            case OsSearchBy.MovieHash:
                felder.Add("moviehash=" + Uri.EscapeDataString(query.Value.Trim()));
                break;
        }

        // type=episode/movie ist bei jeder Suche nach einem Titel sinnvoll; bei moviehash NICHT gesetzt,
        // weil die Quelle dort ohnehin nach Datei-Inhalt sucht (gemessen: ohne type 1 Treffer).
        if (query.By is not OsSearchBy.MovieHash)
        {
            felder.Add(query.Series ? "type=episode" : "type=movie");
        }

        if (query.Season is > 0)
        {
            felder.Add("season_number=" + query.Season.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (query.Episode is > 0)
        {
            felder.Add("episode_number=" + query.Episode.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (query.Year is > 0)
        {
            felder.Add("year=" + query.Year.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (query.Languages is { Count: > 0 })
        {
            felder.Add("languages=" + string.Join(",", query.Languages));
        }

        // ai_translated ist dokumentiert (include|exclude). Die Seite hat `include` als Vorgabe; die
        // Engine schickt ausdrücklich `exclude`, solange der Betreiber maschinenübersetzte Untertitel
        // nicht zulässt — sonst mischen sich Untertitel ein, die er bei SubDL abschaltet.
        if (query.AiTranslated is { Length: > 0 })
        {
            felder.Add("ai_translated=" + query.AiTranslated);
        }

        OsSearchPage antwort = await GetAsync(
            "/subtitles?" + string.Join("&", felder),
            body => ParseSearch(body),
            ct).ConfigureAwait(false);

        return antwort;
    }

    /// <summary>
    /// Löst eine Datei-Kennung in einen Download-Link ein. Das Kontingent wird HIER abgezogen (nicht beim
    /// Abruf des Links), und die Antwort nennt, was danach noch geht (<c>remaining</c>) und wann es
    /// zurückgesetzt wird (<c>reset_time_utc</c>, 00:00 UTC).
    /// </summary>
    /// <param name="fileId">Die Datei-Kennung aus <see cref="OsHit.FileId"/> — NICHT die Satz-Kennung.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Der Link und die Zahlen des Kontos, oder der Grund.</returns>
    public async Task<OsTicket> DownloadAsync(string fileId, CancellationToken ct)
        => await DownloadAsync(fileId, 0, 0, ct).ConfigureAwait(false);

    /// <summary>
    /// F-M809: derselbe Abruf mit Umrechnung. <paramref name="inFps"/> ist die Rate, in der der
    /// Untertitel vorliegt, <paramref name="outFps"/> die der Videodatei. Beide 0 = keine Umrechnung,
    /// dann geht die Nutzlast unveraendert raus.
    /// </summary>
    /// <param name="fileId">Die Datei-Kennung (NICHT die des Eintrags).</param>
    /// <param name="inFps">Bildrate des Untertitels (0 = unveraendert).</param>
    /// <param name="outFps">Bildrate der Videodatei (0 = unveraendert).</param>
    /// <param name="ct">Abbruch.</param>
    /// <returns>Der Abruf.</returns>
    public async Task<OsTicket> DownloadAsync(string fileId, double inFps, double outFps, CancellationToken ct)
    {
        if (Digits(fileId).Length == 0)
        {
            return new OsTicket(0, string.Empty, string.Empty, -1, null, "no usable file id (digits only)");
        }

        // Ohne Zugangsdaten bleibt der Abruf anonym (5 am Tag je Schlüssel); die Anmeldung ist keine
        // Voraussetzung für den Abruf, nur für das höhere Kontingent.
        await SignInAsync(force: false, ct).ConfigureAwait(false);

        var felder = new Dictionary<string, object>
        {
            ["file_id"] = long.TryParse(Digits(fileId), NumberStyles.Integer, CultureInfo.InvariantCulture, out long id)
                ? id
                : 0,
            ["sub_format"] = "srt",
        };

        // F-M809: die Umrechnung ist ein Feld des Abrufs. Sie geht nur raus, wenn BEIDE Raten bekannt
        // und verschieden sind — eine halbe Angabe waere ein Raten an der Schnittstelle.
        if (inFps > 0 && outFps > 0 && Math.Abs(inFps - outFps) > 0.001)
        {
            felder["in_fps"] = inFps;
            felder["out_fps"] = outFps;
        }

        string nutzlast = JsonSerializer.Serialize(felder);

        return await SendOnceAsync(
            HttpMethod.Post,
            "/download",
            nutzlast,
            body => ParseTicket(body),
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Holt die Bytes hinter einem Download-Link. Der User-Agent ist hier PFLICHT: ohne ihn antwortet
    /// <c>www.opensubtitles.com</c> mit 403 (gemessen), mit ihm mit den SRT-Bytes.
    /// </summary>
    /// <param name="link">Der Link aus <see cref="OsTicket.Link"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die Bytes; leer, wenn nichts kam.</returns>
    public async Task<byte[]> FetchAsync(string link, CancellationToken ct)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out Uri? adresse))
        {
            return Array.Empty<byte>();
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, adresse);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "*/*");

        TraceCall("GET", link);
        using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        LastStatus = (int)response.StatusCode;
        if (!response.IsSuccessStatusCode)
        {
            TraceResponse("GET", link, LastStatus);
            return Array.Empty<byte>();
        }

        // F-M968: eine fremde Antwort wird nur bis zur Grenze gelesen, nie ganz in den Speicher.
        byte[]? inhalt = await BodyLimit.ReadAsync(response, BodyLimit.SingleSubtitle, ct).ConfigureAwait(false);
        if (inhalt is null)
        {
            TraceResponse("GET", link, LastStatus, "response larger than " + BodyLimit.Describe(BodyLimit.SingleSubtitle));
            return Array.Empty<byte>();
        }

        TraceResponse("GET", link, LastStatus, inhalt.Length.ToString(CultureInfo.InvariantCulture) + " bytes");
        return inhalt;
    }

    /// <summary>
    /// Gibt einen Untertitel ab (<c>POST /subtitles/upload</c>, JSON).
    /// <para>
    /// DIE FORM IST GEMESSEN, ABER DIE ROUTE IST BETA UND NUTZLOS: sie antwortet 201, der Eintrag
    /// bekommt aber <c>feature_id: null</c>, ist über <c>uploader_id</c>/<c>subhash</c> nicht auffindbar
    /// und bringt KEINE Gutschrift. Wer hier später etwas aufbaut (Nachlauf, Zählung, „meine Uploads"),
    /// baut auf nichts. Der Aufruf ist trotzdem da, weil der Betreiber Parität mit den Upload-Skripten
    /// will.
    /// </para>
    /// <para>
    /// <c>subcontent</c> ist Base64 über das GZIP der ROHEN SRT-Bytes, <c>subhash</c> ist der MD5 über
    /// dieselben ROHEN Bytes (hex, klein) — nicht über das GZIP und nicht über den Base64-Text.
    /// </para>
    /// </summary>
    /// <param name="abgabe">Was abgegeben wird.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Der Ausgang mit dem Status der Quelle.</returns>
    public async Task<OsUploadResult> UploadAsync(OsUpload abgabe, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(abgabe);

        if (abgabe.Bytes.Length == 0)
        {
            return new OsUploadResult(false, 0, "no subtitle bytes");
        }

        if (!await SignInAsync(force: false, ct).ConfigureAwait(false))
        {
            // Ohne Anmeldung nimmt die Route nichts an — der Status der Anmeldung ist der Grund.
            return new OsUploadResult(true, LastStatus, "not signed in");
        }

        var felder = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["sublanguageid"] = abgabe.SubLanguageId,
            ["subcontent"] = Base64Gzip(abgabe.Bytes),
            ["subhash"] = Md5Hex(abgabe.Bytes),
            ["subfilename"] = abgabe.FileName,
            ["moviefilename"] = abgabe.MovieFileName ?? abgabe.FileName,
            ["moviehash"] = abgabe.MovieHash ?? string.Empty,
            ["moviebytesize"] = abgabe.MovieSize is { } groesse
                ? groesse.ToString(CultureInfo.InvariantCulture)
                : string.Empty,
        };

        if (!string.IsNullOrWhiteSpace(abgabe.ImdbId))
        {
            felder["imdb_id"] = Digits(abgabe.ImdbId);
        }

        if (abgabe.HearingImpaired)
        {
            felder["hearing_impaired"] = 1;
        }

        if (abgabe.ForeignPartsOnly)
        {
            felder["foreign_parts_only"] = 1;
        }

        if (abgabe.HighDefinition)
        {
            felder["high_definition"] = 1;
        }

        string nutzlast = JsonSerializer.Serialize(felder);
        return await SendOnceAsync(
            HttpMethod.Post,
            "/subtitles/upload",
            nutzlast,
            body => new OsUploadResult(true, LastStatus, Shorten(body)),
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// F-M818: fragt nur, ob die API überhaupt antwortet — ohne Konto, ohne Merkzeichen, ohne Kontingent.
    /// Betreiber-Anweisung 29.11.2026: „Für ost mussten wir eigentlich schauen ob die api erreichbar ist.
    /// Wenn username und PW für ost nicht benötigt werden, brauchen wir auch nur api key abfragen."
    /// <para>
    /// Gemessen am 29.11.2026: `GET /infos/user` antwortet ohne Merkzeichen `401 "No token in request"`,
    /// also tragen die Kontofelder die Zahlen. `GET /infos/formats` dagegen antwortet mit dem Schlüssel
    /// allein `200` und kostet nichts — genau die Auskunft „die API ist da".
    /// </para>
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Der HTTP-Status der kleinen Auskunft.</returns>
    public async Task<int> ReachAsync(CancellationToken ct)
    {
        if (ApiKey.Length == 0)
        {
            return 0;
        }

        _ = await GetAsync("/infos/formats", body => body, ct).ConfigureAwait(false);
        return LastStatus;
    }

    /// <summary>
    /// Liest das Konto: Tagesgrenze, was heute noch geht und wann zurückgesetzt wird
    /// (<c>GET /infos/user</c>; gemessen: <c>allowed_downloads</c> 20, <c>remaining_downloads</c>,
    /// <c>reset_time_utc</c>, <c>level</c> „Sub leecher", <c>vip</c>).
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die Zahlen des Kontos, oder der Grund.</returns>
    public async Task<OsAccount> AccountAsync(CancellationToken ct, bool freshSignIn = false)
    {
        // F-M828 (Betreiber-Anweisung 30.11.2026: „Login Ampel nicht cachen. Nicht für subdl nicht für
        // os."): die Ampel meldet sich WIRKLICH an. Bis hierher nahm sie das Merkzeichen aus dem
        // Prozess-Speicher (24 Stunden gültig) — ein geändertes Passwort blieb damit unsichtbar, und die
        // Ampel sagte „OK" zu einer Sitzung, die niemand mehr belegen konnte.
        if (!await SignInAsync(force: freshSignIn, ct).ConfigureAwait(false))
        {
            // Der Status der Anmeldung ist der Grund — „kein Zugang hinterlegt" und „die Quelle bremst"
            // sind zwei verschiedene Auskünfte, und der Betreiber soll sie unterscheiden können.
            return new OsAccount(LastStatus, 0, -1, null, string.Empty, false,
                HasCredentials ? "sign in failed (HTTP " + LastStatus.ToString(CultureInfo.InvariantCulture) + ")" : "no credentials");
        }

        return await GetAsync("/infos/user", ParseAccount, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Führt EINEN GET-Abruf aus und wertet den Rumpf aus. Ein 401 wiederholt den Abruf EINMAL mit einer
    /// neuen Anmeldung (das Token gilt 24 Stunden, eine laufende Sitzung kann es trotzdem verlieren).
    /// </summary>
    /// <typeparam name="T">Die Form der Antwort.</typeparam>
    /// <param name="pfad">Pfad samt Abfrage, ab <c>/</c>.</param>
    /// <param name="lesen">Der Leser des Rumpfes.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die gelesene Antwort oder der Grund.</returns>
    private async Task<T> GetAsync<T>(string pfad, Func<string, T> lesen, CancellationToken ct)
        => await SendOnceAsync(HttpMethod.Get, pfad, null, lesen, ct).ConfigureAwait(false);

    /// <summary>
    /// Der EINE Weg nach draußen: Kopfzeilen setzen, senden, 401 einmal wiederholen, Rumpf auswerten.
    /// </summary>
    /// <typeparam name="T">Die Form der Antwort.</typeparam>
    /// <param name="methode">GET oder POST.</param>
    /// <param name="pfad">Pfad samt Abfrage.</param>
    /// <param name="nutzlast">Der JSON-Rumpf, oder null bei GET.</param>
    /// <param name="lesen">Der Leser des Rumpfes.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die gelesene Antwort oder der Grund.</returns>
    private async Task<T> SendOnceAsync<T>(
        HttpMethod methode, string pfad, string? nutzlast, Func<string, T> lesen, CancellationToken ct)
    {
        for (int versuch = 0; versuch < 2; versuch++)
        {
            using HttpRequestMessage request = Message(methode, pfad, nutzlast);
            TraceCall(methode.Method, TraceUrl(pfad));
            using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            LastStatus = (int)response.StatusCode;
            TraceResponse(methode.Method, TraceUrl(pfad), LastStatus);

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && versuch == 0
                && HasCredentials)
            {
                // Ein abgelaufenes Token ist kein Nein der Quelle: einmal neu anmelden, dann noch einmal.
                await SignInAsync(force: true, ct).ConfigureAwait(false);
                continue;
            }

            return lesen(body);
        }

        return lesen("{}");
    }

    /// <summary>
    /// Baut eine Anfrage mit den drei Pflichtköpfen und — wenn ein Token gilt — der Anmeldung.
    /// </summary>
    /// <param name="methode">GET oder POST.</param>
    /// <param name="pfad">Pfad samt Abfrage, ab <c>/</c>.</param>
    /// <param name="nutzlast">Der JSON-Rumpf, oder null.</param>
    /// <returns>Die fertige Anfrage.</returns>
    private HttpRequestMessage Message(HttpMethod methode, string pfad, string? nutzlast)
    {
        var request = new HttpRequestMessage(methode, BaseUrl + pfad);
        request.Headers.TryAddWithoutValidation("Api-Key", ApiKey);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

        if (HasToken)
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _token);
        }

        if (nutzlast is not null)
        {
            request.Content = new StringContent(nutzlast, Encoding.UTF8, "application/json");
        }

        return request;
    }

    /// <summary>
    /// Liest die Suchantwort: <c>total_count</c> und je Eintrag die Satz-Kennung, die Datei-Kennung, die
    /// Sprache, den Releasenamen und die Felder, die der Ablauf zum Ranken braucht. Einträge OHNE Datei
    /// werden übergangen — sie sind nicht abrufbar, und ein Kandidat ohne Griff wäre eine Lüge.
    /// </summary>
    /// <param name="body">Der JSON-Rumpf.</param>
    /// <returns>Die Treffer.</returns>
    private OsSearchPage ParseSearch(string body)
    {
        int status = LastStatus;
        if (status is < 200 or >= 300)
        {
            return new OsSearchPage(status, Array.Empty<OsHit>(), 0, Reason(body), null);
        }

        var treffer = new List<OsHit>();
        int gesamt = 0;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("total_count", out JsonElement total) && total.ValueKind == JsonValueKind.Number)
            {
                gesamt = total.GetInt32();
            }

            if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            {
                return new OsSearchPage(status, treffer, gesamt, null, null);
            }

            foreach (JsonElement eintrag in data.EnumerateArray())
            {
                if (!eintrag.TryGetProperty("attributes", out JsonElement attr))
                {
                    continue;
                }

                string satzId = Text(eintrag, "id");
                if (!attr.TryGetProperty("files", out JsonElement dateien)
                    || dateien.ValueKind != JsonValueKind.Array
                    || dateien.GetArrayLength() == 0)
                {
                    continue;
                }

                JsonElement erste = dateien[0];
                string dateiId = erste.TryGetProperty("file_id", out JsonElement fid)
                                 && fid.ValueKind == JsonValueKind.Number
                    ? fid.GetInt64().ToString(CultureInfo.InvariantCulture)
                    : Text(erste, "file_id");
                if (dateiId.Length == 0)
                {
                    continue;
                }

                JsonElement details = attr.TryGetProperty("feature_details", out JsonElement fd)
                    ? fd
                    : default;

                treffer.Add(new OsHit(
                    SrtId: satzId,
                    FileId: dateiId,
                    Language: Text(attr, "language"),
                    Release: Text(attr, "release"),
                    FileName: Text(erste, "file_name"),
                    HearingImpaired: Flag(attr, "hearing_impaired"),
                    Fps: Number(attr, "fps"),
                    Downloads: (long)Number(attr, "download_count"),
                    Uploader: attr.TryGetProperty("uploader", out JsonElement up) ? Text(up, "name") : null,
                    Season: details.ValueKind == JsonValueKind.Object ? (int)Number(details, "season_number") : 0,
                    Episode: details.ValueKind == JsonValueKind.Object ? (int)Number(details, "episode_number") : 0,
                    FeatureTitle: details.ValueKind == JsonValueKind.Object ? Text(details, "title") : null,
                    FeatureYear: details.ValueKind == JsonValueKind.Object ? (int)Number(details, "year") : 0,
                    ParentImdbId: details.ValueKind == JsonValueKind.Object
                        ? Digits(Number(details, "parent_imdb_id").ToString(CultureInfo.InvariantCulture))
                        : string.Empty));
            }
        }
        catch (JsonException ex)
        {
            return new OsSearchPage(status, treffer, gesamt, "unreadable answer: " + ex.Message, null);
        }

        return new OsSearchPage(status, treffer, gesamt, null, null);
    }

    /// <summary>
    /// Liest den Download-Link samt Kontingent-Zahlen. <c>reset_time_utc</c> ist die Frist der Quelle und
    /// geht unverändert in die Antwort.
    /// </summary>
    /// <param name="body">Der JSON-Rumpf.</param>
    /// <returns>Der Link, oder der Grund.</returns>
    private OsTicket ParseTicket(string body)
    {
        int status = LastStatus;
        if (status is < 200 or >= 300)
        {
            return new OsTicket(status, string.Empty, string.Empty, -1, ResetOf(body), Reason(body));
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            return new OsTicket(
                status,
                Text(root, "link"),
                Text(root, "file_name"),
                (int)Number(root, "remaining"),
                ResetOf(body),
                null);
        }
        catch (JsonException ex)
        {
            return new OsTicket(status, string.Empty, string.Empty, -1, null, "unreadable answer: " + ex.Message);
        }
    }

    /// <summary>Liest die Kontozahlen; ohne lesbare Antwort bleibt <c>remaining</c> bei -1 („unbekannt").</summary>
    /// <param name="body">Der JSON-Rumpf.</param>
    /// <returns>Die Zahlen des Kontos.</returns>
    private OsAccount ParseAccount(string body)
    {
        int status = LastStatus;
        if (status is < 200 or >= 300)
        {
            return new OsAccount(status, 0, -1, null, string.Empty, false, Reason(body));
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement daten = doc.RootElement.TryGetProperty("data", out JsonElement d) ? d : default;
            return new OsAccount(
                status,
                (int)Number(daten, "allowed_downloads"),
                (int)Number(daten, "remaining_downloads"),
                ResetOf(body),
                Text(daten, "level"),
                daten.ValueKind == JsonValueKind.Object
                    && daten.TryGetProperty("vip", out JsonElement vip)
                    && vip.ValueKind == JsonValueKind.True,
                null);
        }
        catch (JsonException ex)
        {
            return new OsAccount(status, 0, -1, null, string.Empty, false, "unreadable answer: " + ex.Message);
        }
    }

    /// <summary>Die Frist der Quelle (<c>reset_time_utc</c>), oder null.</summary>
    /// <param name="body">Der JSON-Rumpf.</param>
    /// <returns>Die Frist in UTC, oder null.</returns>
    private static DateTime? ResetOf(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement wurzel = doc.RootElement;
            if (wurzel.TryGetProperty("reset_time_utc", out JsonElement direkt))
            {
                return ParseTime(direkt);
            }

            if (wurzel.TryGetProperty("data", out JsonElement daten))
            {
                return ParseTime(daten);
            }
        }
        catch (JsonException)
        {
            // Kein JSON — die Quelle schreibt ihre Frist im Klartext (gemessen 30.11.2026, 406 beim
            // anonymen Abruf): „You have downloaded your allowed 5 subtitles for 24h.Your quota will be
            // renewed in 20 hours and 27 minutes (2026-11-30 23:59:59 UTC) ts=1796009575". F-M821: ohne
            // diesen Fall blieb die Frist unbekannt, und das Recovery-Feuer landete auf dem Notanker.
            return ResetFromText(body);
        }

        return ResetFromText(body);

        // F-M821: ZWEI Formen, beide gemessen (406 beim anonymen Abruf, 30.11.2026):
        //   { "reset_time_utc": "2026-11-30T23:59:58.000Z", ... }   <- Zeichenkette an der Wurzel
        //   { "data": { "reset_time_utc": "..." } }                 <- dieselbe Zeichenkette eine Ebene tiefer
        // Bis hierher wurde der Wurzel-Fall als OBJEKT erwartet und deshalb verworfen: die Frist war da und
        // wurde nicht gelesen, das Feuer landete auf dem Notanker.
        static DateTime? ParseTime(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                return ParseOne(el.GetString());
            }

            if (el.ValueKind == JsonValueKind.Object
                && el.TryGetProperty("reset_time_utc", out JsonElement t)
                && t.ValueKind == JsonValueKind.String)
            {
                return ParseOne(t.GetString());
            }

            return null;
        }

        static DateTime? ParseOne(string? text)
            => DateTime.TryParse(text, CultureInfo.InvariantCulture,
                   DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime zeit)
                ? zeit
                : null;
    }

    /// <summary>
    /// F-M821: die Frist aus dem KLARTEXT einer Antwort. Zwei Formen, beide gemessen: die absolute
    /// (<c>(2026-11-30 23:59:59 UTC)</c>) und die relative (<c>renewed in 20 hours and 27 minutes</c>).
    /// Die absolute gilt, wenn beide dastehen.
    /// </summary>
    /// <param name="body">Der Rumpf.</param>
    /// <returns>Die Frist in UTC, oder null.</returns>
    private static DateTime? ResetFromText(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        System.Text.RegularExpressions.Match absolut = System.Text.RegularExpressions.Regex.Match(
            body,
            @"\((\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}) UTC\)",
            System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromMilliseconds(200));
        if (absolut.Success
            && DateTime.TryParse(absolut.Groups[1].Value, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime zeit))
        {
            return zeit;
        }

        System.Text.RegularExpressions.Match relativ = System.Text.RegularExpressions.Regex.Match(
            body,
            @"renewed in (\d+) hours?(?: and (\d+) minutes?)?",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(200));
        if (relativ.Success
            && int.TryParse(relativ.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int stunden))
        {
            int minuten = relativ.Groups[2].Success
                && int.TryParse(relativ.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int m)
                    ? m
                    : 0;
            return DateTime.UtcNow.AddHours(stunden).AddMinutes(minuten);
        }

        return null;
    }

    /// <summary>Der Klartext der Quelle (<c>message</c> oder die erste Meldung aus <c>errors</c>).</summary>
    /// <param name="body">Der JSON-Rumpf.</param>
    /// <returns>Der Grund, oder null.</returns>
    private static string? Reason(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement wurzel = doc.RootElement;
            if (wurzel.ValueKind != JsonValueKind.Object)
            {
                return Shorten(body);
            }

            if (wurzel.TryGetProperty("message", out JsonElement nachricht) && nachricht.ValueKind == JsonValueKind.String)
            {
                return nachricht.GetString();
            }

            if (wurzel.TryGetProperty("errors", out JsonElement fehler) && fehler.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement eintrag in fehler.EnumerateArray())
                {
                    if (eintrag.ValueKind == JsonValueKind.Object
                        && eintrag.TryGetProperty("message", out JsonElement text)
                        && text.ValueKind == JsonValueKind.String)
                    {
                        return text.GetString();
                    }

                    if (eintrag.ValueKind == JsonValueKind.String)
                    {
                        return eintrag.GetString();
                    }
                }
            }

            if (wurzel.TryGetProperty("error", out JsonElement kurz) && kurz.ValueKind == JsonValueKind.String)
            {
                return kurz.GetString();
            }
        }
        catch (JsonException)
        {
            return Shorten(body);
        }

        return null;
    }

    /// <summary>Ein Textfeld, oder leer — nie eine Ausnahme wegen eines fehlenden Feldes.</summary>
    /// <param name="el">Das Objekt.</param>
    /// <param name="name">Der Feldname.</param>
    /// <returns>Der Text, oder leer.</returns>
    private static string Text(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object
           && el.TryGetProperty(name, out JsonElement wert)
           && wert.ValueKind == JsonValueKind.String
            ? wert.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>Eine Zahl, oder 0 — auch wenn die Quelle sie als Zeichenkette schickt.</summary>
    /// <param name="el">Das Objekt.</param>
    /// <param name="name">Der Feldname.</param>
    /// <returns>Die Zahl, oder 0.</returns>
    private static double Number(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out JsonElement wert))
        {
            return 0;
        }

        return wert.ValueKind switch
        {
            JsonValueKind.Number => wert.GetDouble(),
            JsonValueKind.String => double.TryParse(
                wert.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double zahl) ? zahl : 0,
            _ => 0,
        };
    }

    /// <summary>Ein Wahrheitsfeld, oder falsch.</summary>
    /// <param name="el">Das Objekt.</param>
    /// <param name="name">Der Feldname.</param>
    /// <returns>Der Wert, oder falsch.</returns>
    private static bool Flag(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object
           && el.TryGetProperty(name, out JsonElement wert)
           && wert.ValueKind == JsonValueKind.True;

    /// <summary>Nur die Ziffern einer Kennung — die Quelle will die IMDb-Nummer ohne <c>tt</c>.</summary>
    /// <param name="value">Die Kennung, in beliebiger Schreibweise.</param>
    /// <returns>Die Ziffern, oder leer.</returns>
    private static string Digits(string? value)
        => value is null ? string.Empty : new string(value.Where(char.IsDigit).ToArray());

    /// <summary>Base64 über das GZIP der Bytes — die Form, die <c>subcontent</c> verlangt (gemessen).</summary>
    /// <param name="bytes">Die rohen SRT-Bytes.</param>
    /// <returns>Der Base64-Text.</returns>
    private static string Base64Gzip(byte[] bytes)
    {
        using var puffer = new MemoryStream();
        using (var gzip = new GZipStream(puffer, CompressionMode.Compress, leaveOpen: true))
        {
            gzip.Write(bytes, 0, bytes.Length);
        }

        return Convert.ToBase64String(puffer.ToArray());
    }

    /// <summary>MD5 über die ROHEN SRT-Bytes, hex und klein — so, wie <c>subhash</c> es verlangt.</summary>
    /// <param name="bytes">Die rohen SRT-Bytes.</param>
    /// <returns>32 Hex-Zeichen.</returns>
    private static string Md5Hex(byte[] bytes)
        => Convert.ToHexStringLower(MD5.HashData(bytes));

    /// <summary>Ein Rumpf als eine Zeile, höchstens 300 Zeichen — für den Grund einer Absage.</summary>
    /// <param name="body">Der Rumpf.</param>
    /// <returns>Der gekürzte Text.</returns>
    private static string Shorten(string body)
    {
        string text = (body ?? string.Empty).Replace('\n', ' ').Replace('\r', ' ').Trim();
        return text.Length <= 300 ? text : text[..300];
    }
}

/// <summary>Der Suchschlüssel eines Abrufs — genau EINER je Anfrage.</summary>
public enum OsSearchBy
{
    /// <summary>Die IMDb-Kennung des Titels (ohne <c>tt</c>); bei einer Serie die der FOLGE.</summary>
    Imdb,

    /// <summary>Die IMDb-Kennung der SERIE (<c>parent_imdb_id</c>) — nur mit Staffel und Folge sinnvoll.</summary>
    ParentImdb,

    /// <summary>Die TMDb-Nummer (gemessen: funktioniert).</summary>
    Tmdb,

    /// <summary>Der Name des Titels (<c>query</c>), wahlweise mit Jahr.</summary>
    Name,

    /// <summary>Der Inhalts-Hash der Videodatei (16 Hex-Zeichen, gemessen: funktioniert).</summary>
    MovieHash,
}

/// <summary>
/// Eine Suchanfrage an die Quelle. Die Engine baut sie, der Client sendet sie — ein Schlüssel je Aufruf,
/// damit im Code steht, welche Frage gestellt wird, statt dass vier Parameter gegeneinander antreten.
/// </summary>
/// <param name="By">Der Schlüssel.</param>
/// <param name="Value">Sein Wert.</param>
/// <param name="Series">Wahr für eine Folge (<c>type=episode</c>), falsch für einen Film.</param>
/// <param name="Season">Die Staffel, wenn die Suche sie braucht.</param>
/// <param name="Episode">Die Folge, wenn die Suche sie braucht.</param>
/// <param name="Year">Das Jahr (nur bei der Namenssuche gemessen).</param>
/// <param name="Languages">Die Sprachkennzeichen der SEITE (<c>de</c>, <c>en</c>); leer heißt „egal".</param>
public sealed record OsQuery(
    OsSearchBy By,
    string Value,
    bool Series = false,
    int? Season = null,
    int? Episode = null,
    int? Year = null,
    IReadOnlyList<string>? Languages = null)
{
    /// <summary>
    /// Gets die dokumentierte Suche-Einstellung <c>ai_translated</c> (<c>include</c>|<c>exclude</c>),
    /// leer heißt „nicht gesetzt". Die Seite hat <c>include</c> als Vorgabe; die Engine schickt
    /// ausdrücklich <c>exclude</c>, solange der Betreiber maschinenübersetzte Untertitel nicht zulässt.
    /// </summary>
    public string AiTranslated { get; init; } = string.Empty;
}

/// <summary>
/// Ein Treffer der Suche. <see cref="SrtId"/> ist die Kennung des SATZES (die der Bestand als Herkunft
/// führt), <see cref="FileId"/> die Kennung der DATEI — nur sie führt zum richtigen Download.
/// </summary>
/// <param name="SrtId">Die Satz-Kennung (<c>data[].id</c>).</param>
/// <param name="FileId">Die Datei-Kennung (<c>data[].attributes.files[0].file_id</c>).</param>
/// <param name="Language">Die Sprache der Seite (<c>de</c>).</param>
/// <param name="Release">Der Releasename, wie die Quelle ihn schreibt (kann leer oder unbrauchbar sein).</param>
/// <param name="FileName">Der Dateiname bei der Quelle.</param>
/// <param name="HearingImpaired">Wahr für die gehörlosenfreundliche Fassung.</param>
/// <param name="Fps">Die Bildrate, die der Eintrag nennt (0 = keine Angabe).</param>
/// <param name="Downloads">Die Zahl der Abrufe (Tie-Breaker).</param>
/// <param name="Uploader">Der Uploader, wenn die Quelle ihn nennt.</param>
/// <param name="Season">Die Staffel aus <c>feature_details</c> (0 = keine).</param>
/// <param name="Episode">Die Folge aus <c>feature_details</c> (0 = keine).</param>
/// <param name="FeatureTitle">Der Titel, den die Quelle zum Eintrag führt.</param>
/// <param name="FeatureYear">Das Jahr, das die Quelle zum Eintrag führt.</param>
/// <param name="ParentImdbId">
/// Die IMDb-Kennung der SERIE (<c>feature_details.parent_imdb_id</c>), wenn der Eintrag eine Folge ist —
/// ohne sie ist der Serienweg (<c>parent_imdb_id</c> + Staffel + Folge) nicht zu stellen.
/// </param>
public sealed record OsHit(
    string SrtId,
    string FileId,
    string Language,
    string Release,
    string FileName,
    bool HearingImpaired,
    double Fps,
    long Downloads,
    string? Uploader,
    int Season,
    int Episode,
    string? FeatureTitle,
    int? FeatureYear,
    string ParentImdbId = "");

/// <summary>Die Antwort einer Suche: Status, Treffer, Gesamtzahl und — wenn es schiefging — der Grund.</summary>
/// <param name="Status">Der HTTP-Status des Abrufs (0 = keine Antwort).</param>
/// <param name="Hits">Die Treffer in der Reihenfolge der Quelle.</param>
/// <param name="TotalCount">Die Gesamtzahl, die die Quelle nennt.</param>
/// <param name="Reason">Der Klartext der Quelle, oder null.</param>
/// <param name="ResetUtc">Die Frist der Quelle bei einer Bremse, oder null.</param>
public sealed record OsSearchPage(
    int Status, IReadOnlyList<OsHit> Hits, int TotalCount, string? Reason, DateTime? ResetUtc)
{
    /// <summary>Gets a value indicating whether der Abruf erfolgreich war.</summary>
    public bool Ok => Status is >= 200 and < 300;
}

/// <summary>
/// Der eingelöste Download: der Link, der Name der Datei und was vom Tageskontingent übrig ist.
/// </summary>
/// <param name="Status">Der HTTP-Status des Einlösens.</param>
/// <param name="Link">Die Adresse der Bytes, oder leer.</param>
/// <param name="FileName">Der Dateiname, den die Quelle für den Download nennt.</param>
/// <param name="Remaining">Was heute noch geht; -1, wenn die Quelle es nicht sagt.</param>
/// <param name="ResetUtc">Wann der Zähler zurückgesetzt wird, oder null.</param>
/// <param name="Reason">Der Klartext der Quelle, wenn sie einen mitgibt.</param>
public sealed record OsTicket(
    int Status, string Link, string FileName, int Remaining, DateTime? ResetUtc, string? Reason)
{
    /// <summary>Gets a value indicating whether ein Link vorliegt.</summary>
    public bool Ok => Status is >= 200 and < 300 && Link.Length > 0;
}

/// <summary>
/// Eine Abgabe an <c>POST /subtitles/upload</c>. <see cref="MovieHash"/> und <see cref="MovieSize"/>
/// beschreiben die VIDEODATEI (nicht den Untertitel); fehlen sie, bleibt die Zuordnung zum Film leer —
/// genau das ist der Zustand, den die Route heute ohnehin herstellt.
/// </summary>
/// <param name="Bytes">Die rohen SRT-Bytes.</param>
/// <param name="FileName">Der Dateiname des Untertitels (<c>subfilename</c>).</param>
/// <param name="SubLanguageId">Das DREI-buchstabige Sprachkennzeichen der Seite (<c>ger</c>, <c>eng</c>).</param>
/// <param name="MovieFileName">Der Name der Videodatei (<c>moviefilename</c>).</param>
/// <param name="ImdbId">Die IMDb-Kennung des Titels, mit oder ohne <c>tt</c>.</param>
/// <param name="MovieHash">Der OpenSubtitles-Hash der Videodatei (16 Hex), wenn bekannt.</param>
/// <param name="MovieSize">Die Größe der Videodatei in Bytes, wenn bekannt.</param>
/// <param name="HearingImpaired">Wahr für die gehörlosenfreundliche Fassung.</param>
/// <param name="ForeignPartsOnly">Wahr, wenn der Untertitel nur fremdsprachige Teile übersetzt.</param>
/// <param name="HighDefinition">Wahr, wenn die Vorlage HD ist.</param>
public sealed record OsUpload(
    byte[] Bytes,
    string FileName,
    string SubLanguageId,
    string MovieFileName,
    string? ImdbId,
    string? MovieHash,
    long? MovieSize,
    bool HearingImpaired,
    bool ForeignPartsOnly,
    bool HighDefinition);

/// <summary>Die Antwort einer Abgabe: ob gesendet wurde, der Status und der Klartext der Quelle.</summary>
/// <param name="Sent">Wahr, wenn die Anfrage hinausging.</param>
/// <param name="Status">Der HTTP-Status (0 = keine Antwort).</param>
/// <param name="Response">Der Klartext der Quelle, gekürzt.</param>
public sealed record OsUploadResult(bool Sent, int Status, string? Response);

/// <summary>F-M816: was die Abgabe-Route über die Erlaubnis dieses Verbraucherschlüssels sagt.</summary>
public enum OsUploadPermission
{
    /// <summary>Keine Auskunft — kein Schlüssel, keine Anmeldung oder eine Antwort, die nichts entscheidet.</summary>
    Unknown,

    /// <summary>Der Schlüssel darf senden (die Route hat den leeren Auftrag am Inhalt abgewiesen).</summary>
    Granted,

    /// <summary>Der Schlüssel darf nicht senden (<c>403 uploads_not_enabled</c>).</summary>
    NotEnabled,
}

/// <summary>Die Zahlen des Kontos, wie <c>GET /infos/user</c> sie nennt.</summary>
/// <param name="Status">Der HTTP-Status des Abrufs.</param>
/// <param name="Allowed">Die Tagesgrenze der Abrufe (0 = unbekannt).</param>
/// <param name="Remaining">Was heute noch geht (-1 = unbekannt).</param>
/// <param name="ResetUtc">Wann der Zähler zurückgesetzt wird, oder null.</param>
/// <param name="Level">Die Stufe des Kontos, wie die Quelle sie schreibt.</param>
/// <param name="Vip">Wahr für ein VIP-Konto (1000 Abrufe am Tag statt 20).</param>
/// <param name="Reason">Der Klartext der Quelle, wenn sie einen mitgibt.</param>
public sealed record OsAccount(
    int Status, int Allowed, int Remaining, DateTime? ResetUtc, string Level, bool Vip, string? Reason)
{
    /// <summary>Gets a value indicating whether die Zahlen gelesen werden konnten.</summary>
    public bool Ok => Status is >= 200 and < 300 && Reason is null;
}
