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
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M547: die eine Pause, die an einer EXTERNEN Anfrage haengt — und nur dort.
/// <para>
/// Operator-Regel vom 16.11.2026: „Und nur wenn eine externe api tmdb,subdl gefragt wird oder tvst/mst
/// das api rate limit (einstellbar 0.5 sec) einziehen. Immer danach. Sonst keine limits." Der Wert ist
/// <see cref="Configuration.PluginConfiguration.MinCallPauseSec"/> (Default 0,5 s); 0 schaltet die Pause
/// ab.
/// </para>
/// <para>
/// Sie wird von <see cref="PacingHandler"/> gezogen, der in JEDER HTTP-Kette des Plugins sitzt. Damit
/// gilt sie fuer TMDb, SubDL, tvsubtitles und moviesubtitles gleichzeitig, ohne dass ein Client, ein
/// Aufrufer oder eine neue Quelle davon wissen muss — jede Antwort wird bezahlt, jede vergessene Stelle
/// gibt es nicht.
/// </para>
/// </summary>
public static class ExternalApiPacer
{
    /// <summary>Default pause after an external call, in milliseconds (0,5 s).</summary>
    public const int DefaultPauseMs = 500;

    private static int _pauseMs = DefaultPauseMs;

    /// <summary>
    /// F-M953: die Aussetzung während einer Engine-Schleife. Sie gilt nur für den Kontext, der sie
    /// geöffnet hat (AsyncLocal), damit ein zweiter Lauf im selben Prozess seine Pause behält.
    /// </summary>
    private static readonly System.Threading.AsyncLocal<bool> _suspended = new();

    /// <summary>
    /// F-M955: Ende des letzten externen Aufrufs — der Anker, ab dem der nächste seinen Abstand
    /// rechnet. Prozessweit geteilt wie bei den Transfers (F-M594).
    /// </summary>
    private static DateTime _lastCallEndUtc = DateTime.MinValue;

    /// <summary>F-M955: Schloss um den Anker.</summary>
    private static readonly object _slotLock = new();

    /// <summary>
    /// F-M956: wie viele echte Aufrufe in der laufenden Engine-Schleife stecken. Nur wenn hier etwas
    /// steht, ist die Pause des Eintrags fällig — „nichts gefragt" kostet nichts.
    /// </summary>
    private static int _sweepCalls;

    /// <summary>F-M956: die Anzahl der echten Aufrufe der laufenden Engine-Schleife.</summary>
    public static int SweepCalls => Volatile.Read(ref _sweepCalls);

    /// <summary>Gets the pause that is currently drawn after each external call.</summary>
    public static int PauseMs => Volatile.Read(ref _pauseMs);

    /// <summary>
    /// Sets the pause from the configuration value. A negative value means „derive from the transfer
    /// rate" in the limiter's language; here it means the documented default.
    /// </summary>
    /// <param name="minCallPauseSec">Configured pause in seconds (-1 = default).</param>
    public static void Configure(double minCallPauseSec)
    {
        int ms = minCallPauseSec < 0
            ? DefaultPauseMs
            : (int)System.Math.Round(minCallPauseSec * 1000);
        Volatile.Write(ref _pauseMs, ms < 0 ? 0 : ms);
    }

    /// <summary>
    /// Waits the configured pause after an external call. A pause of 0 returns immediately — that is the
    /// operator's „sonst keine limits".
    /// </summary>
    /// <param name="ct">Cancellation token of the run.</param>
    /// <returns>A task that completes after the pause.</returns>
    public static async Task AfterCallAsync(CancellationToken ct)
    {
        // F-M953 (Betreiber-Anweisung 10.12.2026, wörtlich: „das api rate limit global über alle
        // suchen der engines für den jeweiligen item gilt … wenn dann noch nicht rate limit
        // verbraucht ist die Differenz warten"): während der Engine-Schleife eines Eintrags fällt
        // die Pause nach jedem Aufruf weg. Der Eintrag bezahlt sie EINMAL — der Ablauf misst die
        // Schleife und wartet nur die fehlende Differenz.
        if (_suspended.Value)
        {
            return;
        }

        int ms = PauseMs;
        if (ms > 0 && !ct.IsCancellationRequested)
        {
            await Task.Delay(ms, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// F-M956: zählt einen echten Aufruf, der jetzt rausgeht. Während einer Engine-Schleife (F-M953)
    /// ist das der einzige Grund, warum der Eintrag am Ende überhaupt etwas zahlt.
    /// </summary>
    public static void NoteCallStarted()
    {
        if (_suspended.Value)
        {
            Interlocked.Increment(ref _sweepCalls);
        }
    }

    /// <summary>
    /// F-M955: wartet den Abstand VOR dem Aufruf — gemessen ab dem Ende des letzten Aufrufs.
    /// <para>
    /// Betreiber-Anweisung 10.12.2026, wörtlich: „Auch den tmdb api können wir umstellen auf letzter
    /// api call beendet und jetztiger api call start. Wenn noch api rate limit gewartet werden muss,
    /// dass vor dem start tun." Bis 12.4.2.72 wurde NACH jeder Antwort blind gewartet; was der
    /// Aufrufer zwischen zwei Aufrufen arbeitete, kam obendrauf. Jetzt zählt es mit: gewartet wird nur
    /// die fehlende Differenz, und zwar bevor die Anfrage rausgeht.
    /// </para>
    /// </summary>
    /// <param name="ct">Cancellation token des Laufs.</param>
    /// <returns>Ein Task, der fertig ist, wenn der Slot erreicht ist.</returns>
    public static async Task WaitForApiSlotAsync(CancellationToken ct)
    {
        if (_suspended.Value)
        {
            return;
        }

        int ms = PauseMs;
        if (ms <= 0)
        {
            return;
        }

        DateTime anker;
        lock (_slotLock)
        {
            anker = _lastCallEndUtc;
        }

        if (anker == DateTime.MinValue)
        {
            return;
        }

        TimeSpan warten = anker.AddMilliseconds(ms) - DateTime.UtcNow;
        if (warten <= TimeSpan.Zero)
        {
            return;
        }

        await Task.Delay(warten, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// F-M955: setzt den Anker auf JETZT — nach einer Anfrage, die wirklich stattgefunden hat, auch
    /// wenn sie mit einem Fehlerstatus antwortete. Während einer Engine-Schleife (F-M953) passiert
    /// nichts: dort bezahlt der Eintrag am Ende einmal.
    /// </summary>
    public static void MarkCallEnd()
    {
        if (_suspended.Value)
        {
            return;
        }

        lock (_slotLock)
        {
            _lastCallEndUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// F-M953: der Eintrag hat sein Rate-Limit bezahlt — der Anker rückt auf JETZT, damit der nächste
    /// Aufruf außerhalb der Schleife ab hier rechnet und nicht doppelt zahlt.
    /// </summary>
    public static void MarkPausePaid()
    {
        lock (_slotLock)
        {
            _lastCallEndUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// F-M953: setzt die Pause nach dem Aufruf für die Dauer einer Engine-Schleife aus. Der
    /// Aufrufer bezahlt das Rate-Limit danach einmal für den ganzen Eintrag.
    /// </summary>
    /// <returns>Ein Bereich, der die Aussetzung beim Verlassen wieder aufhebt.</returns>
    public static IDisposable SuspendForSweep()
    {
        Interlocked.Exchange(ref _sweepCalls, 0);   // F-M956: die Schleife beginnt bei null
        bool vorher = _suspended.Value;
        _suspended.Value = true;
        return new SweepScope(vorher);
    }

    /// <summary>F-M953: stellt den vorherigen Zustand wieder her.</summary>
    private sealed class SweepScope : IDisposable
    {
        private readonly bool _vorher;

        /// <summary>Initialisiert den Bereich.</summary>
        /// <param name="vorher">Der Zustand vor dem Öffnen.</param>
        public SweepScope(bool vorher) => _vorher = vorher;

        /// <summary>Hebt die Aussetzung auf.</summary>
        public void Dispose() => _suspended.Value = _vorher;
    }
}
