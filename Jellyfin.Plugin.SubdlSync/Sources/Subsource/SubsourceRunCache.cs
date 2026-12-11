// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it under
// the terms of the GNU General Public License as published by the Free Software
// Foundation, either version 3 of the License, or (at your option) any later
// version.
//
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Sources.Subsource;

/// <summary>
/// F-M962: ein Zwischenspeicher, der genau EINEN Lauf lang lebt. Er hält die Antworten, die für
/// mehrere Folgen desselben Titels identisch sind, und gibt sie beim zweiten Aufruf ohne zweite
/// Anfrage zurück.
/// <para>
/// WARUM DAS NÖTIG IST. subsource.net hat KEINEN Folgen-Parameter: <c>/subtitles?movieId=…</c>
/// liefert immer die ganze Staffel. Die Suche nach dem Titel ebenso — bei einer Serie ist das eine
/// Nummer JE STAFFEL. Ein Lauf fragt trotzdem je Folge, weil der Ablauf in Folgen denkt; ohne
/// Zwischenspeicher kostet eine Staffel mit acht Folgen acht identische Suchen. Gemessen am Lauf
/// vom 11.12.2026: 231 Suchen für 45 verschiedene (Titel, Staffel) — Faktor 5,1 ohne neuen Inhalt.
/// </para>
/// <para>
/// WAS ER NICHT TUT. Er speichert keine Fehlschläge: eine Antwort, die <c>keep</c> ablehnt (HTTP
/// 429, Zeitüberschreitung, leerer Fehler), wird sofort wieder entfernt, damit ein späterer Aufruf
/// es erneut versucht. Und er lebt nicht über den Lauf hinaus — die Engine wird je Lauf gebaut, der
/// Speicher mit ihr. Ein Neustart des Laufs heißt: frische Abfrage.
/// </para>
/// <para>
/// NEBENLÄUFIGKEIT. Der Lauf fragt mehrere Medien gleichzeitig. Zwei gleichzeitige Aufrufe mit
/// demselben Schlüssel dürfen nicht zwei Anfragen auslösen; deshalb liegt im Fach eine
/// <see cref="Lazy{T}"/> mit <see cref="LazyThreadSafetyMode.ExecutionAndPublication"/>, und nur der
/// Gewinner des <c>GetOrAdd</c> baut.
/// </para>
/// </summary>
/// <typeparam name="T">Der Typ der Antwort (eine Klasse; ein Wertetyp hätte keinen Nutzen).</typeparam>
public sealed class SubsourceRunCache<T>
    where T : class
{
    private readonly ConcurrentDictionary<string, Lazy<Task<T>>> _faecher =
        new(StringComparer.Ordinal);

    private int _treffer;
    private int _bauten;

    /// <summary>
    /// Gets wie oft eine Antwort aus dem Speicher kam, ohne dass gebaut wurde. Die Zahl ist die
    /// Rechnung hinter F-M962: gesparte Anfragen = Treffer.
    /// </summary>
    public int Hits => Volatile.Read(ref _treffer);

    /// <summary>
    /// Gets wie oft tatsächlich gebaut (also gefragt) wurde.
    /// </summary>
    public int Builds => Volatile.Read(ref _bauten);

    /// <summary>
    /// Holt die Antwort für <paramref name="key"/> — aus dem Speicher, wenn sie schon da ist, sonst
    /// über <paramref name="build"/>.
    /// </summary>
    /// <param name="key">Der Schlüssel; er muss die Anfrage vollständig beschreiben.</param>
    /// <param name="build">Die Anfrage, die nur beim ersten Aufruf läuft.</param>
    /// <param name="keep">Urteil über die Antwort: falsch heißt „nicht behalten" (Fehler).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die Antwort — dieselbe Instanz für denselben Schlüssel.</returns>
    public async Task<T> GetAsync(string key, Func<Task<T>> build, Func<T, bool> keep, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(keep);

        var eigenes = new Lazy<Task<T>>(
            () =>
            {
                Interlocked.Increment(ref _bauten);
                return build();
            },
            LazyThreadSafetyMode.ExecutionAndPublication);

        Lazy<Task<T>> fach = _faecher.GetOrAdd(key, eigenes);
        if (!ReferenceEquals(fach, eigenes))
        {
            Interlocked.Increment(ref _treffer);
        }

        T antwort;
        try
        {
            antwort = await fach.Value.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // Ein abgebrochener oder gescheiterter Bau bleibt nicht im Speicher: der nächste Aufruf
            // soll es erneut versuchen dürfen. Entfernt wird nur DIESES Fach, kein neueres.
            _faecher.TryRemove(new KeyValuePair<string, Lazy<Task<T>>>(key, fach));
            throw;
        }

        if (!keep(antwort))
        {
            _faecher.TryRemove(new KeyValuePair<string, Lazy<Task<T>>>(key, fach));
        }

        return antwort;
    }
}
