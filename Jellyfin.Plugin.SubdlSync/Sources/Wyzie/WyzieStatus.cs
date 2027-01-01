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
        var clockWatch = Stopwatch.StartNew();
        SourceStatusLight licht;

        string key = _settings.Secret(WyzieEngine.FieldApiKey);
        if (key.Length == 0)
        {
            licht = new SourceStatusLight(LightKey, LightLabel, SourceHealth.Warn,
                Configured: false, Message: NoKeyMessage);
        }
        else
        {
            WyzieUsage? usage;
            try
            {
                var client = new WyzieClient(_context.Http, key, _context.Trace);
                usage = await client.UsageAsync(ct).ConfigureAwait(false);
                if (usage is null)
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
                usage = null;
            }

            int status = usage is not null ? 200 : 0;
            licht = new SourceStatusLight(
                LightKey,
                LightLabel,
                usage is not null ? SourceHealth.Good : SourceHealth.Bad,
                Configured: true,
                Message: usage is not null
                    ? "reachable"
                    : status == 401
                        ? "sign in failed (HTTP 401)"
                        : "not reachable");
        }

        clockWatch.Stop();
        return new SourceStatusAnswer(
            Key,
            new List<SourceStatusLight> { licht },
            LatencyMs: clockWatch.ElapsedMilliseconds);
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

        string key = _settings.Secret(WyzieEngine.FieldApiKey);
        if (key.Length == 0)
        {
            return new SourceQuotaAnswer(SourceQuotaState.Unreadable, Reason: NoKeyMessage);
        }

        try
        {
            var client = new WyzieClient(_context.Http, key, _context.Trace);
            WyzieUsage? usage = await client.UsageAsync(ct).ConfigureAwait(false);

            if (usage is null)
            {
                return new SourceQuotaAnswer(
                    SourceQuotaState.Unreadable,
                    Reason: "HTTP " + client.LastStatus.ToString(CultureInfo.InvariantCulture))
                {
                    KeepsQuota = true,
                };
            }

// SR-38
            string folder = Jellyfin.Plugin.SubScribe.Plugin.Instance?.DataFolderPath ?? string.Empty;
            WyzieQuotaState.Condition rememberedValue = folder.Length > 0 ? WyzieQuotaState.Lies(folder) : new WyzieQuotaState.Condition();
            long? probeWindow = rememberedValue.Reset > 0 ? rememberedValue.Reset : null;
            var now = DateTimeOffset.UtcNow;
            var decisionValue = WyzieQuotaState.Entscheide(
                usage.Balance,
                now,
                usage.Held,
                probeWindow,
                rememberedValue.Pending,
                usage.LastDayUtc);

            if (decisionValue == WyzieQuotaState.Decision.Probe && folder.Length > 0)
            {
                // Written BEFORE the probe goes out: a crash during the request must not buy a second one.
                WyzieQuotaState.Schreib(folder, new WyzieQuotaState.Condition
                {
                    Reset = WyzieQuotaState.WindowAnchor(now),
                    ProbedAt = now.ToString("O", CultureInfo.InvariantCulture),
                    Pending = true,
                });
            }

            SourceQuotaState state = decisionValue == WyzieQuotaState.Decision.Locked
                ? SourceQuotaState.Spent
                : SourceQuotaState.Available;

            int boundaryValue = usage.DailyLimit ?? usage.Balance;

            string? reason = decisionValue == WyzieQuotaState.Decision.Probe
                ? "reset passed — one probe request"
                : usage.Held ? "key on hold" : null;

            return new SourceQuotaAnswer(
                state,
                boundaryValue,
                usage.Balance,
                usage.ResetAtUtc,
                Reason: reason,
                Plan: usage.KeyType is { Length: > 0 } art ? art : null)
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
