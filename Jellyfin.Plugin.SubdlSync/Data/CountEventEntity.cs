// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
namespace Jellyfin.Plugin.SubScribe.Data;

/// <summary>
/// F-M1006: ein gezaehlter Vorgang — eine Zeile, die nie ueberschrieben wird.
/// <para>
/// Der Anlass: die Summenzeile <c>status_stats</c> wurde direkt fortgeschrieben. Ein Lauf, der seine
/// Zahlen zweimal meldet (Wiederholung nach einem Fehlschlag, Neustart mitten im Schreiben), zaehlte
/// sie zweimal — und eine verlorene Zeile liess sich hinterher nicht mehr herstellen, weil es keine
/// Quelle gab, aus der man sie haette neu bauen koennen.
/// </para>
/// <para>
/// Deshalb steht jedes Delta jetzt als eigene Zeile hier. Die Kennung ist
/// <c>&lt;vorgang&gt;|&lt;spalte&gt;</c>: derselbe Vorgang kann seine Zahl beliebig oft melden, sie
/// landet genau einmal. Die Summenzeile ist nur noch die abgeleitete Anzeige davon.
/// </para>
/// </summary>
public class CountEventEntity
{
    /// <summary>Kennung des Ereignisses — <c>&lt;Vorgang&gt;|&lt;Spalte&gt;</c>, damit ein Vorgang je Spalte genau einmal zaehlt.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Die Spalte der Statistik, die dieses Ereignis fortschreibt (z. B. <c>Uploaded</c>).</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Das Delta dieses Vorgangs in dieser Spalte.</summary>
    public long Units { get; set; }

    /// <summary>Wann der Vorgang gebucht wurde (UTC).</summary>
    public System.DateTime CreatedAt { get; set; }
}
