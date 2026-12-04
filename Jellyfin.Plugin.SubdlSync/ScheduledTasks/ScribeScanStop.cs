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

namespace Jellyfin.Plugin.SubScribe.ScheduledTasks;

/// <summary>
/// F-M903 (measured 04.12.2026): a running scan stops when the host takes the plugin down.
/// <para>
/// The seeder carries no cancellation token, so a scan that was running when Jellyfin installed a
/// new plugin version and disposed the plugin went on for the rest of the library. From the first
/// item after the disposal on, every media-source read failed with
/// <c>ObjectDisposedException: Cannot access a disposed object. Object name: 'IServiceProvider'</c>
/// — 721 items in one minute on the measured box — and each of them silently dropped out of the
/// queue: the facts were never recorded, the language allocation never ran, so nothing was queued.
/// Lupin S04E01 sat in the library for that reason and only entered the queue on the next scan.
/// </para>
/// <para>
/// The remedy is a one-bit brake, not a token: <see cref="Signal"/> is set when the host disposes
/// the dispatcher (or when a scan sees the disposal symptom), and the two scan loops leave after
/// the item they are on. Items that were skipped this way are ordinary work for the next scan —
/// nothing is stamped as done.
/// </para>
/// </summary>
internal static class ScribeScanStop
{
    private static volatile bool _signalled;

    /// <summary>True once the host has started to take the plugin down.</summary>
    internal static bool IsSignalled => _signalled;

    /// <summary>The host is going away: the current scan must not start another item.</summary>
    internal static void Signal() => _signalled = true;

    /// <summary>A new dispatcher is up (plugin load or restart) — the brake is released.</summary>
    internal static void Reset() => _signalled = false;

    /// <summary>
    /// True when the exception says the plugin's service provider is gone, i.e. the host is
    /// shutting down. Only that exact shape counts: a disposed FILE stream is a different name and
    /// stays an ordinary per-item failure.
    /// </summary>
    /// <param name="ex">The exception a per-item step threw.</param>
    /// <returns>True when the item failed because the host is going down.</returns>
    internal static bool HostIsGoingAway(System.Exception? ex)
        => ex is System.ObjectDisposedException disposed
           && string.Equals(disposed.ObjectName, "IServiceProvider", System.StringComparison.Ordinal);
}
