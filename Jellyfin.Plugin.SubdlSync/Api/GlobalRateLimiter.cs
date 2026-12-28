// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// The pacing rhythm shared by the upload AND the download pipeline (F-M20/F-M26).
/// <para>
/// It owns NO budget. An earlier build kept a per-run hourly call bucket here and let it
/// stop a run — a limit the plugin had invented itself and then obeyed. SubDL publishes
/// only DAILY counters, so the bucket stopped runs the server would have allowed; it is
/// removed (03.10.2026, user decision). What remains is the spacing between calls and the
/// plus/minus 30 % jitter on real transfers (anti-thundering-herd, F-M26).
/// </para>
/// <para>Nothing in this class can refuse a call. Thread-safe across both pipelines.</para>
/// </summary>
public sealed class GlobalRateLimiter
{
    /// <summary>
    /// Initializes a new instance of the <see cref="GlobalRateLimiter"/> class.
    /// </summary>
    /// <param name="transfersPerHour">Configured transfer rate (F-M20). It is the base for the
    /// interval between two real transfers (3600/rate); it is NOT a ceiling — nothing here
    /// counts calls or refuses one.</param>
    /// <param name="minCallPauseSec"> (user decision 15.09.2026, F-M1209): pause between two API calls
    /// in seconds (0.1–2, default 0.5). Overrides the derived 3600/rate interval when set;
    /// SubDL allows 600 req/min (0.1 s spacing).</param>
    public GlobalRateLimiter(int transfersPerHour, double minCallPauseSec = -1)
    {
        TransfersPerHour = Math.Clamp(transfersPerHour, 1, 2000);

        // (25.09.2026): the "derive from the transfer rate" sentinel is -1 and must survive.
        // The old expression clamped the sentinel too — Math.Clamp(-1, 0.1, 2) was 0.1, never
        // -1 — so the derived branch in InterCallPauseMs could not be reached and the
        // documented behaviour was unreachable code. Clamp only a real value.
        MinCallPauseSec = minCallPauseSec < 0 ? -1 : Math.Clamp(minCallPauseSec, 0.1, 2);
    }

    /// <summary>Gets the configured transfer rate (transfers per hour, F-M20).</summary>
    public int TransfersPerHour { get; }

    /// <summary>Gets the explicit pause between API calls (seconds); -1 = derive from the transfer rate.</summary>
    public double MinCallPauseSec { get; }

    /// <summary>
    /// F-M26a: pause between two bare API calls that carry no actual transfer (an empty
    /// search, a skip, a metadata lookup). Deterministic: the explicit
    /// <see cref="MinCallPauseSec"/> when configured, otherwise the interval derived from the
    /// transfer rate (3600/rate). This pause carries NO jitter — the jitter belongs to the
    /// transfer rhythm (<see cref="TransferPauseMs"/>).
    /// </summary>
    /// <returns>Delay in milliseconds.</returns>
    public int InterCallPauseMs()
    {
        if (MinCallPauseSec >= 0)
        {
            return (int)(MinCallPauseSec * 1000);
        }

        // (user decision 10.09.2026 "rate limit enforcement we leave to SubDL...
        // meanwhile we continue at the steered rate"): the base interval IS the steered
        // rate (3600s / rate). Floor 1 s (API friendliness), no upper clamp.
        return Math.Max(3_600_000 / TransfersPerHour, 1000);
    }

    /// <summary>
    /// F-M954: the spacing between two real transfers WITHOUT jitter — exactly the configured rate
    /// (3600/rate; at 500/h that is 7.2 s). Operator instruction 10.12.2026, verbatim: "And the download
    /// rate limit similarly. Current download started minus last download finished, and if time is still
    /// left, the rest of the transfer — currently 500/h — should be waited for." The slot
    /// (<see cref="WaitForTransferSlotAsync"/>) uses THIS value: the jitter belongs on the
    /// small offsets, not on the promise the operator sets.
    /// </summary>
    /// <returns>The spacing in milliseconds, never below one second.</returns>
    public int TransferIntervalMs() => Math.Max(3_600_000 / Math.Max(TransfersPerHour, 1), 1000);

    /// <summary>
    /// F-M26: pause between two REAL transfers (upload→upload, download→download): the
    /// steered interval (3600/rate), randomised by ±30 %. Since F-M954 the jitter applies only to
    /// the small offsets; the transfer slot itself uses <see cref="TransferIntervalMs"/>.
    /// </summary>
    /// <returns>Delay in milliseconds.</returns>
    public int TransferPauseMs()
    {
        int baseMs = Math.Max(3_600_000 / Math.Max(TransfersPerHour, 1), 1000);

        // ±30 % around the base pause (F-M26 band). Random.Shared is thread-safe, so the
        // rhythm needs no lock of its own.
        return (int)(baseMs * (Random.Shared.NextDouble() * 0.6 + 0.7));
    }

    /// <summary>
    /// F-M310: milliseconds of audio alignment not yet credited against the transfer rhythm.
    /// Written on the thread that measured a fit, read at the next pause.
    /// </summary>
    private long _fitMsPending;

    /// <summary>
    /// F-M310: books the duration of one audio alignment. The alignment runs AFTER a subtitle was
    /// downloaded and BEFORE the next real download, so it sits inside a transfer pause that was
    /// sized for a download only — the rhythm was charging the run for time it spent correcting,
    /// not transferring. Nothing is banked: the credit can only bring the NEXT pause down.
    /// </summary>
    /// <param name="ms">Measured milliseconds. Zero and negative values are ignored.</param>
    public void AddFitMs(long ms)
    {
        if (ms <= 0)
        {
            return;
        }

        // Interlocked although both pipelines walk their items sequentially today: the limiter is
        // shared across the directions, and "sequential" is a property of the caller, not of this
        // class — assuming it here would make the arithmetic silently wrong the day it changes.
        System.Threading.Interlocked.Add(ref _fitMsPending, ms);
    }

    /// <summary>
    /// F-M310: the pause before a real transfer, less the alignment time booked since the last
    /// one. Floor 0: the plugin never waits a negative time, and an alignment longer than the
    /// pause simply means no further wait. The credit is CONSUMED here — taking it twice would
    /// shrink two pauses for one alignment.
    /// </summary>
    /// <returns>Delay in milliseconds, never below zero.</returns>
    public int TransferPauseMsLessFit()
    {
        int pause = TransferPauseMs();

        // Exchange, not read-then-clear: two concurrent readers must not both spend the same
        // credit, which is exactly what the two-call form would allow.
        long credit = System.Threading.Interlocked.Exchange(ref _fitMsPending, 0);

        return (int)Math.Max(0, pause - credit);
    }

    // ---- F-M594: the rhythm as a slot before the transfer ------------------------------------
    //
    // Operator instruction 18.11.2026: "Can the time difference since the last
    // download/upload end be measured and the pause adjusted exactly? Then the
    // download/upload rate limit pause would have to sit exactly before the
    // upload/download that actually happens." Until here the pause was waited out
    // BLINDLY after a transfer (TransferPauseMs/TransferPauseMsLessFit); extraction, gate checks and
    // preparation of the next track came on top. Measured on 18.11.2026 at 600/h:
    // configured 6 s, actually 8.2 s per track by wall clock (about 440/h). Now the
    // class keeps a time anchor: the end of the last REAL transfer. Before the next transfer
    // only the DIFFERENCE to the target (anchor + interval) is waited — preparation time is
    // thus part of the pause instead of an extra, and the configured rate is the actual
    // rate, as long as preparation takes less than the interval.
    //
    // The anchor is STATIC: upload and download share `UploadsPerHour` (one field, one
    // rate), so they also share the anchor — otherwise each direction would pay its own
    // rhythm and the sum would sit above the setting. It counts only REAL transfers
    // (F-M547/F-M589): a track without a transfer does not set it, so the next one starts
    // without waiting.

    /// <summary>F-M594: end of the last real transfer, shared process-wide (upload + download).</summary>
    private static DateTime _lastTransferDoneUtc = DateTime.MinValue;

    /// <summary>F-M594: lock around the anchor — a track's sources run in parallel.</summary>
    private static readonly object _slotLock = new();

    /// <summary>
    /// F-M594: waits until the next transfer slot is reached. The target is
    /// "end of the last transfer + interval (3600/rate, ±30 %)"; only the
    /// difference is waited. Without an anchor (first transfer, or the last one is long past) nothing
    /// waits — the rate is a ceiling, not a metronome that catches up on idle time.
    /// </summary>
    /// <param name="ct">Cancellation of the run.</param>
    /// <returns>F-M954: the time actually waited (zero when the slot was already reached).</returns>
    public async Task<TimeSpan> WaitForTransferSlotAsync(CancellationToken ct)
    {
        // F-M954: the target is the configured rate without jitter — at 500/h seven seconds and
        // two hundred milliseconds, not scattered between 5.0 and 9.4 s.
        int interval = TransferIntervalMs();
        DateTime anchor;
        lock (_slotLock)
        {
            anchor = _lastTransferDoneUtc;
        }

        if (anchor == DateTime.MinValue)
        {
            return TimeSpan.Zero;
        }

        TimeSpan warten = anchor.AddMilliseconds(interval) - DateTime.UtcNow;
        if (warten <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        await Task.Delay(warten, ct).ConfigureAwait(false);
        return warten;
    }

    /// <summary>
    /// F-M594: sets the anchor to NOW — after a transfer that really moved bytes.
    /// A track that transfers nothing (skip, gate, failure without response) does NOT call this;
    /// it must not punish the rhythm (F-M547/F-M589).
    /// </summary>
    public void MarkTransferDone()
    {
        lock (_slotLock)
        {
            _lastTransferDoneUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Waits one bare-call pause. This is the whole throttle now — it cannot fail, because
    /// there is no bucket left to run dry (F-M20).
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes after the pause.</returns>
    public Task PauseAsync(CancellationToken ct) => Task.Delay(InterCallPauseMs(), ct);
}
