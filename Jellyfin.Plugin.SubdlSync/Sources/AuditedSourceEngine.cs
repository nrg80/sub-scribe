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
/// F-M684: the wrapper that speaks PER REQUEST. It sits between the run and the engine and does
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
    /// F-M684: the LogMode of this run. Without it the wrapper resolved the switch only while writing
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

        SourceSearchAnswer antwort;
        long ms;
        using (SourceTraffic.EngineScope(key))
        {
            var uhr = Stopwatch.StartNew();
            try
            {
                antwort = await _inner.SearchAsync(request, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                uhr.Stop();
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} Suche — die Quelle hat nicht geantwortet: {Reason} (Netz)",
                    key, Short(ex.Message));
                SourceTraffic.NoteAnswer(key, SourceFaultInfo.Transient(ex.Message));
                throw;
            }

            ms = uhr.ElapsedMilliseconds;
        }

        SourceTraffic.NoteAnswer(key, antwort.Fault);
        LogUtil.Debug(
            _mode,
            _logger,
            "[Sub Scribe-Q] {Source} Suche — {Was} → {Count} Kandidat(en) in {Ms} ms",
            key, was, antwort.Candidates.Count, ms);

        if (antwort.Fault is { } fehler)
        {
            Fault(key, "Suche", fehler);
        }

        return antwort;
    }

    /// <inheritdoc />
    public async Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        string key = Key;

        SourceFetchAnswer antwort;
        long ms;
        using (SourceTraffic.EngineScope(key))
        {
            var uhr = Stopwatch.StartNew();
            try
            {
                antwort = await _inner.FetchAsync(request, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                uhr.Stop();
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} Hole — die Quelle hat nicht geantwortet: {Reason} (Netz)",
                    key, Short(ex.Message));
                SourceTraffic.NoteAnswer(key, SourceFaultInfo.Transient(ex.Message));
                throw;
            }

            ms = uhr.ElapsedMilliseconds;
        }

        SourceTraffic.NoteAnswer(key, antwort.Fault);
        LogUtil.Debug(
            _mode,
            _logger,
            "[Sub Scribe-Q] {Source} Hole — Griff {Handle}, Folge {Episode}, Mitglied {Member} → {Bytes} Byte in {Ms} ms (Hash {Hash})",
            key,
            Short(request.Handle),
            request.Episode?.ToString(CultureInfo.InvariantCulture) ?? "-",
            string.IsNullOrWhiteSpace(request.MemberName) ? "-" : Short(request.MemberName),
            antwort.Bytes.Length,
            ms,
            antwort.ContentHash.Length >= 8 ? antwort.ContentHash[..8] : "-");

        if (antwort.Fault is { } fehler)
        {
            Fault(key, "Hole", fehler);
        }

        return antwort;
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
                "[Sub Scribe-Q] {Source} Sende — diese Quelle kann nicht hochladen (CanUpload=false); der Auftrag wird nicht gesendet.",
                key);
        }

        SourceSendAnswer antwort;
        long ms;
        using (SourceTraffic.EngineScope(key))
        {
            var uhr = Stopwatch.StartNew();
            try
            {
                antwort = await _inner.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                // F-M1170 (operator order 25.12.2026: „alle aktiven Quellen müssen rausfallen, damit der
                // ganze Lauf beendet wird. Ansonsten laufen die Quellen weiter, die noch gehen"): a client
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
                    + "this run, the other sources keep going (F-M1170).",
                    key);
                return SourceSendAnswer.Failed("timeout");
            }
            catch (Exception ex)
            {
                uhr.Stop();
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} Sende — die Quelle hat nicht geantwortet: {Reason} (Netz)",
                    key, Short(ex.Message));
                SourceTraffic.NoteAnswer(key, SourceFaultInfo.Transient(ex.Message));
                throw;
            }

            ms = uhr.ElapsedMilliseconds;
        }

        SourceTraffic.NoteSendAnswer(key, antwort);
        LogUtil.Debug(
            _mode,
            _logger,
            "[Sub Scribe-Q] {Source} Sende — {Umfang}, Sprache {Language}, HI={Hi}, {Bytes} Byte, {Target} → {Outcome} in {Ms} ms",
            key,
            request.AsPack
                ? "Behälter mit " + request.Members.Count.ToString(CultureInfo.InvariantCulture) + " Mitglied(ern)"
                : "einzelne Datei " + Short(request.FileName),
            string.IsNullOrWhiteSpace(request.Language) ? "-" : request.Language,
            request.HearingImpaired ? "ja" : "nein",
            request.Bytes.Length,
            Ziel(request.Target),
            Ausgang(antwort.Outcome, antwort.RetryAfterSeconds),
            ms);

        Outcome(key, "Sende", antwort.Outcome, antwort.Reason, antwort.RetryAfterSeconds);

        return antwort;
    }

    /// <inheritdoc />
    public async Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        string key = Key;

        if (!Capabilities.CanReport)
        {
            // F-M876: "the request is not sent" stood here as text, and it was sent
            // anyway — the warning fell through, the call ran on. Now it holds: no
            // answer, no request.
            _logger.LogWarning(
                "[Sub Scribe-Q] {Source} Melde — diese Quelle hat keinen Meldeweg (CanReport=false); der Auftrag wird nicht gesendet.",
                key);
            return SourceReportAnswer.Failed("this source has no reporting channel");
        }

        SourceReportAnswer antwort;
        long ms;
        using (SourceTraffic.EngineScope(key))
        {
            var uhr = Stopwatch.StartNew();
            try
            {
                antwort = await _inner.ReportAsync(request, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                uhr.Stop();
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} Melde — die Quelle hat nicht geantwortet: {Reason} (Netz)",
                    key, Short(ex.Message));
                SourceTraffic.NoteAnswer(key, SourceFaultInfo.Transient(ex.Message));
                throw;
            }

            ms = uhr.ElapsedMilliseconds;
        }

        SourceTraffic.NoteReportAnswer(key, antwort);
        LogUtil.Debug(
            _mode,
            _logger,
            "[Sub Scribe-Q] {Source} Melde — Eintrag {Remote}, Art {Kind} → {Outcome} in {Ms} ms",
            key,
            Short(request.RemoteId),
            request.Kind.ToString(),
            Ausgang(antwort.Outcome, antwort.RetryAfterSeconds),
            ms);

        Outcome(key, "Melde", antwort.Outcome, antwort.Reason, antwort.RetryAfterSeconds);

        return antwort;
    }

    private string Key => _inner.Capabilities.Key;

    /// <summary>
    /// F-M685: the visible line of one outcome. "Accepted" needs none — the debug line already
    /// says it; "refused", "busy" (WITH the wait time) and "failed" stand visibly on WRN,
    /// because they determine the next step.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <param name="auftrag">The request (send, report).</param>
    /// <param name="ausgang">The single outcome.</param>
    /// <param name="reason">The source's plain text, when it names one.</param>
    /// <param name="retryAfterSeconds">The wait time for "busy", when the source names one.</param>
    private void Outcome(string key, string auftrag, SourceOutcome ausgang, string? reason, int? retryAfterSeconds)
    {
        string grund = Short(reason);
        switch (ausgang)
        {
            case SourceOutcome.Busy:
                // With a timestamp: the source names the wait time, and the run should say from
                // when it continues — a "429" without a time is a line nobody can plan with.
                DateTime ab = DateTime.UtcNow.AddSeconds(retryAfterSeconds ?? 0);
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} {Task} — beschäftigt: {Seconds} s warten, nächster Versuch ab {From:HH:mm:ss}Z ({Reason})",
                    key, auftrag,
                    retryAfterSeconds?.ToString(CultureInfo.InvariantCulture) ?? "?",
                    ab,
                    grund);
                break;

            case SourceOutcome.Rejected:
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} {Task} — abgelehnt: Feld abgewiesen, die Quelle hat mit Grund abgelehnt ({Reason})",
                    key, auftrag, grund);
                break;

            case SourceOutcome.Failed:
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} {Task} — fehlgeschlagen: kein Urteil der Quelle ({Reason})",
                    key, auftrag, grund);
                break;

            default:
                // Accepted: the source has accepted. That stands in the debug line; a warning here
                // would be a disturbance where there is none.
                break;
        }
    }

    /// <summary>
    /// F-M685: the outcome in one word for the request line — for "busy" together with the wait
    /// time, so that the line stays readable even without the WRN line.
    /// </summary>
    /// <param name="ausgang">The single outcome.</param>
    /// <param name="retryAfterSeconds">The wait time, when the source named one.</param>
    /// <returns>The text.</returns>
    private static string Ausgang(SourceOutcome ausgang, int? retryAfterSeconds)
        => ausgang switch
        {
            SourceOutcome.Accepted => "angenommen",
            SourceOutcome.Rejected => "abgelehnt",
            SourceOutcome.Busy => "beschäftigt ("
                + (retryAfterSeconds?.ToString(CultureInfo.InvariantCulture) ?? "unbekannte") + " s)",
            _ => "fehlgeschlagen",
        };

    /// <summary>
    /// F-M684: the visible line of an error case. Four cases are explicitly required — no
    /// access/unreadable source file, rejected field, brake (with timestamp), no search basis —,
    /// and a network error belongs with them, because otherwise it reached the run only as a counter.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <param name="auftrag">The request (search, fetch, send, report).</param>
    /// <param name="fault">The fault of the boundary.</param>
    private void Fault(string key, string auftrag, SourceFaultInfo fault)
    {
        string grund = Short(fault.Reason);
        switch (fault.Kind)
        {
            case SourceFault.RateLimited:
                // With a timestamp: the source names the wait time, and the run should say from
                // when it continues — a "429" without a time is a line nobody can plan with.
                DateTime ab = DateTime.UtcNow.AddSeconds(fault.RetryAfterSeconds ?? 0);
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} {Task} — Rate begrenzt: {Seconds} s warten, nächster Versuch ab {From:HH:mm:ss}Z ({Reason})",
                    key, auftrag,
                    fault.RetryAfterSeconds?.ToString(CultureInfo.InvariantCulture) ?? "?",
                    ab,
                    grund);
                break;

            case SourceFault.AuthFailed:
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} {Task} — kein Zugang oder Quelldatei unlesbar: {Reason}",
                    key, auftrag, grund);
                break;

            case SourceFault.NoSearchBase:
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} {Task} — keine Suchgrundlage: die Anfrage trägt nichts, womit diese Quelle suchen kann ({Reason})",
                    key, auftrag, grund);
                break;

            case SourceFault.Rejected:
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} {Task} — Feld abgewiesen: die Quelle hat mit Grund abgelehnt ({Reason})",
                    key, auftrag, grund);
                break;

            case SourceFault.Transient:
                _logger.LogWarning(
                    "[Sub Scribe-Q] {Source} {Task} — Netz: keine verwertbare Antwort ({Reason})",
                    key, auftrag, grund);
                break;

            default:
                // NotFound: the entry is gone, the source has answered. A hint, not an alarm.
                LogUtil.Detail(
                    _mode,
                    _logger,
                    "[Sub Scribe-Q] {Source} {Task} — die Quelle kennt den Eintrag nicht (mehr): {Reason}",
                    key, auftrag, grund);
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
        string titel = string.IsNullOrWhiteSpace(request.Name) ? "-" : Short(request.Name);
        string staffel = request.IsSeries
            ? " s" + (request.Season?.ToString(CultureInfo.InvariantCulture) ?? "?")
                + "e" + (request.Episode?.ToString(CultureInfo.InvariantCulture) ?? "*")
            : " (Film)";
        string sprachen = request.Languages.Count == 0 ? "alle" : string.Join(",", request.Languages);
        string hi = request.HearingImpaired switch { true => "ja", false => "nein", null => "egal" };
        string pack = request.WantsPack ? ", Behälter gewünscht" : string.Empty;
        return ids + " " + titel + staffel + " sprachen=" + sprachen + " hi=" + hi + pack;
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
        string titel = string.IsNullOrWhiteSpace(target.Title) ? "-" : Short(target.Title);
        return titel + " " + art;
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

        string eine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return eine.Length <= 120 ? eine : eine[..120] + "…";
    }
}
