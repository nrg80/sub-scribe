// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY;
// without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Subdl;

/// <summary>
/// F-M730: SubDL's self-report — two lights (API and login) and the numbers of the
/// quota. Previously the status page built two clients of its own for this and read key, account and
/// password from the plugin configuration; now it asks this engine.
/// </summary>
public sealed class SubdlStatus : ISourceStatus
{
    private const string ApiLightKey = "subdl";
    private const string LoginLightKey = "subdlLogin";

    private readonly ScribeApiClient _client;
    private readonly SourceSettings _settings;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SubdlStatus"/> class.
    /// </summary>
    /// <param name="context">What the plugin hands over (HttpClient, logger).</param>
    /// <param name="settings">The settings from this source's own file.</param>
    public SubdlStatus(SourceEngineContext context, SourceSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        _logger = context.Logger;
        _settings = settings ?? SourceSettings.Empty(SubdlEngine.SourceKey, SubdlEngine.Declared);
        _client = context.Subdl ?? new ScribeApiClient(context.Http);
        SubdlEngine.ApplyCredentials(_client, _settings);
    }

    /// <inheritdoc />
    public string Key => SubdlEngine.SourceKey;

    /// <inheritdoc />
    public string Name => "SubDL.com";

    /// <inheritdoc />
    public async Task<SourceQuotaAnswer> QuotaAsync(bool forDownload, CancellationToken ct)
    {
        QuotaRead gelesen;
        try
        {
            gelesen = await _client.ReadQuotaAsync(forDownload, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("[Sub Scribe-Q] {Source} quota: read failed: {Msg}", Key, ex.Message);
            return new SourceQuotaAnswer(SourceQuotaState.Unreadable, Reason: ex.Message)
            {
                KeepsQuota = true,
            };
        }

        var zahlen = _client.Quota;
        return new SourceQuotaAnswer(
            gelesen switch
            {
                QuotaRead.Available => SourceQuotaState.Available,
                QuotaRead.Spent => SourceQuotaState.Spent,
                _ => SourceQuotaState.Unreadable,
            },
            // F-M811: the plan belongs to the report — the same /me answer that delivers the counters.
            Plan: zahlen?.PlanName,
            Limit: (forDownload ? zahlen?.DownloadsLimit : zahlen?.SearchLimit) ?? 0,
            Remaining: (forDownload ? zahlen?.DownloadsRemaining : zahlen?.SearchRemaining) ?? -1,
            ResetAtUtc: zahlen?.ResetAtUtc is { } r
                // F-M894: the deadline comes from the source's answer — a conversion must not kill the run.
                ? UtcGuard.ToOffset(r)
                : null)
        {
            KeepsQuota = true,
            // F-M1045: the /me answer names its window itself (`"period": "day"` for `search` and
            // `downloads`). Previously the line read "SubDL.com downloads 16 / 50" without a unit, although the
            // unit stood in the same answer (operator finding 15.12.2026: "no hour or day").
            Period = (forDownload ? zahlen?.DownloadsPeriod : zahlen?.SearchPeriod),
        };
    }

    /// <inheritdoc />
    public async Task<SourceStatusAnswer> StatusAsync(CancellationToken ct)
    {
        var uhr = Stopwatch.StartNew();
        var lichter = new List<SourceStatusLight>(2);

        bool hatSchluessel = _settings.Secret(SubdlEngine.FieldApiKey) is { Length: > 0 };
        QuotaRead gelesen = QuotaRead.Unreadable;
        ScribeQuotaSnapshot? zahlen = null;

        if (!hatSchluessel)
        {
            lichter.Add(new SourceStatusLight(
                ApiLightKey,
                "SubDL.com API",
                SourceHealth.Warn,
                Configured: false,
                Message: "no API key configured"));
        }
        else
        {
            try
            {
                gelesen = await _client.ReadQuotaAsync(forDownload: false, ct).ConfigureAwait(false);
                zahlen = _client.Quota;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug("[Sub Scribe-Q] {Source} status: quota read failed: {Msg}", Key, ex.Message);
                gelesen = QuotaRead.Unreadable;
            }

            lichter.Add(new SourceStatusLight(
                ApiLightKey,
                "SubDL.com API",
                gelesen == QuotaRead.Unreadable ? SourceHealth.Bad : SourceHealth.Good,
                Configured: true,
                // F-M742: "reachable" — and NO numbers. What the quota consumed stands in
                // the bars above; the light only says whether the address answers. Previously this read
                // "search 201/2000, downloads 50/50", the same statement a second time.
                Message: gelesen == QuotaRead.Unreadable
                    ? "not reachable"
                    : "reachable"));
        }

        bool hatKonto = _settings.Text(SubdlEngine.FieldAccount) is { Length: > 0 }
                        && _settings.Secret(SubdlEngine.FieldPassword) is { Length: > 0 };
        if (!hatKonto)
        {
            lichter.Add(new SourceStatusLight(
                LoginLightKey,
                "SubDL.com Login",
                SourceHealth.Warn,
                Configured: false,
                Message: "no account configured — uploading is off"));
        }
        else
        {
            string meldung;
            SourceHealth licht;
            try
            {
                await _client.LoginAsync(ct).ConfigureAwait(false);
                licht = SourceHealth.Good;
                meldung = "OK";
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                licht = SourceHealth.Bad;

                // F-M742: the light's message is the old, English one and says what to do —
                // not the engine's exception message. Three cases the operator
                // has to tell apart: wrong password, wrong key, too fast.
                meldung = ex.Message.Contains("credentials wrong", StringComparison.OrdinalIgnoreCase)
                    ? "wrong username/password"
                    : ex.Message.Contains("not authorized", StringComparison.OrdinalIgnoreCase)
                        ? "not authorized — check API key"
                        : ex.Message.Contains("429", StringComparison.Ordinal)
                            ? "rate-limited — try again later"
                            : $"Login failed: {ex.Message}";
                _logger.LogDebug("[Sub Scribe-Q] {Source} status: login failed: {Msg}", Key, ex.Message);
            }

            lichter.Add(new SourceStatusLight(LoginLightKey, "SubDL.com Login", licht, Configured: true, Message: meldung));
        }

        uhr.Stop();
        return new SourceStatusAnswer(
            Key,
            lichter,
            SearchLimit: zahlen?.SearchLimit ?? 0,
            SearchRemaining: zahlen?.SearchRemaining ?? -1,
            DownloadLimit: zahlen?.DownloadsLimit ?? 0,
            DownloadRemaining: zahlen?.DownloadsRemaining ?? -1,
            ResetAtUtc: zahlen?.ResetAtUtc is { } r
                // F-M894: the deadline comes from the source's answer — a conversion must not kill the run.
                ? UtcGuard.ToOffset(r)
                : null,
            LatencyMs: uhr.ElapsedMilliseconds);
    }
}
