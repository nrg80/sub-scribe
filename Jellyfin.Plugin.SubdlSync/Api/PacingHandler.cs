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
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M547: advances <see cref="ExternalApiPacer"/> after EVERY external request — one place for all
/// sources.
/// <para>
/// The handler sits INSIDE, directly above the <c>SocketsHttpHandler</c> and below
/// <c>TransientRetryHandler</c>. That way every single attempt is paid for: a retry
/// is one more real request and must not come free. A DelegatingHandler was chosen deliberately
/// instead of pauses at the call sites — the callers are SubDL (15 places), TMDb (13),
/// tvsubtitles and moviesubtitles; a forgotten place would be a silent exception, and new sources
/// inherit the rule here without any action of their own.
/// </para>
/// </summary>
public sealed class PacingHandler : DelegatingHandler
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PacingHandler"/> class.
    /// </summary>
    /// <param name="inner">The handler that performs the actual request.</param>
    /// <param name="tmdbSlot">F-M955: only the TMDb chain keeps the gap BEFORE the call
    /// (<c>true</c>). The source chains pay after the response as before; for them the pause
    /// per entry applies (F-M953).</param>
    public PacingHandler(HttpMessageHandler inner, bool tmdbSlot = false)
        : base(inner)
    {
        _tmdbSlot = tmdbSlot;
    }

    /// <summary>F-M955: whether this chain keeps the gap before the call.</summary>
    private readonly bool _tmdbSlot;

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // F-M955 (operator correction 10.12.2026: "api call difference dedicated to tmdb calls was
        // meant"): ONLY the TMDb chain keeps the gap BEFORE the call — "last api call finished
        // and current api call starts", only the missing difference. During an engine loop
        // (F-M953) it does not wait; there the entry pays once at the end.
        if (_tmdbSlot)
        {
            await ExternalApiPacer.WaitForApiSlotAsync(cancellationToken).ConfigureAwait(false);
        }

        ExternalApiPacer.NoteCallStarted();   // F-M956: a real call is going out now

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (_tmdbSlot)
        {
            // F-M955: the mark sets the END of the request — also on an error status, because the
            // request did take place.
            ExternalApiPacer.MarkCallEnd();
            return response;
        }

        // The source chains: the pause AFTER the response as before, also on an error status.
        await ExternalApiPacer.AfterCallAsync(cancellationToken).ConfigureAwait(false);
        return response;
    }
}
