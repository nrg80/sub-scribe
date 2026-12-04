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
//
// T538 (F-M903): a scan that is still running when the host disposes the plugin must stop,
// instead of walking the rest of the library into a disposed service provider and dropping
// every one of those items out of the queue without a word.
//
// Measured 04.12.2026: the 12.4.2.10 install disposed the plugin mid-scan; 721 items produced
// "Cannot access a disposed object. Object name: 'IServiceProvider'" and none of them was queued.
// This suite drives the brake itself (values and the exception classification) and then proves
// the two call sites use it — the loop leaves, Dispose signals, a new dispatcher releases.
using System;
using System.IO;
using System.Reflection;
using Jellyfin.Plugin.SubScribe.ScheduledTasks;

string root = args.Length > 0 ? args[0] : Directory.GetCurrentDirectory();
int f = 0;

void Check(string label, bool ok, string detail)
{
    Console.WriteLine((ok ? "  [PASS] " : "  [FAIL] ") + label + (ok ? "" : " — " + detail));
    if (!ok) f++;
}

const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;

var assembly = typeof(ScribeSeeder).Assembly;
var brake = assembly.GetType("Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeScanStop", throwOnError: false);
Check("the brake is shipped inside the plugin assembly", brake != null, "type ScribeScanStop not found");

if (brake == null)
{
    Console.WriteLine("  [FAIL] cannot continue without the type");
    return 1;
}

var isSignalled = brake.GetProperty("IsSignalled", Any);
var signal = brake.GetMethod("Signal", Any);
var reset = brake.GetMethod("Reset", Any);
var hostGone = brake.GetMethod("HostIsGoingAway", Any);

Check("the brake exposes its state, its two setters and the classification",
    isSignalled != null && signal != null && reset != null && hostGone != null,
    string.Join(", ", isSignalled == null ? "-" : "state", signal == null ? "-" : "signal", reset == null ? "-" : "reset", hostGone == null ? "-" : "classify"));

if (isSignalled == null || signal == null || reset == null || hostGone == null)
{
    Console.WriteLine("  [FAIL] cannot continue without the members");
    return 1;
}

bool Signalled() => (bool)isSignalled.GetValue(null);
void Signal() => signal.Invoke(null, null);
void Reset() => reset.Invoke(null, null);
bool Going(Exception ex) => (bool)hostGone.Invoke(null, new object[] { ex });

Reset();
Check("a fresh process scans — the brake is released", !Signalled(), "signalled on start");

Signal();
Check("Dispose sets the brake", Signalled(), "still released after Signal()");

Signal();
Check("signalling twice stays one state, not a counter", Signalled(), "second Signal() changed the answer");

Reset();
Check("a new dispatcher releases the brake again", !Signalled(), "still signalled after Reset()");

Check("a disposed service provider is read as \"the host is going away\"",
    Going(new ObjectDisposedException("IServiceProvider")), "not recognised");

Check("a disposed FILE stream is NOT the host leaving",
    !Going(new ObjectDisposedException("FileStream")), "a per-file failure would stop the whole scan");

Check("an ordinary failure is never the host leaving",
    !Going(new IOException("disk gone")), "an IOException would stop the whole scan");

Check("no exception at all is not the host leaving", !Going(null), "null was read as shutdown");

// --- the call sites -------------------------------------------------------------------------
string seeder = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeSeeder.cs"));
string dispatcher = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeEventDispatcher.cs"));

int loopAt = seeder.IndexOf("ScribeScanStop.IsSignalled", StringComparison.Ordinal);
string loopWindow = loopAt < 0 ? string.Empty : seeder.Substring(loopAt, Math.Min(400, seeder.Length - loopAt));
int breakAt = loopWindow.IndexOf("break;", StringComparison.Ordinal);
int observeAt = loopWindow.IndexOf("ObserveEmbeddedFacts", StringComparison.Ordinal);

Check("the scan loop asks the brake", loopAt >= 0, "ScribeScanStop.IsSignalled is not consulted in ScribeSeeder");
Check("and leaves the loop", breakAt >= 0, "the guard has no break — it would only log");
Check("before an item is touched", breakAt >= 0 && (observeAt < 0 || breakAt < observeAt),
    "the break sits after the per-item work");

int disposeAt = dispatcher.IndexOf("public void Dispose()", StringComparison.Ordinal);
string disposeBody = disposeAt < 0 ? string.Empty : dispatcher.Substring(disposeAt, Math.Min(600, dispatcher.Length - disposeAt));
Check("Dispose signals the brake", disposeBody.Contains("ScribeScanStop.Signal()", StringComparison.Ordinal),
    "the host can dispose the plugin without the scan noticing");

int activeAt = dispatcher.IndexOf("Active.", StringComparison.Ordinal);
string activeBody = activeAt < 0 ? string.Empty : dispatcher.Substring(Math.Max(0, activeAt - 400), Math.Min(400, activeAt));
Check("a starting dispatcher releases it", activeBody.Contains("ScribeScanStop.Reset()", StringComparison.Ordinal),
    "a restart would stay braked forever");

Check("both per-item gates signal the brake when the provider is gone",
    CountOccurrences(seeder, "ScribeScanStop.HostIsGoingAway(ex)") >= 2,
    "found " + CountOccurrences(seeder, "ScribeScanStop.HostIsGoingAway(ex)") + ", expected 2");

Console.WriteLine(f == 0 ? "  shutdown: all checks passed" : "  shutdown: " + f + " check(s) failed");
return f == 0 ? 0 : 1;

static int CountOccurrences(string text, string needle)
{
    int count = 0, at = 0;
    while ((at = text.IndexOf(needle, at, StringComparison.Ordinal)) >= 0)
    {
        count++;
        at += needle.Length;
    }

    return count;
}
