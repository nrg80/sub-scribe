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
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Subsource;

/// <summary>
/// F-M730: die Selbstauskunft dieser Quelle — EIN Licht, weil sie ein Konto nur über ihren Schlüssel
/// führt und ihr Kontingent NICHT nennt (die Schnittstelle hat keinen Konto-Endpunkt; gemessen
/// 30.11.2026: <c>/user</c>, <c>/account</c> und <c>/me</c> antworten 404).
/// <para>
/// DIE FRAGE IST EINE ANFRAGE: <c>GET /subtitles/recent?limit=1</c> mit dem Schlüssel (gemessen: 200 mit
/// gültigem, 401 mit falschem). Sie wird bei JEDEM Aufruf gestellt und NICHTS wird gemerkt (F-M828) —
/// ein gemerktes „grün" wäre eine Auskunft über gestern.
/// </para>
/// <para>
/// OHNE SCHLÜSSEL ist die Ampel GELB und nicht rot: die Adresse ist erreichbar, nur eingerichtet ist
/// nichts — und der Satz sagt genau das („No key").
/// </para>
/// </summary>
public sealed class SubsourceStatus : ISourceStatus
{
    /// <summary>Der Satz, der auf der Karte steht, wenn kein Schlüssel hinterlegt ist.</summary>
    public const string NoKeyMessage = "No key";

    /// <summary>Woran die Statusseite die Kachel hängt — derselbe Wert wie der Quellenschlüssel.</summary>
    private const string LightKey = SubsourceEngine.SourceKey;

    /// <summary>Die Beschriftung der Kachel.</summary>
    private const string LightLabel = "subsource.net API";

    private readonly SourceEngineContext _context;
    private readonly SourceSettings _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="SubsourceStatus"/> class.
    /// </summary>
    /// <param name="context">Was das Plugin reicht (HttpClient, Logger, Zeitgeber).</param>
    /// <param name="settings">Die Einstellungen dieser Quelle (der Schlüssel).</param>
    public SubsourceStatus(SourceEngineContext context, SourceSettings? settings = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _settings = settings ?? SourceSettings.Empty(SubsourceEngine.SourceKey, SubsourceEngine.Declared);
    }

    /// <inheritdoc />
    public string Key => SubsourceEngine.SourceKey;

    /// <inheritdoc />
    public string Name => LightLabel;

    /// <inheritdoc />
    public async Task<SourceStatusAnswer> StatusAsync(CancellationToken ct)
    {
        var uhr = Stopwatch.StartNew();
        SourceStatusLight licht;

        string schluessel = _settings.Secret(SubsourceEngine.FieldApiKey);
        if (schluessel.Length == 0)
        {
            licht = new SourceStatusLight(LightKey, LightLabel, SourceHealth.Warn,
                Configured: false, Message: NoKeyMessage);
        }
        else
        {
            int status;
            try
            {
                SubsourceClient client = Client(schluessel);
                status = await client.ProbeAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _context.Logger?.LogDebug("[Sub Scribe-Q] {Source} status: {Msg}", Key, ex.Message);
                status = 0;
            }

            licht = new SourceStatusLight(
                LightKey,
                LightLabel,
                status is >= 200 and < 300 ? SourceHealth.Good : SourceHealth.Bad,
                Configured: true,
                Message: status is >= 200 and < 300
                    ? "reachable"
                    : status == 401
                        ? "sign in failed (HTTP 401)"
                        : status == 0
                            ? "not reachable"
                            : "HTTP " + status.ToString(CultureInfo.InvariantCulture));
        }

        uhr.Stop();
        return new SourceStatusAnswer(
            Key,
            new List<SourceStatusLight> { licht },
            LatencyMs: uhr.ElapsedMilliseconds);
    }

    /// <inheritdoc />
    public async Task<SourceQuotaAnswer> QuotaAsync(bool forDownload, CancellationToken ct)
    {
        // F-M835 (Betreiberansage 30.11.2026): die Quelle nennt ihre Töpfe sehr wohl — in jeder Antwort
        // stehen x-ratelimit-remaining-hour und -day (gemessen: 1798/1800 und 6730/7200). Stunde oder Tag
        // auf 0 heißt: die Quelle pausiert für den Rest des Laufs, statt zu warten. Das Minutenfenster
        // zählt hier NICHT als erschöpft — es wird ausgesessen (plus 2 bis 5 Sekunden Jitter).
        // Die Zähler gelten global für alle Endpunkte (Betreiberregel), also ist die Richtung egal.
        _ = forDownload;
        string schluessel = _settings.Secret(SubsourceEngine.FieldApiKey);
        if (schluessel.Length == 0)
        {
            return new SourceQuotaAnswer(SourceQuotaState.Unreadable, Reason: "no API key stored");
        }

        SubsourceClient.SubsourceQuota topf = await Client(schluessel).CountersAsync(ct).ConfigureAwait(false);

        if (topf.Status is < 200 or >= 300)
        {
            // Ohne lesbare Antwort keine Zahl — das ist eine Auskunft, keine Null (F-M733).
            return new SourceQuotaAnswer(
                SourceQuotaState.Unreadable,
                Reason: "counters not readable (HTTP " + topf.Status.ToString(CultureInfo.InvariantCulture) + ")");
        }

        if (topf.HourRemaining is null && topf.DayRemaining is null)
        {
            return new SourceQuotaAnswer(
                SourceQuotaState.Unreadable,
                Reason: "subsource.net named no hour or day counter in this answer");
        }

        DateTimeOffset? fristOffset = topf.ResetUtc is { } fristUtc ? new DateTimeOffset(fristUtc, TimeSpan.Zero) : null;

        if (topf.HourRemaining is 0 && topf.DayRemaining is not 0)
        {
            // F-M835 (Betreiberansage 30.11.2026): „bei Stundenlimit auch Recovery fire nur halt mit plus
            // 2 min bis plus 6 min jitter". Die Frist dieser Antwort ist der FEUER-Termin: Reset plus die
            // gewürfelte Zugabe von 2 bis 6 Minuten. Die Quelle pausiert bis dahin für diesen Lauf.
            DateTimeOffset feuer = (fristOffset ?? DateTimeOffset.UtcNow.AddHours(1))
                                   + SubsourceBackoff.HourRecoveryOffset(SubsourceBackoff.Dice());
            return new SourceQuotaAnswer(
                SourceQuotaState.Paused,
                Remaining: 0,
                Limit: topf.HourRemaining ?? 0,
                ResetAtUtc: feuer,
                Reason: "hour budget spent (0 left) — fire after the hour window plus 2..5 min");
        }

        if (topf.HourRemaining is 0 || topf.DayRemaining is 0)
        {
            return new SourceQuotaAnswer(
                SourceQuotaState.Spent,
                Remaining: topf.DayRemaining ?? 0,
                Limit: topf.HourRemaining ?? 0,
                ResetAtUtc: fristOffset,
                Reason: "hour " + (topf.HourRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?")
                        + " or day " + (topf.DayRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?") + " spent");
        }

        return new SourceQuotaAnswer(
            SourceQuotaState.Available,
            Remaining: topf.DayRemaining ?? 0,
            Limit: topf.HourRemaining ?? 0,
            ResetAtUtc: fristOffset,
            Reason: "hour " + (topf.HourRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?")
                    + ", day " + (topf.DayRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?") + " left");
    }

    /// <summary>
    /// Der Client dieser Auskunft — mit dem gereichten HttpClient, dem Schlüssel aus der eigenen Datei
    /// und demselben Debug-Kanal wie die Engine (sonst schreibt die Sonde ins Leere, F-M816).
    /// </summary>
    /// <param name="apiKey">Der Schlüssel aus der eigenen Datei.</param>
    /// <returns>Der Client.</returns>
    private SubsourceClient Client(string apiKey)
    {
        var client = new SubsourceClient(_context.Http, _context.Clock, _context.Logger)
        {
            ApiKey = apiKey,
        };

        if (_context.Trace is not null)
        {
            client.DebugTrace += _context.Trace;
        }

        return client;
    }
}
