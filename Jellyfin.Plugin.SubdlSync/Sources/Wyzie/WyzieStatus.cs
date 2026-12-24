// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the Free
// Software Foundation, either version 3 of the License, or (at your option)
// any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY; without
// even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR
// PURPOSE. See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Wyzie;

/// <summary>
/// The self-report of this source: ONE light and ONE counter.
/// <para>
/// The light asks <c>GET /usage</c> — the cheapest question the interface offers, because that route
/// is FREE on every key (measured: <c>X-Wyzie-Cost: 0</c>). Without a key the light is yellow and not
/// red: the address answers, only nothing is configured.
/// </para>
/// <para>
/// THE COUNTER IS THE DAY POOL, AND IT IS THE SAME FOR BOTH DIRECTIONS. A search costs one request
/// per library, a download one more — all of it leaves the same balance. There is therefore no
/// second number to show, and the question for the search direction answers "no row" instead of a
/// copy of the same figure (two identical bars on one source read as a defect).
/// </para>
/// </summary>
public sealed class WyzieStatus : ISourceStatus
{
    /// <summary>The sentence that stands on the card when no key is stored.</summary>
    public const string NoKeyMessage = "No key";

    private const string LightKey = WyzieEngine.SourceKey;

    private const string LightLabel = "wyzie.io API";

    private readonly SourceEngineContext _context;
    private readonly SourceSettings _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="WyzieStatus"/> class.
    /// </summary>
    /// <param name="context">What the plugin passes in (HttpClient, logger, clock).</param>
    /// <param name="settings">The settings of this source (the key).</param>
    public WyzieStatus(SourceEngineContext context, SourceSettings? settings = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _settings = settings ?? SourceSettings.Empty(WyzieEngine.SourceKey, WyzieEngine.Declared);
    }

    /// <inheritdoc />
    public string Key => WyzieEngine.SourceKey;

    /// <inheritdoc />
    public string Name => LightLabel;

    /// <inheritdoc />
    public async Task<SourceStatusAnswer> StatusAsync(CancellationToken ct)
    {
        var uhr = Stopwatch.StartNew();
        SourceStatusLight licht;

        string schluessel = _settings.Secret(WyzieEngine.FieldApiKey);
        if (schluessel.Length == 0)
        {
            licht = new SourceStatusLight(LightKey, LightLabel, SourceHealth.Warn,
                Configured: false, Message: NoKeyMessage);
        }
        else
        {
            WyzieUsage? nutzung;
            try
            {
                var client = new WyzieClient(_context.Http, schluessel, _context.Trace);
                nutzung = await client.UsageAsync(ct).ConfigureAwait(false);
                if (nutzung is null)
                {
                    _context.Logger?.LogDebug(
                        "[Sub Scribe-Q] {Source} status: HTTP {Status}",
                        Key,
                        client.LastStatus);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _context.Logger?.LogDebug("[Sub Scribe-Q] {Source} status: {Msg}", Key, ex.Message);
                nutzung = null;
            }

            int status = nutzung is not null ? 200 : 0;
            licht = new SourceStatusLight(
                LightKey,
                LightLabel,
                nutzung is not null ? SourceHealth.Good : SourceHealth.Bad,
                Configured: true,
                Message: nutzung is not null
                    ? "reachable"
                    : status == 401
                        ? "sign in failed (HTTP 401)"
                        : "not reachable");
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
        if (!forDownload)
        {
            // One balance serves searches and downloads alike — a second row would repeat the
            // first one's number under another heading.
            await Task.CompletedTask.ConfigureAwait(false);
            return new SourceQuotaAnswer(
                SourceQuotaState.Unreadable, Reason: "searches and downloads share one balance");
        }

        string schluessel = _settings.Secret(WyzieEngine.FieldApiKey);
        if (schluessel.Length == 0)
        {
            return new SourceQuotaAnswer(SourceQuotaState.Unreadable, Reason: NoKeyMessage);
        }

        try
        {
            var client = new WyzieClient(_context.Http, schluessel, _context.Trace);
            WyzieUsage? nutzung = await client.UsageAsync(ct).ConfigureAwait(false);

            if (nutzung is null)
            {
                return new SourceQuotaAnswer(
                    SourceQuotaState.Unreadable,
                    Reason: "HTTP " + client.LastStatus.ToString(CultureInfo.InvariantCulture))
                {
                    KeepsQuota = true,
                };
            }

            // F-M1137 (operator 21./22.12.2026: "Klingt nicht nach einmal"): the day counter of
            // /usage does not roll over at midnight, it rolls over on the next BILLED request. A client
            // that only reads /usage therefore never sees the new window and keeps the source out for
            // ever. A Spent is evidence up to its reset, not beyond it: once the reset is past and the
            // balance still reads zero, exactly ONE probe is let through — remembered per window in
            // wyzie-quota-state.json, so restarts and further runs cannot repeat it.
            string ordner = Jellyfin.Plugin.SubScribe.Plugin.Instance?.DataFolderPath ?? string.Empty;
            WyzieQuotaState.Zustand gemerkt = ordner.Length > 0 ? WyzieQuotaState.Lies(ordner) : new WyzieQuotaState.Zustand();
            long? probeFenster = gemerkt.Reset > 0 ? gemerkt.Reset : null;
            var jetzt = DateTimeOffset.UtcNow;
            var entscheid = WyzieQuotaState.Entscheide(
                nutzung.Balance,
                jetzt,
                nutzung.Held,
                probeFenster,
                gemerkt.Pending,
                nutzung.LetzterTagUtc);

            if (entscheid == WyzieQuotaState.Entscheid.Probe && ordner.Length > 0)
            {
                // Written BEFORE the probe goes out: a crash during the request must not buy a second one.
                WyzieQuotaState.Schreib(ordner, new WyzieQuotaState.Zustand
                {
                    Reset = WyzieQuotaState.Fenster(jetzt),
                    ProbedAt = jetzt.ToString("O", CultureInfo.InvariantCulture),
                    Pending = true,
                });
            }

            SourceQuotaState zustand = entscheid == WyzieQuotaState.Entscheid.Gesperrt
                ? SourceQuotaState.Spent
                : SourceQuotaState.Available;

            int grenze = nutzung.DailyLimit ?? nutzung.Balance;

            string? grund = entscheid == WyzieQuotaState.Entscheid.Probe
                ? "reset passed — one probe request"
                : nutzung.Held ? "key on hold" : null;

            return new SourceQuotaAnswer(
                zustand,
                grenze,
                nutzung.Balance,
                nutzung.ResetAtUtc,
                Reason: grund,
                Plan: nutzung.KeyType is { Length: > 0 } art ? art : null)
            {
                KeepsQuota = true,
                Window = "day",
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _context.Logger?.LogDebug("[Sub Scribe-Q] {Source} quota: {Msg}", Key, ex.Message);
            return new SourceQuotaAnswer(SourceQuotaState.Unreadable, Reason: ex.Message)
            {
                KeepsQuota = true,
            };
        }
    }
}
