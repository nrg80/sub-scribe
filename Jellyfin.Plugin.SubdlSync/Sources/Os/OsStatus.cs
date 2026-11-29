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
    private const string _erlaubnisSatz = "this key may not send (uploads not enabled for this API consumer)";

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

        if (client.ApiKey.Length == 0)
        {
            uhr.Stop();
            return new SourceStatusAnswer(
                Key,
                new List<SourceStatusLight>
                {
                    new("os", "OpenSubtitles.com", SourceHealth.Warn, Configured: false,
                        Message: "no API key"),
                },
                LatencyMs: uhr.ElapsedMilliseconds);
        }

        SourceStatusLight licht;
        int limit = 0;
        int remaining = -1;
        DateTimeOffset? reset = null;
        try
        {
            OsAccount konto = await client.AccountAsync(ct).ConfigureAwait(false);
            if (konto.Ok)
            {
                limit = konto.Allowed;
                remaining = konto.Remaining;
                reset = konto.ResetUtc is { } frist ? new DateTimeOffset(frist, TimeSpan.Zero) : null;
                licht = new SourceStatusLight(
                    "os",
                    "OpenSubtitles.com",
                    remaining == 0 ? SourceHealth.Warn : SourceHealth.Good,
                    Configured: client.HasCredentials,
                    Message: remaining.ToString(CultureInfo.InvariantCulture) + " of "
                        + limit.ToString(CultureInfo.InvariantCulture) + " downloads left");
            }
            else
            {
                // Ein 401 der Anmeldung ist der schlechteste Fall, den diese Quelle kennt: dann geht
                // weder Abruf noch Abgabe. Alles andere ist „antwortet, aber eingeschränkt".
                bool anmeldung = konto.Status is 401 or 403;
                licht = new SourceStatusLight(
                    "os",
                    "OpenSubtitles.com",
                    anmeldung ? SourceHealth.Bad : SourceHealth.Warn,
                    Configured: client.HasCredentials,
                    Message: konto.Reason ?? "HTTP " + konto.Status.ToString(CultureInfo.InvariantCulture));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _context.Logger?.LogDebug("[Sub Scribe-Q] {Source} status: {Msg}", Key, ex.Message);
            licht = new SourceStatusLight("os", "OpenSubtitles.com", SourceHealth.Bad,
                Configured: client.HasCredentials, Message: ex.Message);
        }

        // F-M816: darf dieser Schlüssel abgeben? Die Frage steht nur an, wenn die Abgabe-Richtung dieser
        // Quelle eingeschaltet ist — sonst wäre die Sonde ein API-Aufruf ohne Adressaten. Sie wird eine
        // Stunde lang gemerkt: die Erlaubnis ändert sich nicht im Minutentakt, und die Ampel wird oft
        // gelesen.
        string? abgabe = await UploadNoteAsync(client, ct).ConfigureAwait(false);
        if (abgabe is not null)
        {
            licht = licht with { Message = licht.Message + " · " + abgabe };
        }

        uhr.Stop();
        return new SourceStatusAnswer(
            Key,
            new List<SourceStatusLight> { licht },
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

        try
        {
            OsAccount konto = await client.AccountAsync(ct).ConfigureAwait(false);
            if (!konto.Ok)
            {
                return new SourceQuotaAnswer(
                    SourceQuotaState.Unreadable,
                    Reason: konto.Reason ?? "HTTP " + konto.Status.ToString(CultureInfo.InvariantCulture));
            }

            return new SourceQuotaAnswer(
                konto.Remaining <= 0 ? SourceQuotaState.Spent : SourceQuotaState.Available,
                konto.Allowed,
                konto.Remaining,
                konto.ResetUtc is { } frist ? new DateTimeOffset(frist, TimeSpan.Zero) : null,
                // F-M811: der Tarif kommt aus derselben Selbstauskunft wie die Zahlen (`level`), bei
                // VIP-Konten mit dem Zusatz, der die 1.000 Abrufe erklärt.
                Plan: string.IsNullOrWhiteSpace(konto.Level) ? null : (konto.Vip ? konto.Level + " (VIP)" : konto.Level));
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
        // Betreiber-Anweisung 29.11.2026 („Ich will dass das wenn der Schlüssel nicht zum Upload taugt
        // das in der GUI an geeigneter Stelle angezeigt wird"): gefragt wird IMMER, nicht nur wenn die
        // Abgabe-Richtung gerade an ist — die Auskunft ist genau dann nützlich, wenn man den Schalter
        // EINSCHALTEN will. Die Sonde kostet einen Aufruf ohne Anmeldung und nichts vom Kontingent.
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

        return erlaubnis == OsUploadPermission.NotEnabled
            // Der Satz nennt den Schalter, damit die Ampel nicht wie ein Betriebsfehler klingt: der
            // Abruf ist gesund, nur senden darf dieser Schlüssel nicht.
            ? "this key may not send (uploads not enabled for this API consumer)"
            : null;
    }

    /// <summary>
    /// Der Client dieser Auskunft — mit dem gereichten HttpClient und dem Zugang aus der eigenen Datei.
    /// </summary>
    /// <returns>Der Client.</returns>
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
