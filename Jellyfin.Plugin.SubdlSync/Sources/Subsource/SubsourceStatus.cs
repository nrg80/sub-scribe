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
/// F-M730: the self-report of this source — ONE light, because it keeps an account only via its key
/// and does NOT name its quota (the interface has no account endpoint; measured
/// 30.11.2026: <c>/user</c>, <c>/account</c> and <c>/me</c> answer 404).
/// <para>
/// THE QUESTION IS A REQUEST: <c>GET /subtitles/recent?limit=1</c> with the key (measured: 200 with a
/// valid one, 401 with a wrong one). It is asked on EVERY call and NOTHING is remembered (F-M828) —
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
        var antwort = await QuotaCoreAsync(forDownload, ct).ConfigureAwait(false);

        // F-M902 (operator instruction 04.12.2026: "Yes, log it" — to the question whether the hour numbers should go
        // into the log on every quota read): the display showed "4 of 1,800" in the hour,
        // while the run had run into the wall exactly there minutes before. Without a history it was not
        // possible to say which window had answered when with which numbers. Now every read stands
        // in the log — window, verdict, numbers, appointment and the reason (which names the hour too).
        _context.Logger?.LogInformation(
            "[Sub Scribe] quota read: {Source} ({Direction}) — window {Window}, state {State}, {Remaining}/{Limit} left, next {Reset} UTC. {Reason}",
            Key,
            forDownload ? "downloads" : "search",
            string.IsNullOrEmpty(antwort.Window) ? "?" : antwort.Window,
            antwort.State,
            antwort.Remaining,
            antwort.Limit,
            antwort.ResetAtUtc is { } frist
                ? frist.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : "none",
            antwort.Reason ?? string.Empty);

        return antwort;
    }

    /// <summary>F-M902: the actual read — unchanged, only no longer the public entry.</summary>
    private async Task<SourceQuotaAnswer> QuotaCoreAsync(bool forDownload, CancellationToken ct)
    {
        // F-M835 (operator announcement 30.11.2026): the source does name its pots — in every answer
        // stand x-ratelimit-remaining-hour and -day (measured: 1798/1800 and 6730/7200). Hour or day
        // at 0 means: the source pauses for the rest of the run instead of waiting. The minute window
        // does NOT count as exhausted here — it is waited out (plus 2 to 5 seconds of jitter).
        // The counters apply globally to all endpoints (operator rule), so the direction does not matter.
        _ = forDownload;
        string schluessel = _settings.Secret(SubsourceEngine.FieldApiKey);
        if (schluessel.Length == 0)
        {
            return new SourceQuotaAnswer(SourceQuotaState.Unreadable, Reason: "no API key stored");
        }

        SubsourceClient.SubsourceQuota topf = await Client(schluessel).CountersAsync(ct).ConfigureAwait(false);

        // F-M872 (operator announcement 01.12.2026: "Quota is exhausted why does it not say 1800/1800 there"):
        // The three pots stand in EVERY answer of this client — the headers are read in AttemptAsync
        // independently of the status code (measured on a 429: remaining-hour 0, limit-hour 1800,
        // remaining-day 3592, limit-day 7200). That is why there is NO filtering by status code here:
        // only an answer that really names no pot is "not readable". Before, the
        // status filter threw the numbers away, the bar disappeared — and the run never learned that the hour
        // is empty, but kept asking and collected 429 after 429 (measured: 298 titles with "did not
        // answer", 0 saved).
        if (topf.HourRemaining is null && topf.DayRemaining is null)
        {
            // Without a readable number, no zero but a statement (F-M733) — and the row stays
            // there (KeepsQuota) instead of disappearing with the answer.
            return new SourceQuotaAnswer(
                SourceQuotaState.Unreadable,
                Reason: "no hour or day counter in this answer (HTTP "
                        + topf.Status.ToString(CultureInfo.InvariantCulture) + ")")
            {
                KeepsQuota = true,
                Plan = "Free",
                Window = forDownload ? "day" : "hour",
            };
        }

        DateTimeOffset? fristOffset = topf.ResetUtc is { } fristUtc ? new DateTimeOffset(fristUtc, TimeSpan.Zero) : null;

        // F-M839: the bar needs counter AND limit from the SAME pot. The source keeps three
        // (minute 60, hour 1800, day 7200, measured 30.11.2026). The page asks two
        // directions per source, so each gets its pot: the fetch the DAY pot, the search the HOUR pot.
        // Before, the answer carried the remainder of the one and the limit of the other pot — the bar
        // computed "used = limit - remainder" from that and showed -4,932 / 1,791 on prod.
        int? rest = forDownload ? topf.DayRemaining : topf.HourRemaining;
        int? grenze = forDownload ? topf.DayLimit : topf.HourLimit;
        int zahlRest = rest ?? 0;
        int zahlGrenze = grenze ?? 0;

        if (topf.HourRemaining is 0 && topf.DayRemaining is not 0)
        {
            // F-M835 applied until 04.12.2026: "Subsource hourly quota exceeded: does not participate in
            // run, no recovery fire." The PARTICIPATION ban remains (the source drops out of
            // the chain for this run), the FIRE ban has fallen with F-M898. The source still names no
            // appointment for the hour (F-M840) — the appointment "next full hour" is our assumption.
            // F-M872: the NUMBERS nevertheless belong to the pot of the requested direction (F-M839) — the row
            // of the day shows 3,608/7,200, that of the hour 1,800/1,800. The verdict "Spent" applies to the
            // source, not to the individual pot; it decides the run, not the number at the bar.
            //
            // F-M898 (operator instruction 04.12.2026: "And that running into the hourly quota of subsource can
            // now also be delegated to the recovery fire. Plus 5 plus 15 minutes jitter", and after
            // the integration: "And pause is wrong. I want a recovery fire, as for the daily limit
            // too"): no special state any more. The empty hour reports "Spent" and carries an appointment like
            // the daily limit — the next full hour; the extra of 5..15 minutes is added by the scheduler
            // from `SubsourceBackoff.QuotaJitterMinutes("subsource", "hour")`, exactly as for the day.
            return new SourceQuotaAnswer(
                // F-M898: the same answer as for the DAY budget — "Spent" and a fire. Operator:
                // "And pause is wrong. I want a recovery fire, as for the daily limit too."
                SourceQuotaState.Spent,
                Limit: (forDownload ? topf.DayLimit : topf.HourLimit) ?? 0,
                Remaining: (forDownload ? topf.DayRemaining : topf.HourRemaining) ?? 0,
                // F-M898 (operator instruction 04.12.2026: "Ran into the hour limit at 14:38 -> recovery
                // at 16:05 to 16:35… flat according to this policy, without evaluating the reported time at the
                // hour quota"): the anchor is the hour after next — flat, without a look at
                // the reported time. The extra (5 fixed + up to 30 jitter) is added by the scheduler from
                // `QuotaJitterMinutes("subsource", "hour")`, exactly as for the day.
                ResetAtUtc: new DateTimeOffset(
                    Sources.Subsource.SubsourceBackoff.HourRecoveryAnchor(_context.Clock),
                    TimeSpan.Zero),
                Reason: "hour budget spent (0 of " + (topf.HourLimit?.ToString(CultureInfo.InvariantCulture) ?? "?")
                        + " left) — out for this run, one recovery fire after the full hour that follows")
            {
                KeepsQuota = true,
                Plan = "Free",
                Window = forDownload ? "day" : "hour",
                // F-M1164: the empty hour takes the SOURCE out of the run for this cycle — the day
                // row has nothing to do with it. Measured 25.12.2026: the day row read
                // "state Spent, 5186/7200 left, next 2026-12-25 06:00", i.e. it borrowed the hour's
                // verdict and the hour's appointment while two thirds of the day were free.
                BarRow = forDownload
                    ? new SourceQuotaAnswer(
                        SourceQuotaState.Available,
                        Limit: topf.DayLimit ?? 0,
                        Remaining: topf.DayRemaining ?? 0,
                        ResetAtUtc: null,
                        Reason: "day " + (topf.DayRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?")
                                + " of " + (topf.DayLimit?.ToString(CultureInfo.InvariantCulture) ?? "?")
                                + " left — the hour is empty, out for this run")
                    {
                        KeepsQuota = true,
                        Plan = "Free",
                        Window = "day",
                    }
                    : null,
            };
        }

        if (!forDownload && topf.HourRemaining is not 0)
        {
            // F-M875: the HOUR row used to judge with the day. If only the day is empty, the
            // hour has done nothing wrong — it shows its own 1,800/1,800, its state is "Available"
            // and it carries NO fire (F-M835: the hour window sets none). Before, there stood
            // "Spent" together with an appointment rolled from midnight — the counter at zero and a
            // fire at four o'clock, although the hour was full.
            return new SourceQuotaAnswer(
                SourceQuotaState.Available,
                Limit: topf.HourLimit ?? 0,
                Remaining: topf.HourRemaining ?? 0,
                ResetAtUtc: null,
                Reason: "hour " + (topf.HourRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?")
                        + " of " + (topf.HourLimit?.ToString(CultureInfo.InvariantCulture) ?? "?") + " left")
            {
                KeepsQuota = true,
                Plan = "Free",
                Window = "hour",
            };
        }

        if (topf.HourRemaining is 0 || topf.DayRemaining is 0)
        {
            return new SourceQuotaAnswer(
                SourceQuotaState.Spent,
                // F-M872: here too the number of the requested pot — if only the day is empty, the
                // hour row shows its real remainder (F-M839: remainder and limit from the same pot).
                Limit: forDownload ? (topf.DayLimit ?? 0) : (topf.HourLimit ?? 0),
                Remaining: (forDownload ? topf.DayRemaining : topf.HourRemaining) ?? 0,
                // F-M875 (operator correction 01.12.2026: "But ss resets later actually"): subsource
                // DOES name its daily appointment — it stands in `x-ratelimit-reset`. Measured 01.12.2026
                // 18:39 UTC at day 0/7200: "2026-12-02T06:23:48Z", unchanged for over 75 s, hence the
                // DAY window and not the minute. The assumption from F-M840 ("the source names no
                // daily appointment") was wrong. Order as with os (F-M817): self-report of the source,
                // then UTC midnight as emergency anchor; the extra of 30..300 min is added on top
                // according to the operator rule (F-M874) and is rolled once per installation (F-M875).
                // F-M879 (operator instruction 02.12.2026: "Bar chart net what was reported for the limit
                // in each case"): the bar shows what the source reports ITSELF — its appointment from
                // `x-ratelimit-reset`, and nothing else. The rolled extra (30..300 min) does not belong
                // on the bar but on the single row "Recovery fire" (the latest of the three
                // daily fires, including jitter).
                ResetAtUtc: topf.ResetUtc is { } frist
                    ? new DateTimeOffset(frist, TimeSpan.Zero)
                    : null,
                Reason: "hour " + (topf.HourRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?")
                        + " of " + (topf.HourLimit?.ToString(CultureInfo.InvariantCulture) ?? "?")
                        + ", day " + (topf.DayRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?")
                        + " of " + (topf.DayLimit?.ToString(CultureInfo.InvariantCulture) ?? "?") + " left")
            {
                KeepsQuota = true,
                Plan = "Free",
                Window = forDownload ? "day" : "hour",
            };
        }

        return new SourceQuotaAnswer(
            SourceQuotaState.Available,
            Limit: zahlGrenze,
            Remaining: zahlRest,
            // F-M840: NO deadline. The only one the source names (x-ratelimit-reset) belongs to the
            // minute pot — as "resets" on a day or hour number it was simply wrong.
            ResetAtUtc: null,
            Reason: (forDownload ? "day " : "hour ") + zahlRest.ToString(CultureInfo.InvariantCulture)
                    + " of " + zahlGrenze.ToString(CultureInfo.InvariantCulture) + " left"
                    + (forDownload
                        ? " · hour " + (topf.HourRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?") + " left"
                        : " · day " + (topf.DayRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?") + " left"))
        {
            KeepsQuota = true,
            Plan = "Free",
            Window = forDownload ? "day" : "hour",
        };
    }

    /// <summary>
    /// The client of this answer — with the passed HttpClient, the key from its own file
    /// and the same debug channel as the engine (otherwise the probe writes into the void, F-M816).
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
