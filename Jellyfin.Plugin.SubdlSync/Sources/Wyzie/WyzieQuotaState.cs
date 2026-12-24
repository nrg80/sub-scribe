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
using System.IO;
using System.Text.Json;

namespace Jellyfin.Plugin.SubScribe.Sources.Wyzie;

/// <summary>
/// F-M1137: the probe after an expired reset window, and the file that remembers it.
/// <para>
/// THE TRAP: <c>GET /usage</c> does not roll its day counter over at midnight — the counter moves when
/// the next BILLED request arrives (measured 22.12.2026: hours after the stated reset it still said
/// <c>balance 0</c>, <c>daily_used 1000</c>; one real search flipped it to <c>balance 999</c>). A client
/// that only reads <c>/usage</c> never triggers that rollover, so <c>Spent</c> sticks forever and the
/// source is out of every run.
/// </para>
/// <para>
/// THE RULE: a <c>Spent</c> is evidence up to its reset time, not beyond it. Once the reset is past and
/// the balance still reads zero, exactly ONE probe request is let through — and the file below records
/// WHICH reset window that probe belongs to, so a restart, a crash or ten further runs cannot repeat it.
/// A new window carries a new <c>reset_at</c>, and only then is another probe allowed.
/// </para>
/// </summary>
public static class WyzieQuotaState
{
    /// <summary>The name of the state file — the same shape as the other <c>*-state.json</c> files.</summary>
    public const string FileName = "wyzie-quota-state.json";

    /// <summary>What the engine may do with this source right now.</summary>
    public enum Entscheid
    {
        /// <summary>The pool has room; ask normally.</summary>
        Frei,

        /// <summary>No room, or the probe of this window is already spent; do not ask.</summary>
        Gesperrt,

        /// <summary>The reset is past and no probe of this window was made yet — one request may go.</summary>
        Probe,
    }

    /// <summary>What the file holds.</summary>
    public sealed class Zustand
    {
        /// <summary>
        /// Gets or sets the window the probe belongs to — the first second of the UTC DAY it was made in
        /// (unix seconds), not the provider's <c>reset_at</c> (F-M1156).
        /// </summary>
        public long Reset { get; set; }

        /// <summary>Gets or sets when that probe was allowed, ISO-8601 in UTC.</summary>
        public string ProbedAt { get; set; } = string.Empty;

        /// <summary>Gets or sets a value indicating whether the probe is owed but its answer has not come yet.</summary>
        public bool Pending { get; set; }
    }

    /// <summary>
    /// The window a probe belongs to: the first second of the UTC day it was made in, as unix seconds.
    /// <para>
    /// F-M1156: the window is the DAY, not <c>reset_at</c>. The provider writes <c>reset_at</c> forward to
    /// the NEXT midnight while the counter still shows the exhausted day (measured 24.12.2026 03:39 local:
    /// <c>balance 0</c>, <c>daily_used 1000</c>, <c>reset_at</c> = 25.12. 01:00, newest <c>days[]</c> entry
    /// 23.12.). A probe gated on <c>reset_at</c> never fires and the day is lost.
    /// </para>
    /// </summary>
    /// <param name="jetzt">The moment of the question.</param>
    /// <returns>The window mark of the day that contains <paramref name="jetzt"/>.</returns>
    public static long Fenster(DateTimeOffset jetzt)
    {
        DateOnly tag = DateOnly.FromDateTime(jetzt.UtcDateTime);
        return new DateTimeOffset(tag.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds();
    }

    /// <summary>
    /// The decision itself — pure, no file and no network, so the test bench can hand it cases.
    /// </summary>
    /// <param name="balance">The remaining requests as <c>/usage</c> reports them.</param>
    /// <param name="jetzt">The moment of the question.</param>
    /// <param name="held">Whether the key is on hold — that stays a hard block.</param>
    /// <param name="probeFenster">The day a probe was already made for, null when none was made.</param>
    /// <param name="probePending">Whether that probe is still owed (written, not yet sent).</param>
    /// <param name="letzterTag">The newest day in <c>days[]</c> — the day the counter belongs to.</param>
    /// <returns>Free, blocked, or allowed to probe once.</returns>
    public static Entscheid Entscheide(int balance, DateTimeOffset jetzt, bool held, long? probeFenster, bool probePending, DateOnly? letzterTag)
    {
        if (held)
        {
            return Entscheid.Gesperrt;
        }

        if (balance > 0)
        {
            return Entscheid.Frei;
        }

        // The counter names TODAY: the pool really is spent for this day, nothing to probe.
        DateOnly heute = DateOnly.FromDateTime(jetzt.UtcDateTime);
        if (letzterTag is { } tag && tag >= heute)
        {
            return Entscheid.Gesperrt;
        }

        // The counter stands on an older day: the rollover never happened because only /usage was read.
        // Exactly one billed request per day may go out and trigger it.
        // F-M1156: a marker that is still PENDING is an owed probe, not a spent one — reading the quota
        // row (admin page, status call) must not burn the day without a request ever leaving.
        if (probeFenster == Fenster(jetzt) && !probePending)
        {
            return Entscheid.Gesperrt;
        }

        return Entscheid.Probe;
    }

    /// <summary>The path of the state file inside the plugin's data folder.</summary>
    /// <param name="ordner">The data folder.</param>
    /// <returns>The full path.</returns>
    public static string PathFor(string ordner)
        => Path.Combine(ordner, FileName);

    /// <summary>
    /// Reads the state file. Anything unreadable counts as "no probe was made" — the probe is then
    /// allowed once, which is the harmless direction: one request, not a lost day.
    /// </summary>
    /// <param name="ordner">The data folder.</param>
    /// <returns>The state, never null.</returns>
    public static Zustand Lies(string ordner)
    {
        try
        {
            string pfad = PathFor(ordner);
            if (!File.Exists(pfad))
            {
                return new Zustand();
            }

            var gelesen = JsonSerializer.Deserialize<Zustand>(File.ReadAllText(pfad));
            return gelesen ?? new Zustand();
        }
        catch (IOException)
        {
            return new Zustand();
        }
        catch (UnauthorizedAccessException)
        {
            return new Zustand();
        }
        catch (JsonException)
        {
            return new Zustand();
        }
    }

    /// <summary>Writes the state file through a temporary file, so a crash never leaves half a sentence.</summary>
    /// <param name="ordner">The data folder.</param>
    /// <param name="zustand">What to remember.</param>
    public static void Schreib(string ordner, Zustand zustand)
    {
        try
        {
            string pfad = PathFor(ordner);
            string temp = pfad + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(zustand));
            File.Move(temp, pfad, overwrite: true);
        }
        catch (IOException)
        {
            // A failed write must not stop a run: the probe may then repeat once, which is cheap.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
