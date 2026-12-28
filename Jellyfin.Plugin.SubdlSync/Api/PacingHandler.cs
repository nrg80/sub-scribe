// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
//
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.
using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M1198: advances <see cref="ExternalApiPacer"/> for every real HTTP call, per host.
/// F-M1199/F-M1201: a 429 is retried up to three times inside the same API pacing before it counts as a strike.
/// <para>
/// The handler sits inside the chain, directly above the transport handler. The pause is waited
/// BEFORE the request goes out and the anchor is set AFTER the response (or exception) returns.
/// A cache handler that wraps this handler therefore never pays for a cache hit.
/// </para>
/// </summary>
public sealed class PacingHandler : DelegatingHandler
{
    /// <summary>
    /// Number of retries for HTTP 429 responses before the status is handed back to the caller.
    /// F-M1201: three retries, i.e. four attempts total.
    /// </summary>
    public const int RateLimitRetries = 3;

    /// <summary>
    /// Optional log channel for retry lines, wired by the registrator like <see cref="TransientRetryHandler.Log"/>.
    /// </summary>
    public Action<string>? Log { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="PacingHandler"/> class.
    /// </summary>
    /// <param name="inner">The handler that performs the actual request.</param>
    public PacingHandler(HttpMessageHandler inner)
        : base(inner)
    {
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string host = string.IsNullOrWhiteSpace(request.RequestUri?.Host)
            ? "default"
            : request.RequestUri.Host.ToLowerInvariant();

        int maxAttempts = RateLimitRetries + 1;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            await ExternalApiPacer.WaitForApiSlotAsync(host, cancellationToken).ConfigureAwait(false);

            HttpResponseMessage response;
            try
            {
                response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                ExternalApiPacer.MarkCallEnd(host);
            }
            catch
            {
                ExternalApiPacer.MarkCallEnd(host);
                throw;
            }

            bool isRateLimited = response.StatusCode == HttpStatusCode.TooManyRequests;
            bool hasNoBody = request.Content == null;
            if (isRateLimited && hasNoBody)
            {
                bool canRetry = attempt < maxAttempts;
                int waitMs = ExternalApiPacer.RetryWaitMs(attempt);
                Log?.Invoke($"429 von {host} — Versuch {attempt} von {maxAttempts}, Warte-Staffel {waitMs} ms{(canRetry ? ", neuer Versuch" : ", wird an Aufrufer zurueckgegeben")} (F-M1199/F-M1201)");

                if (!canRetry)
                {
                    return response;
                }

                response.Dispose();

                if (waitMs > 0)
                {
                    await Task.Delay(waitMs, cancellationToken);
                }

                continue;
            }

            return response;
        }

        // The loop always returns or continues; this path is unreachable.
        throw new InvalidOperationException("PacingHandler retry loop exited without a response.");
    }
}

