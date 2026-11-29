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
    /// Der Client dieser Auskunft — mit dem gereichten HttpClient und dem Zugang aus der eigenen Datei.
    /// </summary>
    /// <returns>Der Client.</returns>
    private OpenSubtitlesClient Client()
        => new(_context.Http, _context.Clock)
        {
            ApiKey = _settings.Secret(OsEngine.FieldApiKey),
            Username = _settings.Text(OsEngine.FieldAccount),
            Password = _settings.Secret(OsEngine.FieldPassword),
        };
}
