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
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// F-M730: a source's self-report WITHOUT an account — one question to its home page. That is exactly
/// the question the status page asked for tvst and mst, only earlier with its own code in the
/// page itself. The HttpClient is passed in (boundary rule b); there are no credentials.
/// </summary>
public sealed class ReachabilityStatus : ISourceStatus
{
    private readonly SourceEngineContext _context;
    private readonly string _lightKey;
    private readonly string _label;
    private readonly string _url;
    private readonly Func<string?>? _zusatz;
    private readonly TimeSpan? _zeitlimit;

    /// <summary>
    /// Initializes a new instance of the <see cref="ReachabilityStatus"/> class.
    /// </summary>
    /// <param name="key">The key of the source — the same value the store keeps.</param>
    /// <param name="lightKey">What the status page hangs the tile on (data value, shorter than the source key).</param>
    /// <param name="label">The label in plain text.</param>
    /// <param name="baseUrl">The address that is requested.</param>
    /// <param name="context">What the plugin passes in (HttpClient, Logger).</param>
    /// <param name="zeitlimit">
    /// F-M1063: this indicator's own time limit; without a value the 20 s of the interface apply.
    /// </param>
    /// <param name="zusatz">
    /// F-M871: what the source last said about its own behaviour (for instance "films only" when a
    /// series was asked for). Reachability alone says nothing about whether the source could be
    /// asked at all — the line names both.
    /// </param>
    public ReachabilityStatus(
        string key,
        string lightKey,
        string label,
        string baseUrl,
        SourceEngineContext context,
        Func<string?>? zusatz = null,
        TimeSpan? zeitlimit = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(lightKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentNullException.ThrowIfNull(context);

        Key = key;
        _lightKey = lightKey;
        _label = label;
        _url = baseUrl.TrimEnd('/') + "/";
        _context = context;
        _zusatz = zusatz;
        _zeitlimit = zeitlimit;
    }

    /// <inheritdoc />
    public string Key { get; }

    /// <inheritdoc />
    public string Name => _label;

    /// <summary>
    /// Gets the own time limit (F-M1063) — set by the registry, otherwise 20 s.
    /// </summary>
    public TimeSpan StatusTimeout => _zeitlimit ?? TimeSpan.FromSeconds(20);

    /// <summary>
    /// F-M871: the state of the address and the state of the last question stand in ONE line, separated
    /// by " · ". When the suffix is missing, the line stays as it was.
    /// </summary>
    /// <param name="meldung">What the probe returned.</param>
    /// <returns>The message, with the source's suffix where there is one.</returns>
    private string MitZusatz(string meldung)
    {
        string? zusatz = _zusatz?.Invoke();
        return string.IsNullOrWhiteSpace(zusatz) ? meldung : meldung + " · " + zusatz;
    }

    /// <inheritdoc />
    public Task<SourceQuotaAnswer> QuotaAsync(bool forDownload, CancellationToken ct)
        => Task.FromResult(new SourceQuotaAnswer(
            SourceQuotaState.Unreadable,
            Reason: "this source keeps no quota"));   // F-M733: the CanQuota capability already says that up front

    /// <inheritdoc />
    public async Task<SourceStatusAnswer> StatusAsync(CancellationToken ct)
    {
        var uhr = Stopwatch.StartNew();
        SourceStatusLight licht;
        try
        {
            using var resp = await _context.Http.GetAsync(_url, ct).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            var gesundheit = resp.IsSuccessStatusCode
                ? SourceHealth.Good
                : resp.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests
                    ? SourceHealth.Warn
                    : SourceHealth.Bad;

            licht = new SourceStatusLight(
                _lightKey,
                _label,
                gesundheit,
                Configured: true,
                // F-M742: "reachable" means reachable — the code belongs to it only when it has
                // something to say.
                Message: MitZusatz(resp.IsSuccessStatusCode ? "reachable" : $"HTTP {code}"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _context.Logger.LogDebug("[Sub Scribe-Q] {Source} status: {Msg}", Key, ex.Message);
            licht = new SourceStatusLight(_lightKey, _label, SourceHealth.Bad, Configured: true, Message: MitZusatz(ex.Message));
        }

        uhr.Stop();
        return new SourceStatusAnswer(
            Key,
            new List<SourceStatusLight> { licht },
            LatencyMs: uhr.ElapsedMilliseconds);
    }
}
