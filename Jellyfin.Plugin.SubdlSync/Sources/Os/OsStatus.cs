// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it under
// the terms of the GNU General Public License as published by the Free Software
// Foundation, either version 3 of the License, or (at your option) any later
// version.
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Os;

/// <summary>
/// F-M730: die Selbstauskunft dieser Quelle. Sie ist die einzige der vier, die ein KONTO führt und ihr
/// Kontingent selbst nennt — deshalb beantwortet sie beide Fragen des Vertrags: „stehe ich da" und „wie
/// viel geht heute noch".
/// <para>
/// Gelesen wird <c>GET /infos/user</c> (gemessen: <c>allowed_downloads</c>, <c>remaining_downloads</c>,
/// <c>reset_time_utc</c>, <c>level</c>, <c>vip</c>). Ohne Zugangsdaten gibt es nichts zu lesen — dann ist
/// die Ampel gelb mit dem Grund, nicht rot: die Quelle ist erreichbar, das Konto nur nicht eingerichtet.
/// </para>
/// </summary>
public sealed class OsStatus : ISourceStatus
{
    /// <summary>F-M816: die zuletzt erfragte Abgabe-Erlaubnis und wann sie erfragt wurde (Sekunden).</summary>
    private static OsUploadPermission _erlaubnisWert = OsUploadPermission.Unknown;

    /// <summary>F-M816: Zeitpunkt der letzten Sonde, in Sekunden seit der Epoche.</summary>
    private static long _erlaubnisZeit;

    /// <summary>F-M816: der Satz, der in der Ampel steht, wenn die Erlaubnis fehlt.</summary>
    private const string _erlaubnisSatz = "API key not allowed for upload";

    private readonly SourceEngineContext _context;
    private readonly SourceSettings _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="OsStatus"/> class.
    /// </summary>
    /// <param name="context">Was das Plugin reicht (HttpClient, Logger, Zeitgeber).</param>
    /// <param name="settings">Die Einstellungen dieser Quelle (Zugang und Schalter).</param>
    public OsStatus(SourceEngineContext context, SourceSettings? settings = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _settings = settings ?? SourceSettings.Empty(OsEngine.SourceKey, OsEngine.Declared);
    }

    /// <inheritdoc />
    public string Key => OsEngine.SourceKey;

    /// <inheritdoc />
    public string Name => "OpenSubtitles.com";

    /// <inheritdoc />
    public async Task<SourceStatusAnswer> StatusAsync(CancellationToken ct)
    {
        var uhr = Stopwatch.StartNew();
        OpenSubtitlesClient client = Client();
        var lichter = new List<SourceStatusLight>(2);

        // F-M820 (Betreiber-Anweisung 29.11.2026: „Und die ampel bitte wie subdl in opensubtitles.com API
        // und Login"): zwei Zeilen wie bei subdl.com — Adresse und Anmeldung sind zwei Auskünfte. Die
        // Adresse antwortet dem Schlüssel allein (`/infos/formats`), die Anmeldung braucht die
        // Kontofelder (`/infos/user` und `/login`).
        if (client.ApiKey.Length == 0)
        {
            lichter.Add(new SourceStatusLight(ApiLightKey, ApiLightLabel, SourceHealth.Warn,
                Configured: false, Message: "no API key configured"));
        }
        else
        {
            int erreichbar;
            try
            {
                erreichbar = await client.ReachAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _context.Logger?.LogDebug("[Sub Scribe-Q] {Source} status: {Msg}", Key, ex.Message);
                erreichbar = 0;
            }

            lichter.Add(new SourceStatusLight(
                ApiLightKey,
                ApiLightLabel,
                erreichbar is >= 200 and < 300 ? SourceHealth.Good : SourceHealth.Bad,
                Configured: true,
                Message: erreichbar is >= 200 and < 300
                    ? "reachable"
                    : erreichbar == 0
                        ? "not reachable"
                        : "HTTP " + erreichbar.ToString(CultureInfo.InvariantCulture)));
        }

        int limit = 0;
        int remaining = -1;
        DateTimeOffset? reset = null;

        // Die Anmeldung: ohne Konto bleibt sie grün und nennt den Preis dafür (Betreiber-Anweisung
        // 29.11.2026: „No key, 5 free downloads daily"). Mit Konto wird wirklich angemeldet — dieselbe
        // Frage, die der Abruf stellt.
        if (!HatKonto)
        {
            lichter.Add(new SourceStatusLight(LoginLightKey, LoginLightLabel, SourceHealth.Good,
                Configured: false, Message: "No key, 5 free downloads daily"));
        }
        else
        {
            try
            {
                // F-M828: keine gemerkte Sitzung — jede Prüfung ist eine Anmeldung.
                OsAccount konto = await client.AccountAsync(ct, freshSignIn: true).ConfigureAwait(false);
                if (konto.Ok)
                {
                    limit = konto.Allowed;
                    remaining = konto.Remaining;
                    reset = konto.ResetUtc is { } frist ? new DateTimeOffset(frist, TimeSpan.Zero) : null;
                    lichter.Add(new SourceStatusLight(LoginLightKey, LoginLightLabel, SourceHealth.Good,
                        Configured: true, Message: "OK"));
                }
                else
                {
                    lichter.Add(new SourceStatusLight(LoginLightKey, LoginLightLabel,
                        konto.Status is 401 or 403 ? SourceHealth.Bad : SourceHealth.Warn,
                        Configured: true,
                        Message: konto.Reason ?? "HTTP " + konto.Status.ToString(CultureInfo.InvariantCulture)));
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _context.Logger?.LogDebug("[Sub Scribe-Q] {Source} status: {Msg}", Key, ex.Message);
                lichter.Add(new SourceStatusLight(LoginLightKey, LoginLightLabel, SourceHealth.Bad,
                    Configured: true, Message: ex.Message));
            }
        }

        // F-M816: darf dieser Schlüssel abgeben? Der Satz steht an der API-Zeile (sie ist der Ort für den
        // Zustand des Schlüssels), und nur wenn die Abgabe-Richtung dieser Quelle eingeschaltet ist.
        string? abgabe = await UploadNoteAsync(client, ct).ConfigureAwait(false);
        if (abgabe is not null)
        {
            int stelle = lichter.FindIndex(l => string.Equals(l.Key, ApiLightKey, StringComparison.Ordinal));
            if (stelle >= 0)
            {
                lichter[stelle] = lichter[stelle] with { Message = lichter[stelle].Message + " · " + abgabe };
            }
        }

        uhr.Stop();
        return new SourceStatusAnswer(
            Key,
            lichter,
            DownloadLimit: limit,
            DownloadRemaining: remaining,
            ResetAtUtc: reset,
            LatencyMs: uhr.ElapsedMilliseconds);
    }

    /// <inheritdoc />
    public async Task<SourceQuotaAnswer> QuotaAsync(bool forDownload, CancellationToken ct)
    {
        if (!forDownload)
        {
            // Suche und Abgabe zählt diese Quelle nicht — das ist keine Unlesbarkeit, sondern eine
            // Auskunft: es gibt dort kein Kontingent, das den Lauf bremsen könnte.
            await Task.CompletedTask.ConfigureAwait(false);
            return new SourceQuotaAnswer(
                SourceQuotaState.Unreadable, Reason: "searches and uploads are not counted");
        }

        OpenSubtitlesClient client = Client();
        if (client.ApiKey.Length == 0)
        {
            return new SourceQuotaAnswer(SourceQuotaState.Unreadable, Reason: "no API key");
        }

        // F-M818: der Zähler hängt am Konto (`/infos/user` verlangt ein Merkzeichen, gemessen). Ohne Konto
        // gibt es also nichts zu zählen — und keine Zeile: „keine Zahl" ist eine Auskunft, keine Null
        // (F-M733). Der Abruf selbst läuft dann anonym (5 je 24 Stunden statt 20 je Tag, gemessen).
        if (!HatKonto)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            return new SourceQuotaAnswer(SourceQuotaState.Unreadable, Reason: "no account: nothing to count");
        }

        try
        {
            OsAccount konto = await client.AccountAsync(ct).ConfigureAwait(false);
            if (!konto.Ok)
            {
                // F-M839: das Konto führt ein Kontingent, nur lesen lässt es sich gerade nicht — die
                // Zeile bleibt deshalb stehen und nennt den Grund, statt mit dem Balken zu verschwinden.
                return new SourceQuotaAnswer(
                    SourceQuotaState.Unreadable,
                    Reason: konto.Reason ?? "HTTP " + konto.Status.ToString(CultureInfo.InvariantCulture))
                {
                    KeepsQuota = true,
                };
            }

            return new SourceQuotaAnswer(
                konto.Remaining <= 0 ? SourceQuotaState.Spent : SourceQuotaState.Available,
                konto.Allowed,
                konto.Remaining,
                konto.ResetUtc is { } frist ? new DateTimeOffset(frist, TimeSpan.Zero) : null,
                // F-M811: der Tarif kommt aus derselben Selbstauskunft wie die Zahlen (`level`), bei
                // VIP-Konten mit dem Zusatz, der die 1.000 Abrufe erklärt.
                Plan: string.IsNullOrWhiteSpace(konto.Level) ? null : (konto.Vip ? konto.Level + " (VIP)" : konto.Level))
            {
                KeepsQuota = true,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new SourceQuotaAnswer(SourceQuotaState.Unreadable, Reason: ex.Message);
        }
    }

    /// <summary>
    /// F-M816: der Zusatz zur Ampel, wenn der Verbraucherschlüssel nicht abgeben darf — <c>null</c>, wenn
    /// die Frage nicht ansteht (Abgabe-Richtung aus) oder die Erlaubnis da ist.
    /// <para>
    /// Der Befund gehört in die Ampel und nicht nur ins Protokoll: „Abgabe an" steht in der Karte, und
    /// wenn der Schlüssel sie nicht darf, merkt das sonst erst der Lauf — nach einem Suchaufwand, mit
    /// einer Absage im Bericht. Hier steht es vorher da, in einem Satz.
    /// </para>
    /// </summary>
    /// <param name="client">Der Client dieser Auskunft.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Der Zusatz, oder null.</returns>
    private async Task<string?> UploadNoteAsync(OpenSubtitlesClient client, CancellationToken ct)
    {
        // Betreiber-Korrektur 29.11.2026: „und nur wenn upload für subdl eingeschaltet" — gefragt wird
        // nur, wenn die Abgabe-Richtung DIESER Quelle an ist. Sonst wäre die Sonde ein API-Aufruf ohne
        // Adressaten.
        if (!_settings.Switch(SourceSwitches.UploadField))
        {
            return null;
        }

        long jetzt = _context.Clock.GetUtcNow().ToUnixTimeSeconds();
        if (_erlaubnisWert == OsUploadPermission.NotEnabled && jetzt - _erlaubnisZeit < 3600)
        {
            return _erlaubnisSatz;
        }

        if (_erlaubnisWert == OsUploadPermission.Granted && jetzt - _erlaubnisZeit < 3600)
        {
            return null;
        }

        OsUploadPermission erlaubnis = await client.CheckUploadPermissionAsync(ct).ConfigureAwait(false);
        _erlaubnisWert = erlaubnis;
        _erlaubnisZeit = jetzt;

        // Betreiber-Anweisung 29.11.2026: „API key not allowed for upload" — kurz, und genau das, was die
        // Quelle sagt. Kein Satz über den Schalter, keine Erklärung an der Ampel.
        return erlaubnis == OsUploadPermission.NotEnabled ? _erlaubnisSatz : null;
    }

    /// <summary>
    /// Der Client dieser Auskunft — mit dem gereichten HttpClient und dem Zugang aus der eigenen Datei.
    /// </summary>
    /// <returns>Der Client.</returns>
    /// <summary>
    /// Gets a value indicating whether die Kontofelder gesetzt sind. F-M818: Nur dann gibt es Zahlen
    /// (`/infos/user` verlangt ein Merkzeichen) — der Schlüssel allein trägt Suche und Abruf, aber keinen
    /// Zähler.
    /// </summary>
    // F-M820: die zwei Zeilen der Ampel, benannt wie bei subdl.com (Adresse und Anmeldung).
    private const string ApiLightKey = "os";
    private const string ApiLightLabel = "OpenSubtitles.com API";
    private const string LoginLightKey = "osLogin";
    private const string LoginLightLabel = "OpenSubtitles.com Login";

    private bool HatKonto
        => _settings.Text(OsEngine.FieldAccount).Length > 0 && _settings.Secret(OsEngine.FieldPassword).Length > 0;

    private OpenSubtitlesClient Client()
    {
        var client = new OpenSubtitlesClient(_context.Http, _context.Clock)
        {
            ApiKey = _settings.Secret(OsEngine.FieldApiKey),
            Username = _settings.Text(OsEngine.FieldAccount),
            Password = _settings.Secret(OsEngine.FieldPassword),
        };

        // F-M816: Der Kanal hängt auch hier dran. Gemessen am 29.11.2026: die Selbstauskunft baute ihren
        // Client ohne Abonnement, also schrieb die Sonde ins Leere (0 Trace-Zeilen) — dieselbe Lücke, die
        // F-M814 für die Engine geschlossen hat, nur eine Ebene tiefer. Ohne diese Zeile ist die Frage
        // „hast du gefragt?" für Ampel und Kontingent nicht zu beantworten.
        if (_context.Trace is not null)
        {
            client.DebugTrace += _context.Trace;
        }

        return client;
    }
}
