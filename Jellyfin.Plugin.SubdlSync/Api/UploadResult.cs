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

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// Result of a single subtitle upload attempt.
/// </summary>
public class UploadResult
{
    /// <summary>Gets a value indicating whether the upload succeeded.</summary>
    public bool Ok { get; private init; }

    /// <summary>Gets a value indicating whether the item was skipped (with reason).</summary>
    public bool SkippedItem { get; private init; }

    /// <summary>Gets the skip or error reason.</summary>
    public string? Reason { get; private init; }

    /// <summary>
    /// Optional raw response payload from the SubDL uploadSubtitle call.
    /// </summary>
    public System.Text.Json.JsonDocument? Response { get; init; }

    /// <summary>
    /// TM-12: the id the SOURCE gave our upload, when it gave one. SubDL fills it from its response,
    /// the second source from the read-back of its episode page. Null means "no id known" — it is never
    /// guessed, because the store would then vouch for a row that does not exist.
    /// </summary>
    public string? SourceId { get; init; }

    /// <summary>
    /// Gets SR-14: what happened to the TITLE when the job was supposed to bring it along (EnsureTitle). The
    /// flow's title ladder decides from it whether it may retry (only when nothing was sent),
    /// whether the pair is decided (title proven, identifier missing) or whether the title stays closed.
    /// </summary>
    public Sources.SourceTitleAnswer Title { get; set; } = Sources.SourceTitleAnswer.NotAsked;

    /// <summary>
    /// TM-18 (operator decision 18.11.2026, route "A"): the source ACCEPTED the attempt but
    /// returned no usable identifier. Measured on moviesubtitles.org: <c>add-movie.php</c>
    /// answers <c>200</c>, the film number it created cannot be read out afterwards — and without a marker
    /// the pair stayed open forever. The file returned in EVERY run, was unpacked again and
    /// ended with 0 uploads (18.11.2026, "The End Of Oak Street": 209 "still open" lines, 176 SKIPs,
    /// 0 uploads, ~20 s per run).
    /// <para>
    /// The result is deliberately NOT an <see cref="Ok"/>: the statistics must not claim "uploaded"
    /// what the site did not confirm. It is a SKIP with proof — the marker is written, the
    /// pair is thereby decided, and the run does not repeat the attempt.
    /// </para>
    /// </summary>
    public bool SourceAccepted { get; private init; }

    /// <summary>
    /// TM-18 (operator instruction 18.11.2026: "Why don't we take everything that is not acceptance as
    /// a rejection and close the pair?" — and "connection to / no answer is something else than no
    /// positive verdict"): the attempt's VERDICT, in three separable cases.
    /// <para>
    /// <see cref="UploadVerdict.Refused"/> closes the pair: there is a decision, be it the
    /// site's or one of our own pre-checks (season outside the form, no TMDb entry,
    /// identifier not playable). <see cref="UploadVerdict.NoVerdict"/> closes NOTHING: here nobody
    /// decided — timeout, connection error, 429, 5xx, hourly cap, cancellation. The next run asks
    /// again, otherwise the IP block of 17.11.2026 (21:25-22:41) would have become a permanent verdict for every subtitle
    /// that was requested within those 76 minutes.
    /// </para>
    /// </summary>
    public UploadVerdict Verdict { get; private init; } = UploadVerdict.Refused;

    /// <summary>
    /// ST-35: the source's plain text, when it names one — for example
    /// "Duplicate upload: identical file already published". <see cref="Reason"/> stays our
    /// short reason alongside; this one is the site's sentence, so that a verdict stands in the source's wording
    /// and not in our translation.
    /// </summary>
    public string? SourceText { get; init; }

    /// <summary>
    /// ST-35: was the attempt only TEMPORARILY impossible (429, hourly cap)? Then the source is
    /// "busy" — a real outcome, not "don't know". A timeout, a connection error or
    /// a cancellation is NOT that; it stays without an answer and thus without a verdict.
    /// </summary>
    public bool TemporarilyBusy { get; private init; }

    /// <summary>
    /// ST-35: did nobody decide (timeout, connection error, 5xx, cap, cancellation)? The question
    /// stands here so that no caller has to rebuild the verdict's value list.
    /// </summary>
    public bool Unanswered => Verdict == UploadVerdict.NoVerdict;

    /// <summary>
    /// QA-10: the source that actually answered. The log used to name no source at all, and the old
    /// <c>[SubDL]</c> prefix in front of an upload line read like "uploaded to SubDL" even when the
    /// upload went to tvsubtitles. Set by the chain where the source is known, not by its caller.
    /// </summary>
    public Configuration.SubtitleProvider? Source { get; set; }

    /// <summary>
    /// CF-16 (operator decision 26.11.2026: "2. For upload and download" — the statistics count per
    /// source): how many sources accepted this text. The chain asks all responsible sources;
    /// until now the caller counted one delivery, regardless of how many sources received it. Default 1, because
    /// a send to exactly one source (batch stage, follow-up) is one delivery.
    /// </summary>
    public int AcceptedSources { get; set; } = 1;

    /// <summary>
    /// Creates a success result carrying the source's own id for the upload.
    /// </summary>
    /// <param name="sourceId">The id the source reported, or null.</param>
    /// <returns>The result.</returns>
    public static UploadResult Success(string? sourceId)
        => new() { Ok = true, SourceId = sourceId, Verdict = UploadVerdict.Accepted };

    /// <summary>
    /// Creates a success result.
    /// </summary>
    public static UploadResult Success() => new() { Ok = true, Verdict = UploadVerdict.Accepted };

    /// <summary>
    /// Creates a success result with the raw SubDL response attached.
    /// </summary>
    public static UploadResult Success(System.Text.Json.JsonDocument? response)
        => new() { Ok = true, Response = response, Verdict = UploadVerdict.Accepted };

    /// <summary>
    /// ST-26: the same, with the identifier that the source named in its answer — for a
    /// container that is the one number that binds its episodes to ONE remote object (UP-14).
    /// </summary>
    /// <param name="response">The raw response.</param>
    /// <param name="sourceId">The identifier from the response, or null.</param>
    /// <returns>The result.</returns>
    public static UploadResult Success(System.Text.Json.JsonDocument? response, string? sourceId)
        => new() { Ok = true, Response = response, SourceId = sourceId, Verdict = UploadVerdict.Accepted };

    /// <summary>
    /// Creates a failure result.
    /// </summary>
    public static UploadResult Failed(string reason) => new() { Ok = false, Reason = reason };

    /// <summary>
    /// ST-26: a source's NO — with its plain text alongside. <see cref="Reason"/> stays the short
    /// reason the run computes with; <see cref="SourceText"/> is the site's sentence, so that a verdict
    /// stands in the store in the source's wording and not in our translation (ST-35).
    /// </summary>
    /// <param name="reason">The short reason.</param>
    /// <param name="sourceText">The source's plain text.</param>
    /// <returns>The result.</returns>
    public static UploadResult Refused(string reason, string? sourceText)
        => new() { Ok = false, Reason = reason, SourceText = sourceText };

    /// <summary>
    /// ST-26: the boundary's ONE outcome (<see cref="Sources.SourceOutcome"/>) in the chain's
    /// verdict — the only place where a source's answer becomes a verdict, and thereby the
    /// only place where the four cases diverge:
    /// <list type="bullet">
    /// <item><c>Accepted</c> → <see cref="UploadVerdict.Accepted"/>: the verdict is closed
    /// (<c>upload.UploadedAt</c>).</item>
    /// <item><c>Rejected</c> → <see cref="UploadVerdict.Refused"/>: refused, with the source's
    /// plain text.</item>
    /// <item><c>Busy</c> → <see cref="UploadVerdict.NoVerdict"/> with <see cref="TemporarilyBusy"/>: NO
    /// verdict. The row stays open, the next run asks again (TM-18/SR-23).</item>
    /// <item><c>Failed</c> → <see cref="UploadVerdict.NoVerdict"/>: likewise no verdict — network,
    /// login or the unknown; logged, nothing closed.</item>
    /// </list>
    /// <para>
    /// "Already present" remains a SKIP with the short reason <c>duplicate-content</c> and the
    /// plain text alongside: from that the coordinator recognises a container's rejection together with
    /// its fingerprint (SR-06), and the single track is decided by content (ST-11), not by
    /// the source's word.
    /// </para>
    /// </summary>
    /// <param name="answer">The job's answer.</param>
    /// <returns>The result that the chain reads.</returns>
    /// <summary>
    /// SR-14: carries the job's title answer onto the result. It is the only thing the flow
    /// still needs from the answer beyond the outcome (ladder, identifier into the store).
    /// </summary>
    /// <param name="ergebnis">The result of the send.</param>
    /// <param name="answer">The engine's answer.</param>
    /// <returns>The same result, with the title answer.</returns>
    private static UploadResult MitTitel(UploadResult ergebnis, Sources.SourceSendAnswer answer)
    {
        ergebnis.Title = answer.Title;
        return ergebnis;
    }

    public static UploadResult FromAnswer(Sources.SourceSendAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);

        switch (answer.Outcome)
        {
            case Sources.SourceOutcome.Accepted:
                return MitTitel(Success(answer.SubmissionId), answer);

            case Sources.SourceOutcome.Busy:
                return MitTitel(NoVerdict(answer.Reason ?? "busy", busy: true), answer);

            case Sources.SourceOutcome.Rejected:
                string text = answer.Reason ?? "refused";
                return MitTitel(
                    IsDuplicate(text) ? Skipped("duplicate-content", text) : Refused(text, text),
                    answer);

            default:
                // Failed: nobody decided. Logging happens at the caller — here it only
                // states that this is NO verdict.
                return MitTitel(NoVerdict(answer.Reason ?? "no answer"), answer);
        }
    }

    /// <summary>
    /// ST-26: the words with which a source says "I already have this" — the same ones the
    /// SubDL client keys its classification on (<c>already exist</c>/<c>identical file already
    /// published</c>/<c>duplicate</c>). The classification is a statement about the CONTENT and applies to
    /// every source alike.
    /// </summary>
    /// <param name="text">The source's plain text.</param>
    /// <returns>True if the source refused the content as already present.</returns>
    private static bool IsDuplicate(string text)
        => text.Contains("already exist", StringComparison.OrdinalIgnoreCase)
            || text.Contains("identical file already published", StringComparison.OrdinalIgnoreCase)
            || text.Contains("duplicate", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// TM-18/ST-35: no answer — timeout, connection error, 5xx, cap, cancellation by us.
    /// NO verdict from the source, therefore the pair stays open and the next run asks again.
    /// <para>
    /// ST-35: <paramref name="busy"/> separates "temporarily not possible" (429, hourly cap) from
    /// "nobody answered" (timeout, network). Only the first is an outcome of the source.
    /// </para>
    /// </summary>
    /// <param name="reason">What went wrong.</param>
    /// <param name="busy">True only for 429 and the hourly cap.</param>
    /// <returns>The result.</returns>
    public static UploadResult NoVerdict(string reason, bool busy = false)
        => new() { Ok = false, Reason = reason, Verdict = UploadVerdict.NoVerdict, TemporarilyBusy = busy };

    /// <summary>
    /// Creates a skip result.
    /// </summary>
    /// <param name="reason">Why the attempt was skipped.</param>
    /// <param name="sourceText">ST-35: the source's plain text, when it named one.</param>
    /// <returns>The result.</returns>
    public static UploadResult Skipped(string reason, string? sourceText = null)
        => new() { Ok = false, SkippedItem = true, Reason = reason, SourceText = sourceText };

    /// <summary>
    /// UP-40: a pause is not a verdict — the file stays open for this source and will be asked again
    /// after the pause ends. It is a skip in this run only.
    /// </summary>
    /// <param name="reason">Why the attempt is paused.</param>
    /// <param name="sourceText">ST-35: the source's plain text, when it named one.</param>
    /// <returns>The result.</returns>
    public static UploadResult Paused(string reason, string? sourceText = null)
        => new() { Ok = false, SkippedItem = true, Reason = reason, SourceText = sourceText, Verdict = UploadVerdict.NoVerdict };

    /// <summary>
    /// TM-18: the source took the attempt but returned no usable id — evidence enough to close the pair,
    /// but not a success to report.
    /// </summary>
    /// <param name="reason">Why the source named no id.</param>
    /// <returns>The result.</returns>
    public static UploadResult AcceptedWithoutId(string reason)
        => new() { Ok = false, SkippedItem = true, SourceAccepted = true, Reason = reason, Verdict = UploadVerdict.AcceptedWithoutId };
}

/// <summary>
/// TM-18: what a single upload attempt ended in. See <see cref="UploadResult.Verdict"/>.
/// </summary>
public enum UploadVerdict
{
    /// <summary>The source took the upload (2xx, or <c>status:true</c> at SubDL).</summary>
    Accepted,

    /// <summary>The source took the upload but named no id — evidence enough to close the pair (TM-18).</summary>
    AcceptedWithoutId,

    /// <summary>There is a decision: the site said no, or one of our own pre-checks did. Closes the pair.</summary>
    Refused,

    /// <summary>Nobody decided — timeout, connection, 429, 5xx, hourly cap, cancellation. Closes nothing.</summary>
    NoVerdict,
}