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
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Language;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Subdl;

/// <summary>
/// SR-12: SubDL account maintenance behind the second, narrow contract — a thin adapter on
/// <see cref="ScribeApiClient"/>, like the four jobs.
/// <para>
/// The access data comes from this source's OWN file (<c>sources/subdl.json</c>: <c>apiKey</c>,
/// <c>account</c>, <c>password</c>, ST-27/ST-28). Until now the follow-up built its client from the
/// plugin configuration and thus kept the values in two places — here stands the one place.
/// </para>
/// <para>
/// The boundary rules apply: the HttpClient is PASSED IN (no own one, no own handler), there is
/// no access to the store, pipeline or our identifiers, and only neutral data leaves the boundary.
/// Login happens on first use, not in the constructor — the registry is also built for runs
/// that never reach the follow-up.
/// </para>
/// </summary>
public sealed class SubdlMaintenance : ISourceMaintenance
{
    private readonly ScribeApiClient _client;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private Task<bool>? _login;

    /// <summary>
    /// Initializes a new instance of the <see cref="SubdlMaintenance"/> class.
    /// </summary>
    /// <param name="context">What the plugin passes in — here only HttpClient, logger and clock.</param>
    /// <param name="settings">
    /// The settings from this source's own file. If it is missing, the access data of the passed
    /// client applies (so the source behaves as it did before this step).
    /// </param>
    public SubdlMaintenance(SourceEngineContext context, SourceSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        _logger = context.Logger;

        // ST-26 (boundary rule b): the client is the plugin's. The passed SubDL client is
        // preferred; if it is missing, one is created over the SAME HttpClient — never over a new one.
        _client = context.Subdl ?? new ScribeApiClient(context.Http);
        Settings = settings ?? SourceSettings.Empty(SubdlEngine.SourceKey, SubdlEngine.Declared);

        // SR-12/SR-13: the file answers. The same grip as in the self-report — one place,
        // one truth about the access data.
        SubdlEngine.ApplyCredentials(_client, Settings);
    }

    /// <summary>Gets the source key — the same value the inventory keeps.</summary>
    public string Key => SubdlEngine.SourceKey;

    /// <summary>Gets the settings of this source as they were read.</summary>
    public SourceSettings Settings { get; }

    /// <inheritdoc />
    public async Task<SourceSubmissionAnswer> ListAsync(SourceSubmissionQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (!Settings.IsConfigured)
        {
            return SourceSubmissionAnswer.Failed(
                SourceFault.AuthFailed,
                Settings.Problem ?? "the source settings file is not readable");
        }

        if (!await EnsureLoginAsync(ct).ConfigureAwait(false))
        {
            return SourceSubmissionAnswer.Failed(SourceFault.AuthFailed, "login failed");
        }

        int pages = 0;
        try
        {
            List<OwnSubtitleEntry>? entries;
            if (query.Published)
            {
                // UP-26: walk up to the watermark, then stop — the list is newest first.
                // SR-28: the comparison value is read through the guard as well (DateTimeOffset.ToOffset throws outside the range).
                var watermark = query.NewerThan is { } boundaryValue ? boundaryValue.ToOffset(TimeSpan.Zero) : DateTimeOffset.MinValue;
                entries = await _client.ListMyPublishedSubtitlesAsync(
                        ct,
                        maxPages: query.MaxPages,
                        // SR-28: the conversion must not kill the run — an entry near the
                        // edge of the range made ToUniversalTime throw and thereby kept the whole
                        // published list unreadable (measured 01.–03.12.2026).
                        shouldStop: e => watermark > DateTimeOffset.MinValue
                                         && e.CreatedAt != default
                                         && UtcGuard.ToUtc(e.CreatedAt) < watermark.UtcDateTime,
                        pageRead: n => pages = n)
                    .ConfigureAwait(false);
            }
            else if (query.MaxPages == 1)
            {
                // SR-12: ONE page — the diagnostics path (`CountMySubtitles`). The open list
                // ignores paging server-side (it always returns the same page, LG-05), which is why
                // there is a dedicated call for exactly one page.
                entries = await _client
                    .ListMySubtitlesPageAsync(Math.Max(1, query.StartPage), 100, ct)
                    .ConfigureAwait(false);
                pages = entries == null ? 0 : 1;
            }
            else
            {
                entries = await _client.ListMySubtitlesAsync(ct, maxPages: query.MaxPages)
                    .ConfigureAwait(false);
                pages = entries == null ? 0 : 1;
            }

            if (entries == null)
            {
                return SourceSubmissionAnswer.Failed(SourceFault.Transient, "the source did not answer");
            }

            var submissions = entries
                .Select(e => new SourceSubmission(
                    Handle: e.UploadId.ToString(CultureInfo.InvariantCulture),
                    EntryHandle: e.EntryId > 0 ? e.EntryId.ToString(CultureInfo.InvariantCulture) : null,
                    Language: Iso(e.Language),
                    Name: e.Name,
                    CreatedAtUtc: e.CreatedAt == default
                        ? DateTimeOffset.MinValue
                        : UtcGuard.ToOffset(e.CreatedAt),
                    State: StateOf(e, query.Published),
                    Reason: string.IsNullOrEmpty(e.RejectReason) ? null : e.RejectReason,
                    ContentHash: e.ContentHash,
                    ImdbId: e.ImdbId,
                    TmdbId: e.TmdbId?.ToString(CultureInfo.InvariantCulture),
                    ForeignId: string.IsNullOrEmpty(e.NId) ? null : e.NId,
                    Season: e.Season,
                    Episode: e.Episode))
                .ToList();

            return new SourceSubmissionAnswer(submissions, SourceFault.None, null, pages);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("[Sub Scribe-Q] {Source} list failed: {Msg}", Key, ex.Message);
            return SourceSubmissionAnswer.Failed(
                _client.Edge429NoHeaders || _client.RateLimitResetUtc.HasValue
                    ? SourceFault.RateLimited
                    : SourceFault.Transient,
                ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task<SourceWithdrawAnswer> WithdrawAsync(string handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)
            || !int.TryParse(handle, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)
            || id <= 0)
        {
            return SourceWithdrawAnswer.Failed($"not a handle of this source: {handle}");
        }

        if (!Settings.IsConfigured)
        {
            return SourceWithdrawAnswer.Failed(
                Settings.Problem ?? "the source settings file is not readable");
        }

        if (!await EnsureLoginAsync(ct).ConfigureAwait(false))
        {
            return SourceWithdrawAnswer.Failed("login failed");
        }

        try
        {
            bool gone = await _client.DeleteMySubtitleAsync(id, ct).ConfigureAwait(false);
            return gone
                ? SourceWithdrawAnswer.Accepted()
                : SourceWithdrawAnswer.Gone("the source did not confirm the withdrawal");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("[Sub Scribe-Q] {Source} withdraw {Handle} failed: {Msg}", Key, handle, ex.Message);
            return SourceWithdrawAnswer.Failed(
                ex.Message,
                busy: _client.Edge429NoHeaders || _client.RateLimitResetUtc.HasValue);
        }
    }

    /// <summary>
    /// Logs the passed client in on first use — once per instance.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when a login exists.</returns>
    private Task<bool> EnsureLoginAsync(CancellationToken ct)
    {
        // One attempt per instance: the follow-up runs once, and a second attempt in the same object
        // needs no new login. A remembered failure is a result as well — the
        // next instance asks again.
        lock (_gate)
        {
            return _login ??= LoginNowAsync(ct);
        }
    }

    /// <summary>Logs the client in — once, with the access data from its own file.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when a login exists.</returns>
    private async Task<bool> LoginNowAsync(CancellationToken ct)
    {
        try
        {
            await _client.LoginAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("[Sub Scribe-Q] {Source} login failed: {Msg}", Key, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// ST-26: the language crosses the boundary in OUR spelling. The site's list carries
    /// a name or a code — both are mapped to ISO-639-2 here, so that the caller need not
    /// know two spellings.
    /// </summary>
    /// <param name="language">The value of the source.</param>
    /// <returns>ISO-639-2, or the value unchanged if it is unknown.</returns>
    private static string Iso(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return string.Empty;
        }

        string value = language.Trim();
        return LanguageMapper.Canonical(value)
               ?? LanguageMapper.Canonical(value)
               ?? value;
    }

    /// <summary>
    /// The state of a row. The open list carries the state in a field, the published list
    /// is published by definition — there the entry's identifier counts, not a word.
    /// </summary>
    /// <param name="entry">The row of the source.</param>
    /// <param name="published">True when the row comes from the published list.</param>
    /// <returns>The state.</returns>
    private static SubmissionState StateOf(OwnSubtitleEntry entry, bool published)
    {
        if (published || entry.EntryId > 0)
        {
            return SubmissionState.Accepted;
        }

        return entry.Status.Contains("reject", StringComparison.OrdinalIgnoreCase)
            ? SubmissionState.Rejected
            : SubmissionState.Pending;
    }
}
