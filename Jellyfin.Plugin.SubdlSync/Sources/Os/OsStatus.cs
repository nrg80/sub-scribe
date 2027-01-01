// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it under
// the terms of the GNU General Public License as published by the Free Software
// Foundation, either version 3 of the License, or (at your option) any later
// version.
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Os;

/// <summary>
/// SR-13: the self-report of this source. It is the only one of the four that keeps an ACCOUNT and
/// names its quota itself — which is why it answers both questions of the contract: "am I there" and "how
/// much is still possible today".
/// <para>
/// What is read is <c>GET /infos/user</c> (measured: <c>allowed_downloads</c>, <c>remaining_downloads</c>,
/// <c>reset_time_utc</c>, <c>level</c>, <c>vip</c>). Without credentials there is nothing to read — then
/// the lamp is yellow with the reason, not red: the source is reachable, the account just not set up.
/// </para>
/// </summary>
public sealed class OsStatus : ISourceStatus
{
    /// <summary>SR-20: the last queried upload permission and when it was queried (seconds).</summary>
    private static OsUploadPermission _permissionValue = OsUploadPermission.Unknown;

    /// <summary>SR-20: moment of the last probe, in seconds since the epoch.</summary>
    private static long _permissionTime;

    /// <summary>SR-20: the sentence that stands in the lamp when the permission is missing.</summary>
    private const string _permissionSentence = "API key not allowed for upload";

    private readonly SourceEngineContext _context;
    private readonly SourceSettings _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="OsStatus"/> class.
    /// </summary>
    /// <param name="context">What the plugin passes (HttpClient, logger, clock).</param>
    /// <param name="settings">The settings of this source (access and switches).</param>
    public OsStatus(SourceEngineContext context, SourceSettings? settings = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _settings = settings ?? SourceSettings.Empty(OsEngine.SourceKey, OsEngine.Declared);
    }

    /// <inheritdoc />
    public string Key => OsEngine.SourceKey;

    /// <inheritdoc />
    public string Name => "OpenSubtitles.com";

    /// <inheritdoc />
    public async Task<SourceStatusAnswer> StatusAsync(CancellationToken ct)
    {
        var clockWatch = Stopwatch.StartNew();
        OpenSubtitlesClient client = Client();
        var lichter = new List<SourceStatusLight>(2);

// SR-28
        if (client.ApiKey.Length == 0)
        {
            lichter.Add(new SourceStatusLight(ApiLightKey, ApiLightLabel, SourceHealth.Warn,
                Configured: false, Message: "no API key configured"));
        }
        else
        {
            int erreichbar;
            try
            {
                erreichbar = await client.ReachAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _context.Logger?.LogDebug("[Sub Scribe-Q] {Source} status: {Msg}", Key, ex.Message);
                erreichbar = 0;
            }

            lichter.Add(new SourceStatusLight(
                ApiLightKey,
                ApiLightLabel,
                erreichbar is >= 200 and < 300 ? SourceHealth.Good : SourceHealth.Bad,
                Configured: true,
                Message: erreichbar is >= 200 and < 300
                    ? "reachable"
                    : erreichbar == 0
                        ? "not reachable"
                        : "HTTP " + erreichbar.ToString(CultureInfo.InvariantCulture)));
        }

        int limit = 0;
        int remaining = -1;
        DateTimeOffset? reset = null;

// SR-31
        if (!HasAccount)
        {
            lichter.Add(new SourceStatusLight(LoginLightKey, LoginLightLabel, SourceHealth.Warn,
                Configured: false, Message: "not configured — API key and login required"));
        }
        else
        {
            try
            {
                // SR-21: no remembered session — every check is a login.
                OsAccount accountId = await client.AccountAsync(ct, freshSignIn: true).ConfigureAwait(false);
                if (accountId.Ok)
                {
                    limit = accountId.Allowed;
                    remaining = accountId.Remaining;
                    reset = accountId.ResetUtc is { } deadlineValue ? new DateTimeOffset(deadlineValue, TimeSpan.Zero) : null;
                    lichter.Add(new SourceStatusLight(LoginLightKey, LoginLightLabel, SourceHealth.Good,
                        Configured: true, Message: "OK"));
                }
                else
                {
                    lichter.Add(new SourceStatusLight(LoginLightKey, LoginLightLabel,
                        accountId.Status is 401 or 403 ? SourceHealth.Bad : SourceHealth.Warn,
                        Configured: true,
                        Message: accountId.Reason ?? "HTTP " + accountId.Status.ToString(CultureInfo.InvariantCulture)));
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _context.Logger?.LogDebug("[Sub Scribe-Q] {Source} status: {Msg}", Key, ex.Message);
                lichter.Add(new SourceStatusLight(LoginLightKey, LoginLightLabel, SourceHealth.Bad,
                    Configured: true, Message: ex.Message));
            }
        }

        // SR-20: may this key upload? The sentence sits on the API row (that is the place for the
        // state of the key), and only when this source's upload direction is switched on.
        string? delivery = await UploadNoteAsync(client, ct).ConfigureAwait(false);
        if (delivery is not null)
        {
            int place = lichter.FindIndex(l => string.Equals(l.Key, ApiLightKey, StringComparison.Ordinal));
            if (place >= 0)
            {
                lichter[place] = lichter[place] with { Message = lichter[place].Message + " · " + delivery };
            }
        }

        clockWatch.Stop();
        return new SourceStatusAnswer(
            Key,
            lichter,
            DownloadLimit: limit,
            DownloadRemaining: remaining,
            ResetAtUtc: reset,
            LatencyMs: clockWatch.ElapsedMilliseconds);
    }

    /// <inheritdoc />
    public async Task<SourceQuotaAnswer> QuotaAsync(bool forDownload, CancellationToken ct)
    {
        if (!forDownload)
        {
            // This source does not count search and upload — that is not unreadability but a piece of
            // information: there is no quota there that could slow the run down.
            await Task.CompletedTask.ConfigureAwait(false);
            return new SourceQuotaAnswer(
                SourceQuotaState.Unreadable, Reason: "searches and uploads are not counted");
        }

        OpenSubtitlesClient client = Client();
        if (client.ApiKey.Length == 0)
        {
            return new SourceQuotaAnswer(SourceQuotaState.Unreadable, Reason: "no API key");
        }

        // SR-20: the counter hangs on the account (`/infos/user` requires a token, measured). Without an account
        // there is thus nothing to count — and no row: "no number" is a statement, not a zero
        // (SR-13). SR-31: and no fetch either — the source is not used without an account.
        if (!HasAccount)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            return new SourceQuotaAnswer(SourceQuotaState.Unreadable, Reason: "not configured: API key and login required");
        }

        try
        {
            OsAccount accountId = await client.AccountAsync(ct).ConfigureAwait(false);
            if (!accountId.Ok)
            {
                // SR-40: the account carries a quota, it just cannot be read right now — the
                // row therefore stays and names the reason, instead of disappearing with the bar.
                return new SourceQuotaAnswer(
                    SourceQuotaState.Unreadable,
                    Reason: accountId.Reason ?? "HTTP " + accountId.Status.ToString(CultureInfo.InvariantCulture))
                {
                    KeepsQuota = true,
                };
            }

            return new SourceQuotaAnswer(
                accountId.Remaining <= 0 ? SourceQuotaState.Spent : SourceQuotaState.Available,
                accountId.Allowed,
                accountId.Remaining,
                accountId.ResetUtc is { } deadlineValue ? new DateTimeOffset(deadlineValue, TimeSpan.Zero) : null,
                // SR-22: the tier comes from the same self-report as the numbers (`level`), with
                // VIP accounts with the suffix that explains the 1,000 fetches.
                Plan: string.IsNullOrWhiteSpace(accountId.Level) ? null : (accountId.Vip ? accountId.Level + " (VIP)" : accountId.Level))
            {
                KeepsQuota = true,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new SourceQuotaAnswer(SourceQuotaState.Unreadable, Reason: ex.Message);
        }
    }

    /// <summary>
    /// SR-20: the suffix for the lamp when the consumer key may not upload — <c>null</c> when
    /// the question does not arise (upload direction off) or the permission is there.
    /// <para>
    /// The finding belongs in the lamp and not only in the log: "upload on" stands in the card, and
    /// if the key is not allowed, otherwise only the run would notice — after a search effort, with
    /// a rejection in the report. Here it stands beforehand, in one sentence.
    /// </para>
    /// </summary>
    /// <param name="client">The client of this query.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The suffix, or null.</returns>
    private async Task<string?> UploadNoteAsync(OpenSubtitlesClient client, CancellationToken ct)
    {
        if (!_settings.Switch(SourceSwitches.UploadField))
        {
            return null;
        }

        long now = _context.Clock.GetUtcNow().ToUnixTimeSeconds();
        if (_permissionValue == OsUploadPermission.NotEnabled && now - _permissionTime < 3600)
        {
            return _permissionSentence;
        }

        if (_permissionValue == OsUploadPermission.Granted && now - _permissionTime < 3600)
        {
            return null;
        }

        OsUploadPermission permission = await client.CheckUploadPermissionAsync(ct).ConfigureAwait(false);
        _permissionValue = permission;
        _permissionTime = now;

        return permission == OsUploadPermission.NotEnabled ? _permissionSentence : null;
    }

    /// <summary>
    /// The client of this query — with the passed HttpClient and the access from the own file.
    /// </summary>
    /// <returns>The client.</returns>
    /// <summary>
    /// Gets a value indicating whether the account fields are set. SR-20: only then there are numbers
    /// (`/infos/user` requires a token) — the key alone carries search and fetch, but no
    /// counter.
    /// </summary>
    // SR-28: the two rows of the lamp, named as with subdl.com (address and login).
    private const string ApiLightKey = "os";
    private const string ApiLightLabel = "OpenSubtitles.com API";
    private const string LoginLightKey = "osLogin";
    private const string LoginLightLabel = "OpenSubtitles.com Login";

    private bool HasAccount
        => _settings.Text(OsEngine.FieldAccount).Length > 0 && _settings.Secret(OsEngine.FieldPassword).Length > 0;

    private OpenSubtitlesClient Client()
    {
        var client = new OpenSubtitlesClient(_context.Http, _context.Clock)
        {
            ApiKey = _settings.Secret(OsEngine.FieldApiKey),
            Username = _settings.Text(OsEngine.FieldAccount),
            Password = _settings.Secret(OsEngine.FieldPassword),
        };

        // SR-20: the channel hangs on here too. Measured on 29.11.2026: the self-report built its
        // client without a subscription, so the probe wrote into the void (0 trace lines) — the same gap that
        // SR-22 closed for the engine, only one level deeper. Without this row the question
        // "did you ask?" cannot be answered for lamp and quota.
        if (_context.Trace is not null)
        {
            client.DebugTrace += _context.Trace;
        }

        return client;
    }
}
