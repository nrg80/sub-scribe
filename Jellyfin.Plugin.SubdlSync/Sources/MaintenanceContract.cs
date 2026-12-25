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
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// The state of a submission, as the account keeps it.
/// <para>
/// Deliberately coarser than any source: the sites name their states themselves, and for the follow-up
/// only what counts is whether something is still open, whether it was accepted or whether it was
/// rejected (then the source's plain text stands next to it).
/// </para>
/// </summary>
public enum SubmissionState
{
    /// <summary>Sits with the account and waits for review.</summary>
    Pending,

    /// <summary>Is published.</summary>
    Accepted,

    /// <summary>Was rejected — <see cref="SourceSubmission.Reason"/> says why.</summary>
    Rejected,
}

/// <summary>
/// F-M729: a submission, described neutrally — what the follow-up needs and nothing beyond that.
/// <para>
/// There are TWO identifiers, because the sites carry two: <see cref="Handle"/> is the handle with
/// which it is withdrawn, <see cref="EntryHandle"/> the id of the published entry as soon as there
/// is one. They lie in different number ranges (F-M435), which is why they are two fields and
/// not one.
/// </para>
/// <para>
/// Languages cross the boundary in our ISO 639-2 spelling (the same rule as with the four
/// requests, F-M682) — the engine translates the spelling of its own site itself.
/// </para>
/// </summary>
/// <param name="Handle">The handle with which this submission is withdrawn.</param>
/// <param name="EntryHandle">The id of the published entry, or null while it is not published.</param>
/// <param name="Language">Language in ISO 639-2 (as the store carries it).</param>
/// <param name="Name">The release name, as the source carries it.</param>
/// <param name="CreatedAtUtc">When the submission was created.</param>
/// <param name="State">Open, accepted or rejected.</param>
/// <param name="Reason">The plain text of a rejection, otherwise null.</param>
/// <param name="ContentHash">The content hash, when the source names one.</param>
/// <param name="ImdbId">IMDb id of the title, when the source names it.</param>
/// <param name="TmdbId">TMDb number of the title, when the source names it.</param>
/// <param name="ForeignId">The id the source gives the ENTRY itself (for <c>reference</c>), otherwise null.</param>
/// <param name="Season">Season (series) or 0.</param>
/// <param name="Episode">Episode (series) or 0.</param>
public sealed record SourceSubmission(
    string Handle,
    string? EntryHandle,
    string Language,
    string Name,
    DateTimeOffset CreatedAtUtc,
    SubmissionState State,
    string? Reason = null,
    string? ContentHash = null,
    string? ImdbId = null,
    string? TmdbId = null,
    string? ForeignId = null,
    int Season = 0,
    int Episode = 0);

/// <summary>
/// F-M729: the question for one's own submissions.
/// </summary>
/// <param name="Published">True asks for the published entries, false for the still open submissions.</param>
/// <param name="MaxPages">Upper bound of the pages that are walked (safety, not cadence).</param>
/// <param name="NewerThan">
/// The water mark: the list is newest first, and the engine stops as soon as it sees entries
/// that are older (F-M437). Null means "from the beginning".
/// </param>
/// <param name="StartPage">First page — 1 for the follow-up, a higher number only for diagnostics.</param>
public sealed record SourceSubmissionQuery(
    bool Published = false,
    int MaxPages = 10,
    DateTimeOffset? NewerThan = null,
    int StartPage = 1);

/// <summary>
/// F-M729: the answer to <see cref="ISourceMaintenance.ListAsync"/>.
/// </summary>
/// <param name="Submissions">The entries, in the source's order.</param>
/// <param name="Fault">The normalized fault, or <see cref="SourceFault.None"/>.</param>
/// <param name="Why">The source's plain text, when it gives one.</param>
/// <param name="PagesWalked">How many pages were really walked.</param>
public sealed record SourceSubmissionAnswer(
    IReadOnlyList<SourceSubmission> Submissions,
    SourceFault Fault = SourceFault.None,
    string? Why = null,
    int PagesWalked = 0)
{
    /// <summary>Gets a value indicating whether the list could be read.</summary>
    public bool Ok => Fault == SourceFault.None;

    /// <summary>An answer without entries, with a reason.</summary>
    /// <param name="fault">The normalized fault.</param>
    /// <param name="why">The plain text, when there is one.</param>
    /// <returns>The answer.</returns>
    public static SourceSubmissionAnswer Failed(SourceFault fault, string? why = null)
        => new(Array.Empty<SourceSubmission>(), fault, why);
}

/// <summary>
/// F-M729: the answer to <see cref="ISourceMaintenance.WithdrawAsync"/> — the same outcome as when
/// sending (F-M685), so that the caller does not have to learn two vocabularies.
/// </summary>
/// <param name="Outcome">Accepted, refused, busy or failed.</param>
/// <param name="Reason">The source's plain text, when it gives one.</param>
public sealed record SourceWithdrawAnswer(SourceOutcome Outcome, string? Reason = null)
{
    /// <summary>Gets a value indicating whether the entry is gone.</summary>
    public bool Ok => Outcome == SourceOutcome.Accepted;

    /// <summary>The entry is withdrawn.</summary>
    /// <returns>The answer.</returns>
    public static SourceWithdrawAnswer Accepted() => new(SourceOutcome.Accepted);

    /// <summary>The entry was not (or no longer) there — no fault of the run.</summary>
    /// <param name="reason">The plain text, when there is one.</param>
    /// <returns>The answer.</returns>
    public static SourceWithdrawAnswer Gone(string? reason = null) => new(SourceOutcome.Rejected, reason);

    /// <summary>Network, login or something unknown — no verdict about the matter.</summary>
    /// <param name="reason">The plain text, when there is one.</param>
    /// <param name="busy">True when the source throttled (429).</param>
    /// <returns>The answer.</returns>
    public static SourceWithdrawAnswer Failed(string? reason = null, bool busy = false)
        => new(busy ? SourceOutcome.Busy : SourceOutcome.Failed, reason);
}

/// <summary>
/// F-M729 (operator decision 24.11.2026: "Second narrow contract as maintenance engine. With
/// credentials from the source config file"): the account maintenance of a source — a SECOND,
/// optional contract next to the four requests, not a fifth request.
/// <para>
/// Occasion: the upload follow-up needs "list own submissions" and "withdraw entry".
/// Neither is work on a subtitle but bookkeeping of the uploader account, and only one
/// source can do it at all (SubDL keeps a submission list; tvsubtitles does not, moviesubtitles has
/// no upload). F-M682 fixed the contract expressly at four requests — this one here does
/// not extend it: <see cref="ISourceEngine"/> stays at four methods, and whoever has no account
/// maintenance simply does not implement this interface.
/// </para>
/// <para>
/// The boundary rules apply unchanged: the engine does not create an HttpClient for itself (it is
/// passed in), it knows neither the store nor our id forms, and only neutral data crosses the
/// boundary. The credentials it reads from its OWN settings file (<c>sources/&lt;key&gt;.json</c>,
/// F-M683/F-M694), not from the plugin configuration.
/// </para>
/// </summary>
public interface ISourceMaintenance
{
    /// <summary>Gets the key of this source — the same value the store carries.</summary>
    string Key { get; }

    /// <summary>
    /// This account's own submissions, or its published entries.
    /// </summary>
    /// <param name="query">What is asked: which list, how deep, from which water mark.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The entries and how many pages were walked for them.</returns>
    Task<SourceSubmissionAnswer> ListAsync(SourceSubmissionQuery query, CancellationToken ct);

    /// <summary>
    /// Withdraws ONE submission.
    /// </summary>
    /// <param name="handle">The handle from <see cref="SourceSubmission.Handle"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome.</returns>
    Task<SourceWithdrawAnswer> WithdrawAsync(string handle, CancellationToken ct);
}

/// <summary>
/// F-M730: how a source stands — green, yellow or red. The same traffic light the status page shows,
/// only without the page knowing the source.
/// </summary>
public enum SourceHealth
{
    /// <summary>The source answers and does what it should.</summary>
    Good,

    /// <summary>The source answers, but restricted (throttling, no access on file).</summary>
    Warn,

    /// <summary>The source does not answer or refuses the access.</summary>
    Bad,
}

/// <summary>
/// F-M730: ONE light on the status page, as the source itself describes it. The key is a
/// data value (the page hangs its tile on it), the label is plain text, and the plain text of the
/// message comes from the source — it names none of our ids and no credentials.
/// </summary>
/// <param name="Key">What the page hangs the tile on: <c>subdl</c>, <c>subdlLogin</c>, <c>tvst</c>, <c>mst</c>.</param>
/// <param name="Label">The label in plain text.</param>
/// <param name="Health">The traffic light.</param>
/// <param name="Configured">True when the required access is on file (otherwise the light is yellow, not red).</param>
/// <param name="Message">What the source has to say, in its own words.</param>
public sealed record SourceStatusLight(
    string Key,
    string Label,
    SourceHealth Health,
    bool Configured,
    string Message);

/// <summary>
/// F-M730: a source's answer to "how do you stand". It carries its lights and, when it keeps an
/// account, the numbers of its quota — more the page does not know and more it does not need.
/// </summary>
/// <param name="Source">The key of the source.</param>
/// <param name="Lights">The lights this source sets (a source may have several).</param>
/// <param name="SearchLimit">Daily limit of the search, 0 when unknown.</param>
/// <param name="SearchRemaining">What is still possible today, -1 when unknown.</param>
/// <param name="DownloadLimit">Daily limit of the downloads, 0 when unknown.</param>
/// <param name="DownloadRemaining">What is still possible today, -1 when unknown.</param>
/// <param name="ResetAtUtc">When both counters are reset, null when unknown.</param>
/// <param name="LatencyMs">How long the source needed for the answer.</param>
public sealed record SourceStatusAnswer(
    string Source,
    IReadOnlyList<SourceStatusLight> Lights,
    int SearchLimit = 0,
    int SearchRemaining = -1,
    int DownloadLimit = 0,
    int DownloadRemaining = -1,
    DateTimeOffset? ResetAtUtc = null,
    long LatencyMs = 0);

/// <summary>
/// F-M733: what a source's quota says right now, in neutral words.
/// </summary>
public enum SourceQuotaState
{
    /// <summary>Something is still free.</summary>
    Available,

    /// <summary>Exhausted for today.</summary>
    Spent,

    /// <summary>
    /// F-M835 (operator announcement 30.11.2026: "With an hourly limit ss pause/remove it for the
    /// current run"): the HOURLY budget is used up. The source drops out of the chain for the rest of
    /// the run — but WITHOUT recovery fire: in an hour it is back by itself.
    /// </summary>
    Paused,

    /// <summary>Not readable — network, key or answer unusable.</summary>
    Unreadable,
}

/// <summary>
/// F-M733: the answer to "how much is still free today". It carries what the run needs to tell
/// short-term throttling from a daily limit (F-M238): the outcome and, when known, the
/// numbers and the time of the reset.
/// </summary>
/// <param name="State">The outcome.</param>
/// <param name="Limit">The daily limit, 0 when unknown.</param>
/// <param name="Remaining">What is still possible today, -1 when unknown.</param>
/// <param name="ResetAtUtc">When the counter is reset, null when unknown.</param>
/// <param name="Reason">The source's plain text, when it gives one.</param>
public sealed record SourceQuotaAnswer(
    SourceQuotaState State,
    int Limit = 0,
    int Remaining = -1,
    DateTimeOffset? ResetAtUtc = null,
    string? Reason = null,
    // F-M811 (operator task 29.11.2026: "now SubDL needs plan: free, Opensubtitles plan: XXX"):
    // Every source names its plan ITSELF — "Sub leecher" at opensubtitles.com, "Free" at subdl.com.
    // The name is not invented in the UI and not looked up from a list in the plugin:
    // it is what the source says about the account that delivered the numbers. null means "this
    // source names no plan" — then none stands there either.
    string? Plan = null)
{
    /// <summary>
    /// F-M839: Does this source keep a quota at all? Only then does its row belong on the page —
    /// even when the number cannot be read at the moment (for instance because the login fails with
    /// HTTP 503). Before, "unreadable and no limit" alone decided about omitting, and with that the
    /// whole bar block of opensubtitles.com disappeared along with the failed login (measured
    /// 30.11.2026 on prod). A source without a quota still reports no row at all.
    /// </summary>
    public bool KeepsQuota { get; init; }

    /// <summary>
    /// F-M1164 (operator 25.12.2026, on the subsource bars: "Nur für subsource ist das so",
    /// after the day row had reported "state Spent, 5186/7200 left, next 2026-12-25 06:00"):
    /// what the BAR of this direction shows when the verdict belongs to the OTHER pot. The
    /// answer keeps its own state — the run must still leave the source alone for this cycle —
    /// but the page takes its numbers from here. Without it, a spent hour made the day row
    /// claim "out for this run" beside 5,186 of 7,200 free, with the hour's appointment on it.
    /// </summary>
    public SourceQuotaAnswer? BarRow { get; init; }

    /// <summary>
    /// F-M839: Does the report name a WINDOW instead of a direction? The fifth source knows no
    /// quota of its own — its limits are pure rates per window (operator question 30.11.2026:
    /// "Do we even have ss api limits or only rate limits"; the site's instructions name only
    /// "60 requests per minute, 1.800 per hour, 7.200 per day"). Its two rows are therefore called
    /// "requests (hour)" and "requests (day)" instead of "downloads"/"requests".
    /// </summary>
    public string? Window { get; init; }

    /// <summary>
    /// F-M1045: the window in which a real quota expires — in the wording of the answer
    /// (`"period": "day"` at subdl.com). It is appended to the direction ("downloads (day)"),
    /// not put in its place: unlike <see cref="Window"/>, "downloads" therefore stays
    /// and the row still says what the number refers to. Empty means: the answer
    /// names none — then none stands there either.
    /// </summary>
    public string? Period { get; init; }
}

/// <summary>
/// F-M730: the THIRD, narrow contract — the self-report of a source. Operator decision
/// 24.11.2026: "That could also be brought into the maintenance/status engine." Until then the
/// status page built its clients itself and read the credentials from the plugin configuration; now
/// it asks every source how it stands and only paints tiles.
/// <para>
/// EVERY source can fulfil this contract — even one without an account, because "am I reachable" it
/// knows best itself. That is why it stands here next to the account maintenance
/// (<see cref="ISourceMaintenance"/>) and not inside it: account and reachability are two different
/// questions, and a source without an account can answer the second without inventing the first.
/// </para>
/// </summary>
public interface ISourceStatus
{
    /// <summary>Gets the key of this source — the same value the store carries.</summary>
    string Key { get; }

    /// <summary>
    /// Gets the name under which the source stands in the UI (`OpenSubtitles.com`,
    /// `tvst (tvsubtitles.net)`). F-M811: the bars per source need it, and it belongs to the
    /// self-report — the UI should not have to look it up in a second list
    /// that then reads differently from the tile next to it.
    /// </summary>
    string Name { get; }


    /// <summary>
    /// Gets this light's own timeout (F-M1063).
    /// <para>
    /// WHY EVERY SOURCE ITSELF: the status page used to ask all sources with the same limit (20 s).
    /// Measured on 15.12.2026, tvsubtitles.net needed 11.9 s, while SubDL and OpenSubtitles answered
    /// in under a second — a shared limit is too long for the fast ones and too tight for the
    /// slow one. Whoever knows their own pace names their own limit.
    /// </para>
    /// </summary>
    TimeSpan StatusTimeout => TimeSpan.FromSeconds(20);

    /// <summary>
    /// How the source stands: its lights and, when it keeps an account, its quota.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The self-report. It does not throw — a fault is a red light.</returns>
    Task<SourceStatusAnswer> StatusAsync(CancellationToken ct);

    /// <summary>
    /// F-M733: the quota, read LIVE — the run control decides with it whether a 429 is
    /// short-term throttling or the daily limit (F-M238), and must not fall back on a
    /// cached number from the self-report for that.
    /// </summary>
    /// <param name="forDownload">True for the download counter, false for search/upload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome together with the numbers, when the source names any.</returns>
    Task<SourceQuotaAnswer> QuotaAsync(bool forDownload, CancellationToken ct);
}
