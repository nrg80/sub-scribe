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
using System.Globalization;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Subsource;

/// <summary>
/// F-M830 — the special case of this one source: it names its limit in every answer itself
/// (<c>x-ratelimit-window</c> and <c>x-ratelimit-reset</c>), so it can be waited out instead
/// of being thrown away. Operator instruction 30.11.2026: "per minute wait plus 0.1 to 0.25
/// seconds, per hour wait plus 30 to 90 seconds, daily wait plus 30..300 minutes" and
/// "That is a special case for subsource".
/// <para>
/// Per window the rule is: wait until the reset, then append a <b>freshly rolled</b> extra. The
/// extra is never stored and is drawn anew on every event (cryptographically, like the fire of the
/// collector) — it is the buffer against the shared clock of all users, not a second limit.
/// </para>
/// <para>
/// No contradiction to F-M829: an exhausted fetch quota still throws this engine out of
/// the chain. Waiting happens exclusively on a <i>window limit</i> of the interface.
/// </para>
/// </summary>
public static class SubsourceBackoff
{
    /// <summary>Minute window in seconds (measured: <c>window: 60</c>).</summary>
    public const int MinuteWindowSeconds = 60;

    /// <summary>Hour window in seconds (docs: 1,800 requests per hour).</summary>
    public const int HourWindowSeconds = 3600;

    /// <summary>Day window in seconds (docs: 7,200 requests per day).</summary>
    public const int DayWindowSeconds = 86_400;

    /// <summary>
    /// Lower extra in the minute window (3 s). Operator announcement 01.12.2026: "Minute quota exceeded: wait
    /// until reset plus 3 plus 5 seconds".
    /// </summary>
    public static readonly TimeSpan MinuteLow = TimeSpan.FromSeconds(3);

    /// <summary>Upper extra in the minute window (0.25 s).</summary>
    public static readonly TimeSpan MinuteHigh = TimeSpan.FromSeconds(5);

    /// <summary>
    /// F-M898 (operator instruction 04.12.2026: "Ran into the hour limit at 14:38 -&gt; recovery at 16:05
    /// to 16:35… flat according to this policy, without evaluating the reported time at the hour quota"):
    /// lower extra in the hour window — the fixed 5 minutes, counted from the hour after next.
    /// The minute window is still waited out (3..5 s, F-M830).
    /// </summary>
    public static readonly TimeSpan HourLow = TimeSpan.FromMinutes(5);

    /// <summary>F-M898: upper extra in the hour window — 5 minutes plus up to 30 minutes jitter = 35.</summary>
    public static readonly TimeSpan HourHigh = TimeSpan.FromMinutes(35);

    /// <summary>
    /// F-M880 (operator instruction 02.12.2026: "Jitter for ss please sufficiently at 15 to 45 minutes
    /// choose. Jitter for os and subdl stays at 30..300 minutes"): lower extra of the fifth source.
    /// </summary>
    public static readonly TimeSpan DayLow = TimeSpan.FromMinutes(15);

    /// <summary>F-M880: upper extra of the fifth source (45 min) — os and subdl keep 30..300.</summary>
    public static readonly TimeSpan DayHigh = TimeSpan.FromMinutes(45);

    /// <summary>
    /// The extra for a window. Pure arithmetic, so that it stays checkable: <paramref name="dice"/>
    /// is a number from <c>[0,1)</c> as <see cref="Dice"/> delivers it.
    /// </summary>
    /// <param name="windowSeconds">The window from <c>x-ratelimit-window</c>, in seconds.</param>
    /// <param name="dice">A random number from <c>[0,1)</c>.</param>
    /// <returns>The extra; for an unknown window that of the day (the longest case).</returns>
    public static TimeSpan OffsetFor(int windowSeconds, double dice)
    {
        double anteil = Math.Clamp(dice, 0d, 0.999_999_9d);

        // A window that the source does not name is the longest case — not the shortest. Whoever guesses
        // here comes back twenty seconds later and gets the same 429.
        if (windowSeconds > 0 && windowSeconds <= MinuteWindowSeconds)
        {
            return Zugabe(MinuteLow, MinuteHigh, anteil);
        }

        // Operator announcement 01.12.2026: only the minute window is waited out ("wait until reset plus 3
        // plus 5 seconds"). Nobody waits out an hour or day window — the source drops out of
        // the chain for the rest of the run; the day budget sets its fire from DayRecoveryOffset.
        return TimeSpan.Zero;
    }

    // Until 04.12.2026 the rule was (F-M835): "Subsource hourly quota exceeded: does not participate in run, no
    // recovery fire." Since F-M898 the empty hour sets a fire — flat at the hour after next
    // plus 5 minutes plus up to 30 minutes of jitter, without reading the reported time. The ban
    // on participation remains: the source is absent for the rest of the run.

    /// <summary>
    /// F-M898: the rolled extra for the fire after an exhausted HOUR budget (5 to 35 min:
    /// the fixed 5 minutes plus up to 30 minutes of jitter), counted from the hour after next.
    /// </summary>
    /// <param name="dice">A random number from <c>[0,1)</c>.</param>
    /// <returns>The extra.</returns>
    public static TimeSpan HourRecoveryOffset(double dice)
        => Zugabe(HourLow, HourHigh, Math.Clamp(dice, 0d, 0.999_999_9d));

    /// <summary>
    /// F-M898: the anchor of the hour fire — the hour after next in UTC. Operator instruction
    /// 04.12.2026: "Ran into the hour limit at 14:38 -&gt; recovery at 16:05 to 16:35… flat according to
    /// this policy, without evaluating the reported time at the hour quota" and before that "The next full
    /// hour is too tight". Example: 14:38 → next full hour 15:00 would be too tight, so 16:00 as anchor,
    /// plus 5 to 35 minutes = 16:05 to 16:35. The reported time is deliberately NOT evaluated here.
    /// </summary>
    /// <param name="clock">The clock of the plugin.</param>
    /// <returns>The point in time in UTC.</returns>
    public static DateTime HourRecoveryAnchor(TimeProvider clock) => NextFullHour(clock).AddHours(1);

    /// <summary>
    /// F-M898: the next full hour in UTC — building block of the hour anchor and emergency anchor for every
    /// answer that names no time at all.
    /// </summary>
    /// <param name="clock">The clock of the plugin.</param>
    /// <returns>The point in time in UTC.</returns>
    public static DateTime NextFullHour(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        DateTime jetzt = clock.GetUtcNow().UtcDateTime;
        return jetzt.Date.AddHours(jetzt.Hour + 1);
    }

    /// <summary>
    /// F-M898: the extra that belongs to an exhausted pot of this source — 5..35 min for the
    /// HOUR (5 fixed + up to 30 jitter), 15..45 min for the DAY (F-M880). <c>null</c> means: the general extra of the
    /// scheduler applies (30..300 min, F-M874) — for every other source and every other window.
    /// </summary>
    /// <param name="key">The key of the source.</param>
    /// <param name="window">The window from the answer (<c>hour</c>/<c>day</c>).</param>
    /// <returns>The bounds in minutes or <c>null</c>.</returns>
    public static (int Low, int High)? QuotaJitterMinutes(string? key, string? window)
    {
        if (!string.Equals(key, "subsource", StringComparison.Ordinal))
        {
            return null;
        }

        return string.Equals(window, "hour", StringComparison.Ordinal)
            ? ((int)HourLow.TotalMinutes, (int)HourHigh.TotalMinutes)
            : ((int)DayLow.TotalMinutes, (int)DayHigh.TotalMinutes);
    }

    /// <summary>
    /// F-M835/F-M880: the rolled extra for the fire after an exhausted DAY budget of the
    /// fifth source — 15 to 45 minutes (operator announcement 02.12.2026: "Jitter for ss please sufficiently
    /// at 15 to 45 minutes choose. Jitter for os and subdl stays at 30..300 minutes").
    /// </summary>
    /// <param name="dice">A random number from <c>[0,1)</c>.</param>
    /// <returns>The extra.</returns>
    public static TimeSpan DayRecoveryOffset(double dice)
        => Zugabe(DayLow, DayHigh, Math.Clamp(dice, 0d, 0.999_999_9d));

    /// <summary>
    /// F-M835: the appointment of the fire after an exhausted DAY budget. The source names no
    /// deadline for the day (only <c>x-ratelimit-reset</c> of the minute window), so the next
    /// UTC midnight plus the rolled extra of 30 to 300 minutes applies.
    /// </summary>
    /// <param name="clock">The clock of the plugin.</param>
    /// <param name="dice">A random number from <c>[0,1)</c>.</param>
    /// <returns>The point in time in UTC.</returns>
    public static DateTime DayFireAt(TimeProvider clock, double dice)
    {
        ArgumentNullException.ThrowIfNull(clock);
        DateTime jetzt = clock.GetUtcNow().UtcDateTime;
        return jetzt.Date.AddDays(1) + DayRecoveryOffset(dice);
    }

    /// <summary>
    /// F-M835: is this window waited out? Only the minute window. Nobody waits out an hour or day window
    /// — the source pauses for the rest of the run, and the next anchor picks it up
    /// again (operator announcement 30.11.2026).
    /// </summary>
    /// <param name="windowSeconds">The window from <c>x-ratelimit-window</c>, in seconds.</param>
    /// <returns>True when waiting happens — that is, only for a minute window.</returns>
    public static bool WirdAusgesessen(int windowSeconds)
        => windowSeconds > 0 && windowSeconds <= MinuteWindowSeconds;

    /// <summary>
    /// The wait time for an event: until the reset (or until UTC midnight if the answer
    /// named no deadline) plus the rolled extra of the window.
    /// </summary>
    /// <param name="windowSeconds">The window of the answer, in seconds.</param>
    /// <param name="resetUtc">The deadline from <c>x-ratelimit-reset</c>, if the answer named one.</param>
    /// <param name="clock">The clock of the plugin.</param>
    /// <param name="dice">A random number from <c>[0,1)</c>.</param>
    /// <returns>The wait time, never negative.</returns>
    public static TimeSpan DelayFor(int windowSeconds, DateTime? resetUtc, TimeProvider clock, double dice)
    {
        ArgumentNullException.ThrowIfNull(clock);

        DateTime jetzt = clock.GetUtcNow().UtcDateTime;
        DateTime frist = resetUtc is { } genannt && genannt > jetzt
            ? genannt.ToUniversalTime()
            : jetzt.Date.AddDays(1); // Emergency anchor: the next UTC midnight

        TimeSpan wartezeit = frist - jetzt + OffsetFor(windowSeconds, dice);
        return wartezeit < TimeSpan.Zero ? TimeSpan.Zero : wartezeit;
    }

    /// <summary>
    /// Rolls a number from <c>[0,1)</c> — cryptographically, not from a shared generator: the
    /// extra should not be the same for two simultaneous calls.
    /// </summary>
    /// <returns>The random number.</returns>
    // F-M875 (operator question 01.12.2026: "Why is the hourly counter at zero but recovery at
    // 4am?"): the extra was rolled anew on EVERY answer, so that one and the same source named a
    // different appointment per query (measured: 00:32:08, 01:10:56, 04:26 — all from the same
    // situation). It is now rolled ONCE per installation and kept; the anchor per installation
    // is the same rule as with the maintenance anchor.
    private static TimeSpan? _dayOffsetOnce;

    /// <summary>
    /// F-M875: the extra of the day fire — rolled once per installation, fixed afterwards.
    /// </summary>
    /// <returns>The extra of 30 to 300 minutes.</returns>
    public static TimeSpan DayRecoveryOffsetOnce()
        => _dayOffsetOnce ??= DayRecoveryOffset(Dice());

    public static double Dice()
    {
        Span<byte> puffer = stackalloc byte[4];
        RandomNumberGenerator.Fill(puffer);
        uint wert = BitConverter.ToUInt32(puffer);
        return wert / 4_294_967_296d;
    }

    /// <summary>
    /// Reads the window from the header <c>x-ratelimit-window</c> — seconds, as the source
    /// writes them. A missing or unreadable value counts as a day window (F-M830: the longest case).
    /// </summary>
    /// <param name="windowHeader">The value of the header, or null.</param>
    /// <returns>The window in seconds.</returns>
    public static int WindowOf(string? windowHeader)
        => int.TryParse(windowHeader, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sekunden)
           && sekunden > 0
            ? sekunden
            : DayWindowSeconds;

    /// <summary>
    /// Sits out a window limit: waits until the reset plus extra and reports what it does. An
    /// aborted wait is not swallowed — the caller decides what happens
    /// with the run.
    /// </summary>
    /// <param name="quelle">The name of the source for the log.</param>
    /// <param name="windowSeconds">The window of the answer, in seconds.</param>
    /// <param name="resetUtc">The deadline of the answer, if it named one.</param>
    /// <param name="clock">The clock of the plugin.</param>
    /// <param name="logger">The logger, or null.</param>
    /// <param name="dice">The random number; null means: roll fresh.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The time actually waited.</returns>
    public static async Task<TimeSpan> WaitAsync(
        string quelle,
        int windowSeconds,
        DateTime? resetUtc,
        TimeProvider clock,
        ILogger? logger,
        double? dice,
        CancellationToken ct)
    {
        TimeSpan wartezeit = DelayFor(windowSeconds, resetUtc, clock, dice ?? Dice());
        logger?.LogWarning(
            "[Sub Scribe-Q] {Source} — Fenstergrenze {Window} s: {Minutes} min warten (Frist {Reset} UTC, F-M830).",
            quelle,
            windowSeconds.ToString(CultureInfo.InvariantCulture),
            Math.Round(wartezeit.TotalMinutes, 1).ToString("0.0", CultureInfo.InvariantCulture),
            (resetUtc ?? clock.GetUtcNow().UtcDateTime.Date.AddDays(1))
                .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));

        await Task.Delay(wartezeit, clock, ct).ConfigureAwait(false);
        return wartezeit;
    }

    /// <summary>The extra between two bounds, drawn linearly.</summary>
    /// <param name="low">The lower bound.</param>
    /// <param name="high">The upper bound.</param>
    /// <param name="anteil">A number from <c>[0,1)</c>.</param>
    /// <returns>The extra.</returns>
    private static TimeSpan Zugabe(TimeSpan low, TimeSpan high, double anteil)
        => low + TimeSpan.FromTicks((long)Math.Round((high - low).Ticks * anteil));
}
