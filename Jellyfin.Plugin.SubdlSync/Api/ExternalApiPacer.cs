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
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M547: the one pause that hangs on an EXTERNAL request — and only there.
/// <para>
/// Operator rule of 16.11.2026: "And only when an external api tmdb,subdl is asked or tvst/mst
/// pull the api rate limit (settable 0.5 sec). Always afterwards. Otherwise no limits." The value is
/// <see cref="Configuration.PluginConfiguration.MinCallPauseSec"/> (default 0.5 s); 0 switches the pause
/// off.
/// </para>
/// <para>
/// It is drawn by <see cref="PacingHandler"/>, which sits in EVERY HTTP chain of the plugin. Thereby
/// it applies to TMDb, SubDL, tvsubtitles and moviesubtitles at the same time, without a client, a
/// caller or a new source having to know about it — every answer is paid for, and there is no
/// forgotten spot.
/// </para>
/// </summary>
public static class ExternalApiPacer
{
    /// <summary>Default pause after an external call, in milliseconds (0,5 s).</summary>
    public const int DefaultPauseMs = 500;

    private static int _pauseMs = DefaultPauseMs;

    /// <summary>
    /// F-M953: the suspension during an engine loop. It applies only to the context that
    /// opened it (AsyncLocal), so that a second run in the same process keeps its pause.
    /// </summary>
    private static readonly System.Threading.AsyncLocal<bool> _suspended = new();

    /// <summary>
    /// F-M955: end of the last external call — the anchor from which the next one
    /// computes its spacing. Shared process-wide as with the transfers (F-M594).
    /// </summary>
    private static DateTime _lastCallEndUtc = DateTime.MinValue;

    /// <summary>F-M955: lock around the anchor.</summary>
    private static readonly object _slotLock = new();

    /// <summary>
    /// F-M956: how many real calls sit in the running engine loop. Only when something stands
    /// here is the entry's pause due — "nothing asked" costs nothing.
    /// </summary>
    private static int _sweepCalls;

    /// <summary>F-M956: the number of real calls of the running engine loop.</summary>
    public static int SweepCalls => Volatile.Read(ref _sweepCalls);

    /// <summary>Gets the pause that is currently drawn after each external call.</summary>
    public static int PauseMs => Volatile.Read(ref _pauseMs);

    /// <summary>
    /// Sets the pause from the configuration value. A negative value means „derive from the transfer
    /// rate" in the limiter's language; here it means the documented default.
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
    /// Waits the configured pause after an external call. A pause of 0 returns immediately — that is the
    /// operator's "otherwise no limits".
    /// </summary>
    /// <param name="ct">Cancellation token of the run.</param>
    /// <returns>A task that completes after the pause.</returns>
    public static async Task AfterCallAsync(CancellationToken ct)
    {
        // F-M953 (operator order 10.12.2026, verbatim: "the api rate limit applies globally over all
        // searches of the engines for the respective item … if then the rate limit is not yet
        // consumed, wait the difference"): during the engine loop of an entry the pause after
        // every call drops away. The entry pays it ONCE — the flow measures the
        // loop and waits only the missing difference.
        if (_suspended.Value)
        {
            return;
        }

        int ms = PauseMs;
        if (ms > 0 && !ct.IsCancellationRequested)
        {
            await Task.Delay(ms, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// F-M956: counts a real call that is going out now. During an engine loop (F-M953)
    /// that is the only reason the entry pays anything at the end at all.
    /// </summary>
    public static void NoteCallStarted()
    {
        if (_suspended.Value)
        {
            Interlocked.Increment(ref _sweepCalls);
        }
    }

    /// <summary>
    /// F-M955: waits the spacing BEFORE the call — measured from the end of the last call.
    /// <para>
    /// Operator order 10.12.2026, verbatim: "We can also switch the tmdb api to last
    /// api call ended and current api call start. If api rate limit still has to be waited for,
    /// do that before the start." Until 12.4.2.72 the code waited blindly AFTER every answer; what the
    /// caller did between two calls came on top. Now it counts: only the missing
    /// difference is waited, and before the request goes out.
    /// </para>
    /// </summary>
    /// <param name="ct">Cancellation token of the run.</param>
    /// <returns>A task that completes when the slot is reached.</returns>
    public static async Task WaitForApiSlotAsync(CancellationToken ct)
    {
        if (_suspended.Value)
        {
            return;
        }

        int ms = PauseMs;
        if (ms <= 0)
        {
            return;
        }

        DateTime anker;
        lock (_slotLock)
        {
            anker = _lastCallEndUtc;
        }

        if (anker == DateTime.MinValue)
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
    /// F-M955: sets the anchor to NOW — after a request that really took place, also
    /// when it answered with an error status. That also holds inside an engine loop: a
    /// real TMDb call is a real call. Operator question 10.12.2026, verbatim: "How the anchor
    /// still counts as paid?" — it does not: the anchor moves ONLY through real calls, never
    /// through a paid pause and never through an entry that asked nothing.
    /// </summary>
    public static void MarkCallEnd()
    {
        lock (_slotLock)
        {
            _lastCallEndUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// F-M953: suspends the pause after the call for the duration of an engine loop. The
    /// caller pays the rate limit afterwards once for the whole entry.
    /// </summary>
    /// <returns>A scope that lifts the suspension again on leaving.</returns>
    public static IDisposable SuspendForSweep()
    {
        Interlocked.Exchange(ref _sweepCalls, 0);   // F-M956: die Schleife beginnt bei null
        bool vorher = _suspended.Value;
        _suspended.Value = true;
        return new SweepScope(vorher);
    }

    /// <summary>F-M953: restores the previous state.</summary>
    private sealed class SweepScope : IDisposable
    {
        private readonly bool _vorher;

        /// <summary>Initializes the scope.</summary>
        /// <param name="vorher">The state before opening.</param>
        public SweepScope(bool vorher) => _vorher = vorher;

        /// <summary>Lifts the suspension.</summary>
        public void Dispose() => _suspended.Value = _vorher;
    }
}
