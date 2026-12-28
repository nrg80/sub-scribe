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
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M1198: advances <see cref="ExternalApiPacer"/> for every real HTTP call, per host.
/// <para>
/// The handler sits inside the chain, directly above the transport handler. The pause is waited
/// BEFORE the request goes out and the anchor is set AFTER the response (or exception) returns.
/// A cache handler that wraps this handler therefore never pays for a cache hit.
/// </para>
/// </summary>
public sealed class PacingHandler : DelegatingHandler
{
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

        await ExternalApiPacer.WaitForApiSlotAsync(host, cancellationToken).ConfigureAwait(false);

        try
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            ExternalApiPacer.MarkCallEnd(host);
            return response;
        }
        catch
        {
            ExternalApiPacer.MarkCallEnd(host);
            throw;
        }
    }
}
