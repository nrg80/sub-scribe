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
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Pipeline;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// ST-34: the wrapper that speaks PER REQUEST. It sits between the run and the engine and does
/// three things without changing the answer: it writes one debug line per request (source, handle,
/// language, HI, duration, result), it writes a visible line per error case, and it counts the
/// request in <see cref="SourceTraffic"/>.
/// <para>
/// WHY A WRAPPER AND NOT FOUR LINES IN EVERY ENGINE. Three engines, four requests: in the engines
/// that would be twelve places building the same line — and the thirteenth, added by somebody later,
/// would be the one where it is missing. Here the line stands ONCE, every engine is passed through
/// it when the registry is built, and the run notices nothing: the wrapper passes capabilities and
/// fields through unchanged.
/// </para>
/// <para>
/// NO SECRET: the lines name source key, handle, language, HI, duration, size, result —
/// never bytes, never a key, never the URL together with the request. The reason of a refusal
/// comes from the boundary (<see cref="SourceFaultInfo.Reason"/>), and that is the source's plain
/// text, not its content.
/// </para>
/// </summary>
public sealed class AuditedSourceEngine : ISourceEngine
{
    private readonly ISourceEngine _inner;
    private readonly ILogger _logger;
    private readonly Configuration.LogLevelMode _mode;

    /// <summary>Initializes a new instance of the <see cref="AuditedSourceEngine"/> class.</summary>
    /// <param name="inner">The engine that does the work.</param>
    /// <param name="logger">The run's logger.</param>
    /// <param name="mode">
    /// ST-34: the LogMode of this run. Without it the wrapper resolved the switch only while writing
    /// — and a check without a running plugin instance would then never see a request line.
    /// </param>
    public AuditedSourceEngine(ISourceEngine inner, ILogger logger, Configuration.LogLevelMode mode = Configuration.LogLevelMode.Normal)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        _mode = mode;
    }

    /// <inheritdoc />
    public SourceCapabilities Capabilities => _inner.Capabilities;

    /// <inheritdoc />
    public IReadOnlyList<SourceField> Fields => _inner.Fields;

    /// <summary>Gets the wrapped engine — for checks and for callers that explicitly need it.</summary>
    public ISourceEngine Inner => _inner;

    /// <inheritdoc />
    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        string key = Key;
        string was = Beschreibung(request);

        SourceSearchAnswer response;
        long ms;
        using (SourceTraffic.EngineScope(key))
        {
            var uhr = Stopwatch.StartNew();
            try
            {
                response = await _inner.SearchAsync(request, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                uhr.Stop();
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} Search — the source did not answer: {Reason} (network)",
                    key, Short(ex.Message));
                SourceTraffic.NoteAnswer(key, SourceFaultInfo.Transient(ex.Message));
                throw;
            }

            ms = uhr.ElapsedMilliseconds;
        }

        SourceTraffic.NoteAnswer(key, response.Fault);
        LogUtil.Debug(
            _mode,
            _logger,
            "[Sub Scribe-Q] {Source} Search — {Was} → {Count} candidate(s) in {Ms} ms",
            key, was, response.Candidates.Count, ms);

        if (response.Fault is { } error)
        {
            Fault(key, "Search", error);
        }

        return response;
    }

    /// <inheritdoc />
    public async Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        string key = Key;

        SourceFetchAnswer response;
        long ms;
        using (SourceTraffic.EngineScope(key))
        {
            var uhr = Stopwatch.StartNew();
            try
            {
                response = await _inner.FetchAsync(request, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                uhr.Stop();
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} Fetch — the source did not answer: {Reason} (network)",
                    key, Short(ex.Message));
                SourceTraffic.NoteAnswer(key, SourceFaultInfo.Transient(ex.Message));
                throw;
            }

            ms = uhr.ElapsedMilliseconds;
        }

        SourceTraffic.NoteAnswer(key, response.Fault);
        LogUtil.Debug(
            _mode,
            _logger,
            "[Sub Scribe-Q] {Source} Fetch — handle {Handle}, episode {Episode}, member {Member} → {Bytes} byte in {Ms} ms (hash {Hash})",
            key,
            Short(request.Handle),
            request.Episode?.ToString(CultureInfo.InvariantCulture) ?? "-",
            string.IsNullOrWhiteSpace(request.MemberName) ? "-" : Short(request.MemberName),
            response.Bytes.Length,
            ms,
            response.ContentHash.Length >= 8 ? response.ContentHash[..8] : "-");

        if (response.Fault is { } error)
        {
            Fault(key, "Fetch", error);
        }

        return response;
    }

    /// <inheritdoc />
    public async Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        string key = Key;

        // "source cannot upload" is an error case the capability itself announces — it is
        // reported before the engine is even asked (the answer stays its own).
        if (!Capabilities.CanUpload)
        {
            _logger.LogWarning(
                "[Sub Scribe-Q] {Source} Send — this source cannot upload (CanUpload=false); the task is not sent.",
                key);
        }

        SourceSendAnswer response;
        long ms;
        using (SourceTraffic.EngineScope(key))
        {
            var uhr = Stopwatch.StartNew();
            try
            {
                response = await _inner.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                // ST-35 (operator order 25.12.2026: "all active sources must drop out, so that the
                // whole run is ended. Otherwise the sources that still work keep running"): a client
                // timeout is no verdict about the text and no reason to end the run. The source goes out
                // for the REST of this run, every other source keeps sending, and the caller gets a
                // plain "no answer" (outcome Failed, reason timeout) instead of an exception. Before,
                // this exception travelled up through the title ladder and the pack path — both have no
                // catch — and ended the whole run although the other sources were healthy (measured
                // 25.12.2026: a 90 s tvsubtitles timeout ended a run after 191 of 649 entries, 0 uploaded).
                uhr.Stop();
                SourceTraffic.MarkOutForRun(key);
                SourceTraffic.NoteAnswer(key, SourceFaultInfo.Transient(ex.Message));
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} did not answer within its client timeout — it stays out for the rest of "
                    + "this run, the other sources keep going (ST-35).",
                    key);
                return SourceSendAnswer.Failed("timeout");
            }
            catch (Exception ex)
            {
                uhr.Stop();
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} Send — the source did not answer: {Reason} (network)",
                    key, Short(ex.Message));
                SourceTraffic.NoteAnswer(key, SourceFaultInfo.Transient(ex.Message));
                throw;
            }

            ms = uhr.ElapsedMilliseconds;
        }

        SourceTraffic.NoteSendAnswer(key, response);
        LogUtil.Debug(
            _mode,
            _logger,
            "[Sub Scribe-Q] {Source} Send — {Umfang}, language {Language}, HI={Hi}, {Bytes} byte, {Target} → {Outcome} in {Ms} ms",
            key,
            request.AsPack
                ? "Container with " + request.Members.Count.ToString(CultureInfo.InvariantCulture) + " member(s)"
                : "single file " + Short(request.FileName),
            string.IsNullOrWhiteSpace(request.Language) ? "-" : request.Language,
            request.HearingImpaired ? "yes" : "no",
            request.Bytes.Length,
            Ziel(request.Target),
            Outcome(response.Outcome, response.RetryAfterSeconds),
            ms);

        Outcome(key, "Send", response.Outcome, response.Reason, response.RetryAfterSeconds);

        return response;
    }

    /// <inheritdoc />
    public async Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        string key = Key;

        if (!Capabilities.CanReport)
        {
            // : "the request is not sent" stood here as text, and it was sent
            // anyway — the warning fell through, the call ran on. Now it holds: no
            // answer, no request.
            _logger.LogWarning(
                "[Sub Scribe-Q] {Source} Report — this source has no reporting channel (CanReport=false); the task is not sent.",
                key);
            return SourceReportAnswer.Failed("this source has no reporting channel");
        }

        SourceReportAnswer response;
        long ms;
        using (SourceTraffic.EngineScope(key))
        {
            var uhr = Stopwatch.StartNew();
            try
            {
                response = await _inner.ReportAsync(request, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                uhr.Stop();
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} Report — the source did not answer: {Reason} (network)",
                    key, Short(ex.Message));
                SourceTraffic.NoteAnswer(key, SourceFaultInfo.Transient(ex.Message));
                throw;
            }

            ms = uhr.ElapsedMilliseconds;
        }

        SourceTraffic.NoteReportAnswer(key, response);
        LogUtil.Debug(
            _mode,
            _logger,
            "[Sub Scribe-Q] {Source} Report — entry {Remote}, kind {Kind} → {Outcome} in {Ms} ms",
            key,
            Short(request.RemoteId),
            request.Kind.ToString(),
            Outcome(response.Outcome, response.RetryAfterSeconds),
            ms);

        Outcome(key, "Report", response.Outcome, response.Reason, response.RetryAfterSeconds);

        return response;
    }

    private string Key => _inner.Capabilities.Key;

    /// <summary>
    /// ST-35: the visible line of one outcome. "Accepted" needs none — the debug line already
    /// says it; "refused", "busy" (WITH the wait time) and "failed" stand visibly on WRN,
    /// because they determine the next step.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <param name="request">The request (send, report).</param>
    /// <param name="outcome">The single outcome.</param>
    /// <param name="reason">The source's plain text, when it names one.</param>
    /// <param name="retryAfterSeconds">The wait time for "busy", when the source names one.</param>
    private void Outcome(string key, string request, SourceOutcome outcome, string? reason, int? retryAfterSeconds)
    {
        string shortReason = Short(reason);
        switch (outcome)
        {
            case SourceOutcome.Busy:
                // With a timestamp: the source names the wait time, and the run should say from
                // when it continues — a "429" without a time is a line nobody can plan with.
                DateTime ab = DateTime.UtcNow.AddSeconds(retryAfterSeconds ?? 0);
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} {Task} — busy: wait {Seconds} s, next attempt from {From:HH:mm:ss}Z ({Reason})",
                    key, request,
                    retryAfterSeconds?.ToString(CultureInfo.InvariantCulture) ?? "?",
                    ab,
                    shortReason);
                break;

            case SourceOutcome.Rejected:
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} {Task} — rejected: field rejected, the source rejected with reason ({Reason})",
                    key, request, shortReason);
                break;

            case SourceOutcome.Failed:
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} {Task} — failed: no verdict from the source ({Reason})",
                    key, request, reason);
                break;

            default:
                // Accepted: the source has accepted. That stands in the debug line; a warning here
                // would be a disturbance where there is none.
                break;
        }
    }

    /// <summary>
    /// ST-35: the outcome in one word for the request line — for "busy" together with the wait
    /// time, so that the line stays readable even without the WRN line.
    /// </summary>
    /// <param name="outcome">The single outcome.</param>
    /// <param name="retryAfterSeconds">The wait time, when the source named one.</param>
    /// <returns>The text.</returns>
    private static string Outcome(SourceOutcome outcome, int? retryAfterSeconds)
        => outcome switch
        {
            SourceOutcome.Accepted => "accepted",
            SourceOutcome.Rejected => "rejected",
            SourceOutcome.Busy => "busy ("
                + (retryAfterSeconds?.ToString(CultureInfo.InvariantCulture) ?? "unknown") + " s)",
            _ => "failed",
        };

    /// <summary>
    /// ST-34: the visible line of an error case. Four cases are explicitly required — no
    /// access/unreadable source file, rejected field, brake (with timestamp), no search basis —,
    /// and a network error belongs with them, because otherwise it reached the run only as a counter.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <param name="request">The request (search, fetch, send, report).</param>
    /// <param name="fault">The fault of the boundary.</param>
    private void Fault(string key, string request, SourceFaultInfo fault)
    {
        string reason = Short(fault.Reason);
        switch (fault.Kind)
        {
            case SourceFault.RateLimited:
                // With a timestamp: the source names the wait time, and the run should say from
                // when it continues — a "429" without a time is a line nobody can plan with.
                DateTime ab = DateTime.UtcNow.AddSeconds(fault.RetryAfterSeconds ?? 0);
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} {Task} — rate limited: wait {Seconds} s, next attempt from {From:HH:mm:ss}Z ({Reason})",
                    key, request,
                    fault.RetryAfterSeconds?.ToString(CultureInfo.InvariantCulture) ?? "?",
                    ab,
                    reason);
                break;

            case SourceFault.AuthFailed:
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} {Task} — no access or source file unreadable: {Reason}",
                    key, request, reason);
                break;

            case SourceFault.NoSearchBase:
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} {Task} — no search basis: the request carries nothing with which this source can search ({Reason})",
                    key, request, reason);
                break;

            case SourceFault.Rejected:
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} {Task} — field rejected: the source rejected with reason ({Reason})",
                    key, request, reason);
                break;

            case SourceFault.Transient:
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} {Task} — network: no usable answer ({Reason})",
                    key, request, reason);
                break;

            default:
                // NotFound: the entry is gone, the source has answered. A hint, not an alarm.
                LogUtil.Detail(
                    _mode,
                    _logger,
                    "[Sub Scribe-Q] {Source} {Task} — the source no longer knows the entry: {Reason}",
                    key, request, reason);
                break;
        }
    }

    /// <summary>The request in one line: what we know about the title, without a secret.</summary>
    /// <param name="request">The search request.</param>
    /// <returns>The text.</returns>
    private static string Beschreibung(SourceSearchRequest request)
    {
        string ids = "imdb=" + (string.IsNullOrWhiteSpace(request.ImdbId) ? "-" : request.ImdbId)
            + " tmdb=" + (string.IsNullOrWhiteSpace(request.TmdbId) ? "-" : request.TmdbId);
        string title = string.IsNullOrWhiteSpace(request.Name) ? "-" : Short(request.Name);
        string season = request.IsSeries
            ? " s" + (request.Season?.ToString(CultureInfo.InvariantCulture) ?? "?")
                + "e" + (request.Episode?.ToString(CultureInfo.InvariantCulture) ?? "*")
            : " (Film)";
        string languages = request.Languages.Count == 0 ? "all" : string.Join(",", request.Languages);
        string hi = request.HearingImpaired switch { true => "yes", false => "no", null => "any" };
        string pack = request.WantsPack ? ", container requested" : string.Empty;
        return ids + " " + title + season + " languages=" + languages + " hi=" + hi + pack;
    }

    /// <summary>The target of a submission in one line.</summary>
    /// <param name="target">The target.</param>
    /// <returns>The text.</returns>
    private static string Ziel(SourceSendTarget target)
    {
        string art = target.IsSeries
            ? "s" + (target.Season?.ToString(CultureInfo.InvariantCulture) ?? "?")
                + "e" + (target.Episode?.ToString(CultureInfo.InvariantCulture) ?? "*")
            : "Film";
        string title = string.IsNullOrWhiteSpace(target.Title) ? "-" : Short(target.Title);
        return title + " " + art;
    }

    /// <summary>One text in one line: at most 120 characters, line breaks become spaces.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The shortened text.</returns>
    private static string Short(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "-";
        }

        string line = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length <= 120 ? line : line[..120] + "…";
    }
}
