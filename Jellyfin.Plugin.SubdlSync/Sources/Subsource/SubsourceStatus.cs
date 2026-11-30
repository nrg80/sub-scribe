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
    private const string LightLabel = "SubSource API";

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
        await Task.CompletedTask.ConfigureAwait(false);

        // Die Schnittstelle nennt KEIN Abruf-Kontingent — es gibt keinen Endpunkt, der es auskunftet
        // (gemessen 30.11.2026). „Keine Zahl" ist eine Auskunft, keine Null (F-M733); der Lauf
        // entscheidet damit auf dem Weg von F-M829, wenn eine 429 kommt.
        _ = forDownload;
        return new SourceQuotaAnswer(
            SourceQuotaState.Unreadable,
            Reason: "subsource.net names no download counter on this route");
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
