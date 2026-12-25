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
/// F-M730: the self-report of this source. It is the only one of the four that keeps an ACCOUNT and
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
    /// <summary>F-M816: the last queried upload permission and when it was queried (seconds).</summary>
    private static OsUploadPermission _erlaubnisWert = OsUploadPermission.Unknown;

    /// <summary>F-M816: moment of the last probe, in seconds since the epoch.</summary>
    private static long _erlaubnisZeit;

    /// <summary>F-M816: the sentence that stands in the lamp when the permission is missing.</summary>
    private const string _erlaubnisSatz = "API key not allowed for upload";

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
        var uhr = Stopwatch.StartNew();
        OpenSubtitlesClient client = Client();
        var lichter = new List<SourceStatusLight>(2);

        // F-M820 (operator instruction 29.11.2026: "And the traffic light please like subdl into opensubtitles.com API
        // and Login"): two rows as with subdl.com — address and login are two pieces of information. The
        // address answers to the key alone (`/infos/formats`), the login needs the
        // account fields (`/infos/user` and `/login`).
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

        // F-M1159 (operator order 25.12.2026: "Der 5 free downloads für os bitte rausnehmen. Os requires
        // configuration api plus login"): there is no anonymous use any more. Without an account the
        // row is a warning that says what is missing — it is not a green line quoting a price.
        if (!HatKonto)
        {
            lichter.Add(new SourceStatusLight(LoginLightKey, LoginLightLabel, SourceHealth.Warn,
                Configured: false, Message: "not configured — API key and login required"));
        }
        else
        {
            try
            {
                // F-M828: no remembered session — every check is a login.
                OsAccount konto = await client.AccountAsync(ct, freshSignIn: true).ConfigureAwait(false);
                if (konto.Ok)
                {
                    limit = konto.Allowed;
                    remaining = konto.Remaining;
                    reset = konto.ResetUtc is { } frist ? new DateTimeOffset(frist, TimeSpan.Zero) : null;
                    lichter.Add(new SourceStatusLight(LoginLightKey, LoginLightLabel, SourceHealth.Good,
                        Configured: true, Message: "OK"));
                }
                else
                {
                    lichter.Add(new SourceStatusLight(LoginLightKey, LoginLightLabel,
                        konto.Status is 401 or 403 ? SourceHealth.Bad : SourceHealth.Warn,
                        Configured: true,
                        Message: konto.Reason ?? "HTTP " + konto.Status.ToString(CultureInfo.InvariantCulture)));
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

        // F-M816: may this key upload? The sentence sits on the API row (that is the place for the
        // state of the key), and only when this source's upload direction is switched on.
        string? abgabe = await UploadNoteAsync(client, ct).ConfigureAwait(false);
        if (abgabe is not null)
        {
            int stelle = lichter.FindIndex(l => string.Equals(l.Key, ApiLightKey, StringComparison.Ordinal));
            if (stelle >= 0)
            {
                lichter[stelle] = lichter[stelle] with { Message = lichter[stelle].Message + " · " + abgabe };
            }
        }

        uhr.Stop();
        return new SourceStatusAnswer(
            Key,
            lichter,
            DownloadLimit: limit,
            DownloadRemaining: remaining,
            ResetAtUtc: reset,
            LatencyMs: uhr.ElapsedMilliseconds);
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

        // F-M818: the counter hangs on the account (`/infos/user` requires a token, measured). Without an account
        // there is thus nothing to count — and no row: "no number" is a statement, not a zero
        // (F-M733). F-M1159: and no fetch either — the source is not used without an account.
        if (!HatKonto)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            return new SourceQuotaAnswer(SourceQuotaState.Unreadable, Reason: "not configured: API key and login required");
        }

        try
        {
            OsAccount konto = await client.AccountAsync(ct).ConfigureAwait(false);
            if (!konto.Ok)
            {
                // F-M839: the account carries a quota, it just cannot be read right now — the
                // row therefore stays and names the reason, instead of disappearing with the bar.
                return new SourceQuotaAnswer(
                    SourceQuotaState.Unreadable,
                    Reason: konto.Reason ?? "HTTP " + konto.Status.ToString(CultureInfo.InvariantCulture))
                {
                    KeepsQuota = true,
                };
            }

            return new SourceQuotaAnswer(
                konto.Remaining <= 0 ? SourceQuotaState.Spent : SourceQuotaState.Available,
                konto.Allowed,
                konto.Remaining,
                konto.ResetUtc is { } frist ? new DateTimeOffset(frist, TimeSpan.Zero) : null,
                // F-M811: the tier comes from the same self-report as the numbers (`level`), with
                // VIP accounts with the suffix that explains the 1,000 fetches.
                Plan: string.IsNullOrWhiteSpace(konto.Level) ? null : (konto.Vip ? konto.Level + " (VIP)" : konto.Level))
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
    /// F-M816: the suffix for the lamp when the consumer key may not upload — <c>null</c> when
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
        // Operator correction 29.11.2026: "and only if upload for subdl is switched on" — it is asked
        // only when THIS source's upload direction is on. Otherwise the probe would be an API call without
        // an addressee.
        if (!_settings.Switch(SourceSwitches.UploadField))
        {
            return null;
        }

        long jetzt = _context.Clock.GetUtcNow().ToUnixTimeSeconds();
        if (_erlaubnisWert == OsUploadPermission.NotEnabled && jetzt - _erlaubnisZeit < 3600)
        {
            return _erlaubnisSatz;
        }

        if (_erlaubnisWert == OsUploadPermission.Granted && jetzt - _erlaubnisZeit < 3600)
        {
            return null;
        }

        OsUploadPermission erlaubnis = await client.CheckUploadPermissionAsync(ct).ConfigureAwait(false);
        _erlaubnisWert = erlaubnis;
        _erlaubnisZeit = jetzt;

        // Operator instruction 29.11.2026: "API key not allowed for upload" — short, and exactly what the
        // source says. No sentence about the switch, no explanation on the lamp.
        return erlaubnis == OsUploadPermission.NotEnabled ? _erlaubnisSatz : null;
    }

    /// <summary>
    /// The client of this query — with the passed HttpClient and the access from the own file.
    /// </summary>
    /// <returns>The client.</returns>
    /// <summary>
    /// Gets a value indicating whether the account fields are set. F-M818: only then there are numbers
    /// (`/infos/user` requires a token) — the key alone carries search and fetch, but no
    /// counter.
    /// </summary>
    // F-M820: the two rows of the lamp, named as with subdl.com (address and login).
    private const string ApiLightKey = "os";
    private const string ApiLightLabel = "OpenSubtitles.com API";
    private const string LoginLightKey = "osLogin";
    private const string LoginLightLabel = "OpenSubtitles.com Login";

    private bool HatKonto
        => _settings.Text(OsEngine.FieldAccount).Length > 0 && _settings.Secret(OsEngine.FieldPassword).Length > 0;

    private OpenSubtitlesClient Client()
    {
        var client = new OpenSubtitlesClient(_context.Http, _context.Clock)
        {
            ApiKey = _settings.Secret(OsEngine.FieldApiKey),
            Username = _settings.Text(OsEngine.FieldAccount),
            Password = _settings.Secret(OsEngine.FieldPassword),
        };

        // F-M816: the channel hangs on here too. Measured on 29.11.2026: the self-report built its
        // client without a subscription, so the probe wrote into the void (0 trace lines) — the same gap that
        // F-M814 closed for the engine, only one level deeper. Without this row the question
        // "did you ask?" cannot be answered for lamp and quota.
        if (_context.Trace is not null)
        {
            client.DebugTrace += _context.Trace;
        }

        return client;
    }
}
