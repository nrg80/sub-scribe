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
/// SR-13: the self-report of this source — ONE light, because it keeps an account only via its key
/// and does NOT name its quota (the interface has no account endpoint; measured
/// 30.11.2026: <c>/user</c>, <c>/account</c> and <c>/me</c> answer 404).
/// <para>
/// THE QUESTION IS A REQUEST: <c>GET /subtitles/recent?limit=1</c> with the key (measured: 200 with a
/// valid one, 401 with a wrong one). It is asked on EVERY call and NOTHING is remembered (SR-21) —
/// a remembered "green" would be a statement about yesterday.
/// </para>
/// <para>
/// WITHOUT A KEY the light is YELLOW and not red: the address is reachable, nothing is just
/// configured — and the sentence says exactly that ("No key").
/// </para>
/// </summary>
public sealed class SubsourceStatus : ISourceStatus
{
    /// <summary>The sentence that stands on the card when no key is stored.</summary>
    public const string NoKeyMessage = "No key";

    /// <summary>What the status page hangs the tile on — the same value as the source key.</summary>
    private const string LightKey = SubsourceEngine.SourceKey;

    /// <summary>The label of the tile.</summary>
    private const string LightLabel = "subsource.net API";

    private readonly SourceEngineContext _context;
    private readonly SourceSettings _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="SubsourceStatus"/> class.
    /// </summary>
    /// <param name="context">What the plugin passes in (HttpClient, logger, clock).</param>
    /// <param name="settings">The settings of this source (the key).</param>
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
        var clockWatch = Stopwatch.StartNew();
        SourceStatusLight licht;

        string key = _settings.Secret(SubsourceEngine.FieldApiKey);
        if (key.Length == 0)
        {
            licht = new SourceStatusLight(LightKey, LightLabel, SourceHealth.Warn,
                Configured: false, Message: NoKeyMessage);
        }
        else
        {
            int status;
            try
            {
                SubsourceClient client = Client(key);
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

        clockWatch.Stop();
        return new SourceStatusAnswer(
            Key,
            new List<SourceStatusLight> { licht },
            LatencyMs: clockWatch.ElapsedMilliseconds);
    }

    /// <inheritdoc />
    public async Task<SourceQuotaAnswer> QuotaAsync(bool forDownload, CancellationToken ct)
    {
        var response = await QuotaCoreAsync(forDownload, ct).ConfigureAwait(false);

// SR-24
        _context.Logger?.LogInformation(
            "[Sub Scribe] quota read: {Source} ({Direction}) — window {Window}, state {State}, {Remaining}/{Limit} left, next {Reset} UTC. {Reason}",
            Key,
            forDownload ? "downloads" : "search",
            string.IsNullOrEmpty(response.Window) ? "?" : response.Window,
            response.State,
            response.Remaining,
            response.Limit,
            response.ResetAtUtc is { } deadlineValue
                ? deadlineValue.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : "none",
            response.Reason ?? string.Empty);

        return response;
    }

    /// <summary>SR-24: the actual read — unchanged, only no longer the public entry.</summary>
    private async Task<SourceQuotaAnswer> QuotaCoreAsync(bool forDownload, CancellationToken ct)
    {
// SR-24
        _ = forDownload;
        string key = _settings.Secret(SubsourceEngine.FieldApiKey);
        if (key.Length == 0)
        {
            return new SourceQuotaAnswer(SourceQuotaState.Unreadable, Reason: "no API key stored");
        }

        SubsourceClient.SubsourceQuota pot = await Client(key).CountersAsync(ct).ConfigureAwait(false);

// SR-23
        if (pot.HourRemaining is null && pot.DayRemaining is null)
        {
            // Without a readable number, no zero but a statement (SR-13) — and the row stays
            // there (KeepsQuota) instead of disappearing with the answer.
            return new SourceQuotaAnswer(
                SourceQuotaState.Unreadable,
                Reason: "no hour or day counter in this answer (HTTP "
                        + pot.Status.ToString(CultureInfo.InvariantCulture) + ")")
            {
                KeepsQuota = true,
                Plan = "Free",
                Window = forDownload ? "day" : "hour",
            };
        }

        DateTimeOffset? deadlineOffset = pot.ResetUtc is { } deadlineUtc ? new DateTimeOffset(deadlineUtc, TimeSpan.Zero) : null;

        // SR-40: the bar needs counter AND limit from the SAME pot. The source keeps three
        // (minute 60, hour 1800, day 7200, measured 30.11.2026). The page asks two
        // directions per source, so each gets its pot: the fetch the DAY pot, the search the HOUR pot.
        // Before, the answer carried the remainder of the one and the limit of the other pot — the bar
        // computed "used = limit - remainder" from that and showed -4,932 / 1,791 on prod.
        int? rest = forDownload ? pot.DayRemaining : pot.HourRemaining;
        int? boundaryValue = forDownload ? pot.DayLimit : pot.HourLimit;
        int numberRest = rest ?? 0;
        int numberLimit = boundaryValue ?? 0;

        if (pot.HourRemaining is 0 && pot.DayRemaining is not 0)
        {
            // SR-24 applied until 04.12.2026: "Subsource hourly quota exceeded: does not participate in
            // run, no recovery fire." The PARTICIPATION ban remains (the source drops out of
            // the chain for this run), the FIRE ban has fallen with SR-24. The source still names no
            // appointment for the hour (SR-40) — the appointment "next full hour" is our assumption.
            // SR-23: the NUMBERS nevertheless belong to the pot of the requested direction (SR-40) — the row
            // of the day shows 3,608/7,200, that of the hour 1,800/1,800. The verdict "Spent" applies to the
            // source, not to the individual pot; it decides the run, not the number at the bar.
            //
// SR-24
            return new SourceQuotaAnswer(
// SR-24
                SourceQuotaState.Spent,
                Limit: (forDownload ? pot.DayLimit : pot.HourLimit) ?? 0,
                Remaining: (forDownload ? pot.DayRemaining : pot.HourRemaining) ?? 0,
// SR-24
                ResetAtUtc: new DateTimeOffset(
                    Sources.Subsource.SubsourceBackoff.HourRecoveryAnchor(_context.Clock),
                    TimeSpan.Zero),
                Reason: "hour budget spent (0 of " + (pot.HourLimit?.ToString(CultureInfo.InvariantCulture) ?? "?")
                        + " left) — out for this run, one recovery fire after the full hour that follows")
            {
                KeepsQuota = true,
                Plan = "Free",
                Window = forDownload ? "day" : "hour",
                // SR-40: the empty hour takes the SOURCE out of the run for this cycle — the day
                // row has nothing to do with it. Measured 25.12.2026: the day row read
                // "state Spent, 5186/7200 left, next 2026-12-25 06:00", i.e. it borrowed the hour's
                // verdict and the hour's appointment while two thirds of the day were free.
                BarRow = forDownload
                    ? new SourceQuotaAnswer(
                        SourceQuotaState.Available,
                        Limit: pot.DayLimit ?? 0,
                        Remaining: pot.DayRemaining ?? 0,
                        ResetAtUtc: null,
                        Reason: "day " + (pot.DayRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?")
                                + " of " + (pot.DayLimit?.ToString(CultureInfo.InvariantCulture) ?? "?")
                                + " left — the hour is empty, out for this run")
                    {
                        KeepsQuota = true,
                        Plan = "Free",
                        Window = "day",
                    }
                    : null,
            };
        }

        if (!forDownload && pot.HourRemaining is not 0)
        {
            // SR-23: the HOUR row used to judge with the day. If only the day is empty, the
            // hour has done nothing wrong — it shows its own 1,800/1,800, its state is "Available"
            // and it carries NO fire (SR-24: the hour window sets none). Before, there stood
            // "Spent" together with an appointment rolled from midnight — the counter at zero and a
            // fire at four o'clock, although the hour was full.
            return new SourceQuotaAnswer(
                SourceQuotaState.Available,
                Limit: pot.HourLimit ?? 0,
                Remaining: pot.HourRemaining ?? 0,
                ResetAtUtc: null,
                Reason: "hour " + (pot.HourRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?")
                        + " of " + (pot.HourLimit?.ToString(CultureInfo.InvariantCulture) ?? "?") + " left")
            {
                KeepsQuota = true,
                Plan = "Free",
                Window = "hour",
            };
        }

        if (pot.HourRemaining is 0 || pot.DayRemaining is 0)
        {
            return new SourceQuotaAnswer(
                SourceQuotaState.Spent,
                // SR-23: here too the number of the requested pot — if only the day is empty, the
                // hour row shows its real remainder (SR-40: remainder and limit from the same pot).
                Limit: forDownload ? (pot.DayLimit ?? 0) : (pot.HourLimit ?? 0),
                Remaining: (forDownload ? pot.DayRemaining : pot.HourRemaining) ?? 0,
// SR-23, SR-24, SR-40, SR-42
                ResetAtUtc: pot.ResetUtc is { } deadlineValue
                    ? new DateTimeOffset(deadlineValue, TimeSpan.Zero)
                    : null,
                Reason: "hour " + (pot.HourRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?")
                        + " of " + (pot.HourLimit?.ToString(CultureInfo.InvariantCulture) ?? "?")
                        + ", day " + (pot.DayRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?")
                        + " of " + (pot.DayLimit?.ToString(CultureInfo.InvariantCulture) ?? "?") + " left")
            {
                KeepsQuota = true,
                Plan = "Free",
                Window = forDownload ? "day" : "hour",
            };
        }

        return new SourceQuotaAnswer(
            SourceQuotaState.Available,
            Limit: numberLimit,
            Remaining: numberRest,
            // SR-40: NO deadline. The only one the source names (x-ratelimit-reset) belongs to the
            // minute pot — as "resets" on a day or hour number it was simply wrong.
            ResetAtUtc: null,
            Reason: (forDownload ? "day " : "hour ") + numberRest.ToString(CultureInfo.InvariantCulture)
                    + " of " + numberLimit.ToString(CultureInfo.InvariantCulture) + " left"
                    + (forDownload
                        ? " · hour " + (pot.HourRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?") + " left"
                        : " · day " + (pot.DayRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?") + " left"))
        {
            KeepsQuota = true,
            Plan = "Free",
            Window = forDownload ? "day" : "hour",
        };
    }

    /// <summary>
    /// The client of this answer — with the passed HttpClient, the key from its own file
    /// and the same debug channel as the engine (otherwise the probe writes into the void, SR-20).
    /// </summary>
    /// <param name="apiKey">The key from its own file.</param>
    /// <returns>The client.</returns>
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
