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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Pipeline;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// F-M684: the counters of ONE source — fetches, pages, failures (separated by kind), last success,
/// last error including reason. They live in process memory and are never persisted.
/// <para>
/// WHY NOT DERIVED FROM THE LOG. A counter that only arises from scanning a log file
/// is not a measurement but a second reading of the same lines — and it is missing exactly
/// when the log is switched off. These counters count where it happens: the request to a source
/// is counted by the live channel of the clients (<see cref="SourceTraffic.NoteTrace"/>), the task of the boundary by the wrapper
/// (<see cref="SourceTraffic.EngineScope"/>), and an unreadable settings file is counted by
/// <see cref="SourceTraffic.NoteConfigFault"/>.
/// </para>
/// <para>
/// WHY A TASK STILL COUNTS ONLY ONCE. F-M682 says: the boundary counts TASKS, not requests.
/// While a task runs (<see cref="SourceTraffic.EngineScope"/>), the request lines of its engine are therefore
/// not counted a second time — otherwise the summary line would hold the sum of tasks and their
/// requests.
/// </para>
/// </summary>
public sealed class SourceCounter
{
    private readonly object _gate = new();

    /// <summary>Initializes a new instance of the <see cref="SourceCounter"/> class.</summary>
    /// <param name="key">The source key.</param>
    public SourceCounter(string key)
    {
        Key = key;
        StartedUtc = DateTime.UtcNow;
    }

    /// <summary>Gets the source key.</summary>
    public string Key { get; }

    /// <summary>Gets when the counting of this run began (for the duration of the summary line).</summary>
    public DateTime StartedUtc { get; private set; }

    /// <summary>Gets the fetches: requests to the source (at the boundary: one per task).</summary>
    public int Requests { get; private set; }

    /// <summary>Gets the tasks of the boundary (search, fetch, send, report).</summary>
    public int Tasks { get; private set; }

    /// <summary>Gets the answers that delivered a page/file.</summary>
    public int Pages { get; private set; }

    /// <summary>Gets the failures in total (sum of the kinds).</summary>
    public int Errors { get; private set; }

    /// <summary>Gets the failures due to a brake of the source (429).</summary>
    public int RateLimited { get; private set; }

    /// <summary>Gets the failures due to access (401/403, missing key, unreadable source file).</summary>
    public int AuthFailed { get; private set; }

    /// <summary>Gets the failures due to the network (5xx, timeout, no answer).</summary>
    public int NetworkFailed { get; private set; }

    /// <summary>
    /// F-M685: the "busy" answers (429, hourly cap) — a SEPARATE counter, apart from the
    /// failures. A brake is not a fault: it says "try again later", and whoever counted it among the
    /// errors turned a waiting time into a defect.
    /// </summary>
    public int Busy { get; private set; }

    /// <summary>F-M685: the waiting time of the last brake seen, in seconds, or null.</summary>
    public int? LastBusySeconds { get; private set; }

    /// <summary>Gets the refusals of the source including reason.</summary>
    public int Rejected { get; private set; }

    /// <summary>Gets the requests without a search basis.</summary>
    public int NoSearchBase { get; private set; }

    /// <summary>Gets the entries the source does not know (any more).</summary>
    public int NotFound { get; private set; }

    /// <summary>Gets the unreadable/broken settings files of this source.</summary>
    public int ConfigFailed { get; private set; }

    /// <summary>Gets the time of the last success, or null.</summary>
    public DateTime? LastSuccessUtc { get; private set; }

    /// <summary>Gets the time of the last error, or null.</summary>
    public DateTime? LastFailureUtc { get; private set; }

    /// <summary>Gets the short reason of the last error, or null.</summary>
    public string? LastFailureReason { get; private set; }

    /// <summary>F-M684: resets the counting of this run and starts the clock again.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            Requests = 0;
            Tasks = 0;
            Pages = 0;
            Errors = 0;
            RateLimited = 0;
            AuthFailed = 0;
            NetworkFailed = 0;
            Busy = 0;
            LastBusySeconds = null;
            Rejected = 0;
            NoSearchBase = 0;
            NotFound = 0;
            ConfigFailed = 0;
            LastSuccessUtc = null;
            LastFailureUtc = null;
            LastFailureReason = null;
            StartedUtc = DateTime.UtcNow;
        }
    }

    /// <summary>F-M684: counts a request to the source.</summary>
    public void CountRequest()
    {
        lock (_gate)
        {
            Requests++;
        }
    }

    /// <summary>F-M684: counts a task of the boundary — and the request it costs at least.</summary>
    public void CountTask()
    {
        lock (_gate)
        {
            Tasks++;
            Requests++;
        }
    }

    /// <summary>F-M684: counts an answer that delivered a page/file.</summary>
    public void CountPage()
    {
        lock (_gate)
        {
            Pages++;
            LastSuccessUtc = DateTime.UtcNow;
        }
    }

    /// <summary>F-M684: counts a failure including kind and reason.</summary>
    /// <param name="kind">The kind of the error.</param>
    /// <param name="reason">The short reason, or null.</param>
    public void CountFault(SourceFault kind, string? reason)
    {
        lock (_gate)
        {
            switch (kind)
            {
                case SourceFault.RateLimited:
                    RateLimited++;
                    break;
                case SourceFault.AuthFailed:
                    AuthFailed++;
                    break;
                case SourceFault.Transient:
                    NetworkFailed++;
                    break;
                case SourceFault.Rejected:
                    Rejected++;
                    break;
                case SourceFault.NoSearchBase:
                    NoSearchBase++;
                    break;
                case SourceFault.NotFound:
                    NotFound++;
                    break;
                default:
                    break;
            }

            // NotFound is no failure of the network: the entry is gone, the source has answered.
            if (kind != SourceFault.NotFound)
            {
                Errors++;
                LastFailureUtc = DateTime.UtcNow;
                LastFailureReason = Short(reason);
            }
        }
    }

    /// <summary>
    /// F-M685: counts a brake — as its own counter, NOT as a failure, with the waiting time stated.
    /// </summary>
    /// <param name="retryAfterSeconds">The waiting time, if the source named one.</param>
    public void CountBusy(int? retryAfterSeconds)
    {
        lock (_gate)
        {
            Busy++;
            LastBusySeconds = retryAfterSeconds;
        }
    }

    /// <summary>
    /// F-M685: counts the outcome of a writing task. The mapping sits here ONCE, so that
    /// sending and reporting put the same number into the same pots.
    /// </summary>
    /// <param name="ausgang">The one outcome.</param>
    /// <param name="reason">The plain text of the source, when it names one.</param>
    /// <param name="retryAfterSeconds">The waiting time on "busy", when the source names one.</param>
    public void CountOutcome(SourceOutcome ausgang, string? reason, int? retryAfterSeconds)
    {
        switch (ausgang)
        {
            case SourceOutcome.Accepted:
                CountPage();
                break;

            case SourceOutcome.Rejected:
                CountFault(SourceFault.Rejected, reason);
                break;

            case SourceOutcome.Busy:
                CountBusy(retryAfterSeconds);
                break;

            case SourceOutcome.Failed:
                CountFault(SourceFault.Transient, reason);
                break;

            default:
                break;
        }
    }

    /// <summary>F-M684: counts an unreadable settings file of this source.</summary>
    /// <param name="reason">The plain-text reason from <see cref="SourceSettings.Problem"/>.</param>
    public void CountConfigFault(string? reason)
    {
        lock (_gate)
        {
            ConfigFailed++;
            Errors++;
            LastFailureUtc = DateTime.UtcNow;
            LastFailureReason = Short(reason);
        }
    }

    /// <summary>F-M684: the state as an immutable answer for the endpoint.</summary>
    /// <returns>The state.</returns>
    public SourceCountersView Snapshot()
    {
        lock (_gate)
        {
            return new SourceCountersView(
                Key,
                Requests,
                Tasks,
                Pages,
                Errors,
                RateLimited,
                AuthFailed,
                NetworkFailed,
                Rejected,
                NoSearchBase,
                NotFound,
                ConfigFailed,
                Busy,
                LastBusySeconds,
                LastSuccessUtc,
                LastFailureUtc,
                LastFailureReason,
                StartedUtc);
        }
    }

    /// <summary>A reason in one line: at most 160 characters, line breaks become spaces.</summary>
    /// <param name="reason">The reason.</param>
    /// <returns>The shortened reason, or null.</returns>
    private static string? Short(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return null;
        }

        string eine = reason.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return eine.Length <= 160 ? eine : eine[..160] + "…";
    }
}

/// <summary>
/// F-M684: the state of the counters of ONE source as the endpoint serves it — numbers, timestamps and
/// a short reason. No secret, no file content: the reason is the plain-text hint that
/// <see cref="SourceSettings.Problem"/> carries, and it names kind and cause, never a value.
/// </summary>
/// <param name="Key">The source key.</param>
/// <param name="Requests">Fetches (requests to the source).</param>
/// <param name="Tasks">Tasks of the boundary.</param>
/// <param name="Pages">Answers with content.</param>
/// <param name="Errors">Failures in total.</param>
/// <param name="RateLimited">Failures due to a brake.</param>
/// <param name="AuthFailed">Failures due to access.</param>
/// <param name="NetworkFailed">Failures due to the network.</param>
/// <param name="Rejected">Refusals including reason.</param>
/// <param name="NoSearchBase">Requests without a search basis.</param>
/// <param name="NotFound">Entries the source no longer knows.</param>
/// <param name="ConfigFailed">Unreadable settings files.</param>
/// <param name="Busy">F-M685: "busy" answers (own counter, not among the errors).</param>
/// <param name="LastBusySeconds">F-M685: the waiting time of the last brake in seconds, or null.</param>
/// <param name="LastSuccessUtc">Time of the last success.</param>
/// <param name="LastFailureUtc">Time of the last error.</param>
/// <param name="LastFailureReason">Short reason of the last error.</param>
/// <param name="StartedUtc">Start of the counting.</param>
public sealed record SourceCountersView(
    string Key,
    int Requests,
    int Tasks,
    int Pages,
    int Errors,
    int RateLimited,
    int AuthFailed,
    int NetworkFailed,
    int Rejected,
    int NoSearchBase,
    int NotFound,
    int ConfigFailed,
    int Busy,
    int? LastBusySeconds,
    DateTime? LastSuccessUtc,
    DateTime? LastFailureUtc,
    string? LastFailureReason,
    DateTime StartedUtc);

/// <summary>
/// F-M684: the counters of all sources and the summary line of a run. A source that was not
/// asked appears with zeros — that is the statement "not asked", not "no entry".
/// <para>
/// The table is static because the requests come from three clients and four tasks and the
/// endpoint must be able to read them without a run. That is permissible because there is only ONE run
/// per process (the global run lock, F-M94h): two runs cannot reset each other's numbers.
/// </para>
/// </summary>
public static class SourceTraffic
{
    private static readonly ConcurrentDictionary<string, SourceCounter> Table = new(StringComparer.Ordinal);

    /// <summary>F-M684: counting runs as long as a task of the boundary runs (see <see cref="SourceTraffic.EngineScope"/>).</summary>
    private static readonly AsyncLocal<int> EngineDepth = new();

    /// <summary>Gets the sources of this build — the same keys as in the inventory (F-M933).</summary>
    public static IReadOnlyList<string> KnownKeys { get; } =
        new[] { "subsource", "subdl", "subf2m", "addic7ed", "tvsubtitles", "yts", "moviesubtitles", "wyzie", "os" };

    /// <summary>F-M684: the counter of ONE source; it is created on first access with zeros.</summary>
    /// <param name="key">The source key.</param>
    /// <returns>The counter.</returns>
    public static SourceCounter For(string? key)
        => Table.GetOrAdd(string.IsNullOrWhiteSpace(key) ? "?" : key, k => new SourceCounter(k));

    /// <summary>
    /// F-M1170: the sources that ran into their client timeout in THIS run. Operator order 25.12.2026:
    /// a source that no longer answers goes out for the rest of the run, the remaining sources carry
    /// the run to its end — and only when every upload-enabled source is out does the run end.
    /// </summary>
    private static readonly HashSet<string> OutForRun = new(StringComparer.Ordinal);

    private static readonly object OutForRunLock = new();

    /// <summary>
    /// F-M1170: marks one source as out for the rest of the run. Called where the timeout happens
    /// (the audited send), read where the run decides whom to ask.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <returns><c>true</c> when the source was not out yet.</returns>
    public static bool MarkOutForRun(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        lock (OutForRunLock)
        {
            return OutForRun.Add(key);
        }
    }

    /// <summary>F-M1170: whether the source is out for the rest of the current run.</summary>
    /// <param name="key">The source key.</param>
    /// <returns><c>true</c> when it is out.</returns>
    public static bool IsOutForRun(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        lock (OutForRunLock)
        {
            return OutForRun.Contains(key);
        }
    }

    /// <summary>F-M1170: the sources that are out in this run, in the order they dropped out.</summary>
    /// <returns>The keys.</returns>
    public static IReadOnlyList<string> OutsOfRun()
    {
        lock (OutForRunLock)
        {
            return OutForRun.ToList();
        }
    }

    /// <summary>
    /// F-M684: start of a run — the counters of the named sources stand at zero and the clock runs.
    /// Sources that are not named keep their state. F-M1170: the out-list of the previous run is
    /// cleared here, a new run asks the failed sources again.
    /// </summary>
    /// <param name="keys">The sources of this run.</param>
    public static void BeginRun(IEnumerable<string>? keys)
    {
        lock (OutForRunLock)
        {
            OutForRun.Clear();
        }

        foreach (string key in keys ?? KnownKeys)
        {
            For(key).Reset();
        }
    }

    /// <summary>F-M684: begins the scope of ONE task — while it runs, the request lines of
    /// its engine are not counted a second time.</summary>
    /// <param name="key">The source key.</param>
    /// <returns>A scope that ends on leaving (using).</returns>
    public static IDisposable EngineScope(string key)
    {
        For(key).CountTask();
        EngineDepth.Value++;
        return new DepthScope();
    }

    /// <summary>
    /// F-M684: a line of the live channel of the clients ("API call …", "API response … → 200") — the
    /// network work of a source, counted at the moment of the request. Unknown lines and requests to
    /// foreign addresses are not counted; while a task runs, the boundary counts itself.
    /// </summary>
    /// <param name="traceLine">The line of the channel.</param>
    public static void NoteTrace(string? traceLine)
    {
        if (string.IsNullOrWhiteSpace(traceLine) || EngineDepth.Value > 0)
        {
            return;
        }

        bool anfrage = traceLine.StartsWith("API call ", StringComparison.Ordinal);
        bool antwort = traceLine.StartsWith("API response ", StringComparison.Ordinal);
        if (!anfrage && !antwort)
        {
            return;
        }

        string? key = KeyForUrl(FirstUrl(traceLine));
        if (key is null)
        {
            return;
        }

        SourceCounter zaehler = For(key);
        if (anfrage)
        {
            zaehler.CountRequest();
            return;
        }

        int status = TrailingStatus(traceLine);
        if (status is >= 200 and < 400)
        {
            zaehler.CountPage();
            return;
        }

        zaehler.CountFault(FaultOfStatus(status), status == 0 ? "keine Antwort" : "HTTP " + status.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>F-M684: an answer of the boundary (task finished) — success or error, depending on the answer.</summary>
    /// <param name="key">The source key.</param>
    /// <param name="fault">The error, or null on success.</param>
    public static void NoteAnswer(string key, SourceFaultInfo? fault)
    {
        SourceCounter zaehler = For(key);
        if (fault is null)
        {
            zaehler.CountPage();
            return;
        }

        zaehler.CountFault(fault.Kind, fault.Reason);
    }

    /// <summary>
    /// F-M685: the outcome of a send task — accepted, rejected, busy or failed.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <param name="answer">The answer of the boundary.</param>
    public static void NoteSendAnswer(string key, SourceSendAnswer answer)
        => For(key).CountOutcome(answer.Outcome, answer.Reason, answer.RetryAfterSeconds);

    /// <summary>
    /// F-M685: the outcome of a report task — the same four values, the same counters.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <param name="answer">The answer of the boundary.</param>
    public static void NoteReportAnswer(string key, SourceReportAnswer answer)
        => For(key).CountOutcome(answer.Outcome, answer.Reason, answer.RetryAfterSeconds);

    /// <summary>F-M684: an unreadable settings file of ONE source.</summary>
    /// <param name="key">The source key.</param>
    /// <param name="reason">The plain-text reason.</param>
    public static void NoteConfigFault(string key, string? reason) => For(key).CountConfigFault(reason);

    /// <summary>F-M684: the state of all known sources, for the endpoint.</summary>
    /// <returns>One entry per source, in the order of <see cref="KnownKeys"/>.</returns>
    public static IReadOnlyList<SourceCountersView> Snapshot()
        => KnownKeys.Select(k => For(k).Snapshot()).ToList();

    /// <summary>
    /// F-M684: the summary line PER SOURCE at the end of a run — <c>SubDL: 38 Aufrufe, 2 Seiten, 0 Fehler,
    /// 41 s</c> (the log template itself stays German). It stands on Normal (Information), so it appears at every server level, and it
    /// is written even when the run aborts: then with the state up to the abort.
    /// </summary>
    /// <param name="logger">The logger of the run.</param>
    /// <param name="keys">The sources of this run; null means "all known".</param>
    public static void WriteSummary(ILogger? logger, IEnumerable<string>? keys = null)
    {
        foreach (string key in keys ?? KnownKeys)
        {
            SourceCountersView stand = For(key).Snapshot();
            long sekunden = (long)Math.Max(0, (DateTime.UtcNow - stand.StartedUtc).TotalSeconds);
            string auftraege = stand.Tasks > 0
                ? " (" + stand.Tasks.ToString(CultureInfo.InvariantCulture) + " Aufträge)"
                : string.Empty;

            // F-M685: "busy" is its own item in the line — separate from the errors and
            // with the waiting time the source named last.
            string beschaeftigt = stand.Busy > 0
                ? " (" + (stand.LastBusySeconds?.ToString(CultureInfo.InvariantCulture) ?? "?") + " s zuletzt)"
                : string.Empty;

            LogUtil.Normal(
                logger,
                "{Source}: {Calls} Aufrufe, {Pages} Seiten, {Errors} Fehler, {Busy} beschäftigt{BusySeconds}, {Seconds} s{Auftraege}",
                DisplayName(key),
                stand.Requests,
                stand.Pages,
                stand.Errors,
                stand.Busy,
                beschaeftigt,
                sekunden,
                auftraege);
        }
    }

    /// <summary>F-M684: the display name of a source for the summary line.</summary>
    /// <param name="key">The source key.</param>
    /// <returns>The name as the operator writes it.</returns>
    public static string DisplayName(string key) => key switch
    {
        "subdl" => "SubDL.com",
        "tvsubtitles" => "tvsubtitles.net",
        "moviesubtitles" => "moviesubtitles.org",
        "os" => "opensubtitles.com",
        "subsource" => "subsource.net",
        "subf2m" => "subf2m.co",
        "wyzie" => "wyzie.io",
        _ => key,
    };

    /// <summary>F-M684: the source an address belongs to — or null for a foreign one.</summary>
    /// <param name="url">The address from a channel line.</param>
    /// <returns>The source key, or null.</returns>
    public static string? KeyForUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return null;
        }

        string host = uri.Host;
        if (host.EndsWith("subdl.com", StringComparison.OrdinalIgnoreCase))
        {
            return "subdl";
        }

        if (host.EndsWith("subf2m.co", StringComparison.OrdinalIgnoreCase))
        {
            return "subf2m";
        }

        if (host.EndsWith("wyzie.io", StringComparison.OrdinalIgnoreCase))
        {
            return "wyzie";
        }

        if (host.EndsWith("tvsubtitles.net", StringComparison.OrdinalIgnoreCase))
        {
            return "tvsubtitles";
        }

        if (host.EndsWith("moviesubtitles.org", StringComparison.OrdinalIgnoreCase))
        {
            return "moviesubtitles";
        }

        // The fourth source: the search runs on api.opensubtitles.com, the bytes come from
        // www.opensubtitles.com — both belong to the same source.
        if (host.EndsWith("opensubtitles.com", StringComparison.OrdinalIgnoreCase))
        {
            return "os";
        }

        // The fifth source: the interface sits on api.subsource.net, the pages themselves on
        // subsource.net — both belong to the same source.
        if (host.EndsWith("subsource.net", StringComparison.OrdinalIgnoreCase))
        {
            return "subsource";
        }

        return null;
    }

    /// <summary>The first address of a channel line.</summary>
    /// <param name="line">The line.</param>
    /// <returns>The address, or empty.</returns>
    private static string FirstUrl(string line)
    {
        foreach (string teil in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (teil.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                return teil;
            }
        }

        return string.Empty;
    }

    /// <summary>The status at the end of a response line (<c>→ 200</c>), or 0.</summary>
    /// <param name="line">The line.</param>
    /// <returns>The status, or 0 when none is readable.</returns>
    private static int TrailingStatus(string line)
    {
        int pfeil = line.LastIndexOf('→');
        string rest = pfeil >= 0 ? line[(pfeil + 1)..].Trim() : string.Empty;
        int ende = 0;
        while (ende < rest.Length && char.IsAsciiDigit(rest[ende]))
        {
            ende++;
        }

        return ende > 0 && int.TryParse(rest[..ende], NumberStyles.Integer, CultureInfo.InvariantCulture, out int status)
            ? status
            : 0;
    }

    /// <summary>The kind of an error from the HTTP status.</summary>
    /// <param name="status">The status, 0 when no answer came.</param>
    /// <returns>The kind.</returns>
    private static SourceFault FaultOfStatus(int status) => status switch
    {
        429 => SourceFault.RateLimited,
        401 or 403 => SourceFault.AuthFailed,
        _ => SourceFault.Transient,
    };

    private sealed class DepthScope : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done)
            {
                return;
            }

            _done = true;
            EngineDepth.Value--;
        }
    }
}
