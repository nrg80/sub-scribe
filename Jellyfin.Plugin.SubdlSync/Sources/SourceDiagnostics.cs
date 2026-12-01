// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY;
// without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details.

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// F-M769: was eine Quelle über ihren EIGENEN letzten Netzzustand sagen kann — der Status der letzten
/// Antwort, wie viele Einträge ihr Weg wegen einer falschen Feldangabe verworfen hat, warum ein Behälter
/// nicht nutzbar war, und welche Nummer sie gerade selbst aufgelöst hat.
/// <para>
/// WARUM ES DIESE AUSKUNFT GIBT. Diese vier Angaben standen im Ablauf als Vergleiche auf genau eine
/// Quelle (<c>quelle == TvSubtitles</c>, dreimal, plus die Filmnummer der Film-Adresse) — sie sind aber
/// Beobachtungen der Quelle über ihren eigenen Weg, keine Entscheidungen des Laufs. Wer sie hinter diese
/// Schnittstelle legt, lässt den Ablauf fragen und die Quelle antworten: eine fünfte Quelle mit eigenem
/// Weg bringt ihre Auskunft mit, ohne dass der Ablauf sie kennen muss.
/// </para>
/// <para>
/// Alles darf fehlen: <c>0</c> heisst „nichts gesehen", <c>null</c> „nichts aufgelöst". Wer keine Auskunft
/// führt, liefert <c>null</c> als Ganzes (<see cref="SourceCapabilities.Diagnostics"/>).
/// </para>
/// </summary>
public interface ISourceDiagnostics
{
    /// <summary>Gets der HTTP-Status der letzten Antwort dieses Wegs, 0 wenn keine gelesen wurde.</summary>
    int LastStatus { get; }

    /// <summary>Gets die Einträge, die der Weg wegen einer falschen Feldangabe verworfen hat.</summary>
    int FormatRejected { get; }

    /// <summary>Gets warum der letzte Behälter nicht nutzbar war, oder null.</summary>
    string? ContainerError { get; }

    /// <summary>
    /// Gets die Nummer, unter der die Quelle das Medium gerade selbst aufgelöst hat, oder null. Der Lauf
    /// merkt sie sich im Bestand — <see cref="MediaNumberField"/> sagt, in welchem Feld.
    /// </summary>
    string? ResolvedMediaNumber { get; }

    /// <summary>Gets das Bestandsfeld, in das <see cref="ResolvedMediaNumber"/> gehört; leer = keines.</summary>
    string MediaNumberField { get; }
}
