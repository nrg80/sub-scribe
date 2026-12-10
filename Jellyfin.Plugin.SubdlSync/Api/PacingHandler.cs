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
/// F-M547: zieht <see cref="ExternalApiPacer"/> nach JEDER externen Anfrage — eine Stelle fuer alle
/// Quellen.
/// <para>
/// Der Handler sitzt INNEN, direkt ueber dem <c>SocketsHttpHandler</c> und unter
/// <c>TransientRetryHandler</c>. Damit wird jeder einzelne Versuch bezahlt: ein Wiederholungsversuch
/// ist eine echte Anfrage mehr und darf nicht kostenlos sein. Ein DelegatingHandler wurde bewusst
/// gewaehlt statt Pausen an den Aufrufstellen — die Aufrufer sind SubDL (15 Stellen), TMDb (13),
/// tvsubtitles und moviesubtitles; eine vergessene Stelle waere eine stille Ausnahme, und neue Quellen
/// erben die Regel hier ohne Zutun.
/// </para>
/// </summary>
public sealed class PacingHandler : DelegatingHandler
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PacingHandler"/> class.
    /// </summary>
    /// <param name="inner">The handler that performs the actual request.</param>
    /// <param name="tmdbSlot">F-M955: nur die TMDb-Kette haelt den Abstand VOR dem Aufruf
    /// (<c>true</c>). Die Quellen-Ketten zahlen wie bisher nach der Antwort; fuer sie gilt die Pause
    /// je Eintrag (F-M953).</param>
    public PacingHandler(HttpMessageHandler inner, bool tmdbSlot = false)
        : base(inner)
    {
        _tmdbSlot = tmdbSlot;
    }

    /// <summary>F-M955: ob diese Kette den Abstand vor dem Aufruf haelt.</summary>
    private readonly bool _tmdbSlot;

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // F-M955 (Betreiber-Korrektur 10.12.2026: „api call difference dedicated to tmdb calls war
        // gemeint"): NUR die TMDb-Kette haelt den Abstand VOR dem Aufruf — „letzter api call beendet
        // und jetztiger api call start", nur die fehlende Differenz. Waehrend einer Engine-Schleife
        // (F-M953) wartet sie nicht; dort bezahlt der Eintrag am Ende einmal.
        if (_tmdbSlot)
        {
            await ExternalApiPacer.WaitForApiSlotAsync(cancellationToken).ConfigureAwait(false);
        }

        ExternalApiPacer.NoteCallStarted();   // F-M956: ein echter Aufruf geht jetzt raus

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (_tmdbSlot)
        {
            // F-M955: die Marke setzt das ENDE der Anfrage — auch bei einem Fehlerstatus, denn die
            // Anfrage hat stattgefunden.
            ExternalApiPacer.MarkCallEnd();
            return response;
        }

        // Die Quellen-Ketten: wie bisher die Pause NACH der Antwort, auch bei einem Fehlerstatus.
        await ExternalApiPacer.AfterCallAsync(cancellationToken).ConfigureAwait(false);
        return response;
    }
}
