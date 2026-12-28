// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
//
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M1198: the API pause applies to each real call per host — not per item and not to cache hits.
/// F-M1201: the 429 retry escalation is 5×, 25× and 125× of the API pace before the first strike (F-M1206).
/// <para>
/// Operator instruction of 28.12.2026, verbatim: "Api rate limit pro engine (tatsaechlicher aufruf)
/// statt pro item". The configured pause (<see cref="Configuration.PluginConfiguration.MinCallPauseSec"/>,
/// default 0.5 s) is waited BEFORE the next real call to the same host, measured from the end of the
/// previous call to that host. A cache hit never reaches the handler, so it costs nothing.
/// </para>
/// </summary>
public static class ExternalApiPacer
{
    /// <summary>Default pause before an external call, in milliseconds (0.5 s).</summary>
    public const int DefaultPauseMs = 500;

    private static int _pauseMs = DefaultPauseMs;

    /// <summary>
    /// F-M1198: the anchor is kept per host (key), not globally. A cache hit never touches this.
    /// </summary>
    private static readonly ConcurrentDictionary<string, DateTime> _lastCallEndUtc = new();

    /// <summary>Gets the pause that is currently drawn before each external call.</summary>
    public static int PauseMs => Volatile.Read(ref _pauseMs);

    /// <summary>
    /// Factor for the first 429 retry wait, measured in API ticks.
    /// F-M1201: 5× the API pause.
    /// </summary>
    public const int FirstRetryPauseFactor = 5;

    /// <summary>
    /// Factor for the second 429 retry wait, measured in API ticks.
    /// F-M1201: 25× the API pause.
    /// </summary>
    public const int SecondRetryPauseFactor = 25;

    /// <summary>
    /// Factor for the third 429 retry wait, measured in API ticks.
    /// F-M1201: 125× the API pause.
    /// </summary>
    public const int ThirdRetryPauseFactor = 125;

    /// <summary>
    /// F-M1207: the effective API tick used by the 5/25/125 ladder, the answer timeout and the
    /// strike window. When the configured pause is 0 ms, the documented default (500 ms) is used
    /// so that the derived timeouts stay usable.
    /// </summary>
    private static int LadderPaceMs => PauseMs > 0 ? PauseMs : DefaultPauseMs;

    /// <summary>
    /// F-M1207 (operator instruction 28.12.2026, verbatim): "Set answer timeout to 125 x rate limit".
    /// F-M1211: the timeout is one strike at once; a 429 still walks its 5/25/125 ladder first.
    /// Per-attempt timeout for API calls: 125 × the effective API tick.
    /// With the default 0.5 s tick this is 62.5 s.
    /// </summary>
    public static TimeSpan AnswerTimeout => TimeSpan.FromMilliseconds(125L * LadderPaceMs);

    /// <summary>
    /// F-M1208 (operator instruction 28.12.2026, verbatim): "Mach 1200x takt für 3 strikes".
    /// Window in which three transient faults put a source aside for the rest of the run.
    /// The 5/25/125 retry ladder from F-M1201 spreads the faults 135 s apart at the default
    /// 0.5 s tick, so three strikes span 405 s. The window is therefore 1200 × API tick.
    /// With the default 0.5 s tick this is 600 s.
    /// </summary>
    public static TimeSpan StrikeWindow => TimeSpan.FromMilliseconds(1200L * LadderPaceMs);

    /// <summary>
    /// Returns the additional wait time (in milliseconds) before a 429 retry.
    /// Attempt 1 waits 5× the API pause, attempt 2 waits 25×, attempt 3 waits 125×;
    /// all other attempts wait 0.
    /// If the API pause is 0 ms, the wait is 0 ms.
    /// </summary>
    /// <param name="attempt">The current attempt number (1-based).</param>
    /// <returns>The wait time in milliseconds.</returns>
    public static int RetryWaitMs(int attempt) => attempt switch
    {
        1 => FirstRetryPauseFactor * PauseMs,
        2 => SecondRetryPauseFactor * PauseMs,
        3 => ThirdRetryPauseFactor * PauseMs,
        _ => 0,
    };

    /// <summary>
    /// Sets the pause from the configuration value. A negative value means the documented default.
    /// </summary>
    /// <param name="minCallPauseSec">Configured pause in seconds (-1 = default).</param>
    public static void Configure(double minCallPauseSec)
    {
        int ms = minCallPauseSec < 0
            ? DefaultPauseMs
            : (int)System.Math.Round(minCallPauseSec * 1000);
        Volatile.Write(ref _pauseMs, ms < 0 ? 0 : ms);
    }

    /// <summary>
    /// F-M1198: waits the configured pause BEFORE the next call to <paramref name="key"/>,
    /// measured from the end of the last call to the same key.
    /// </summary>
    /// <param name="key">Host key (the caller passes the lower-cased host, "default" when empty).</param>
    /// <param name="ct">Cancellation token of the run.</param>
    /// <returns>A task that completes when the slot is reached.</returns>
    public static async Task WaitForApiSlotAsync(string key, CancellationToken ct)
    {
        int ms = PauseMs;
        if (ms <= 0)
        {
            return;
        }

        if (!_lastCallEndUtc.TryGetValue(key, out var anker) || anker == DateTime.MinValue)
        {
            return;
        }

        TimeSpan warten = anker.AddMilliseconds(ms) - DateTime.UtcNow;
        if (warten <= TimeSpan.Zero)
        {
            return;
        }

        await Task.Delay(warten, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// F-M1198: sets the anchor to NOW for <paramref name="key"/> — after a request that really
    /// took place, including on an error status or exception.
    /// </summary>
    /// <param name="key">Host key (the caller passes the lower-cased host, "default" when empty).</param>
    public static void MarkCallEnd(string key)
    {
        _lastCallEndUtc[key] = DateTime.UtcNow;
    }
}
