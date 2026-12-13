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

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// F-M1002 (Betreiber-Auftrag 13.12.2026: „Eine Gesamtprobe statt Zahlenjagd"): die Upload-Seite
/// zaehlt nach derselben Regel wie die Download-Seite — Dateien und Untertitel sind zwei Zahlen.
/// <para>
/// Die Regel steht hier EINMAL. Der Lauf bucht ueber diese Funktion, und der Pruefstand
/// (<see cref="Api.StatsProbe"/>) ruft dieselbe — sonst bewiese der Test eine Kopie.
/// </para>
/// </summary>
public static class UploadCount
{
    /// <summary>
    /// Eine einzelne Abgabe: je annehmender Quelle eine Datei mit einem Untertitel. Wird sie von
    /// zwei Quellen angenommen, sind das zwei Dateien und zwei Untertitel — nicht eine.
    /// </summary>
    /// <param name="acceptedSources">Anzahl der Quellen, die die Abgabe angenommen haben.</param>
    /// <returns>Dateien und Untertitel.</returns>
    public static (int Files, int Subs) ForSingle(int acceptedSources)
    {
        int n = Math.Max(1, acceptedSources);
        return (n, n);
    }

    /// <summary>
    /// Ein angenommener Staffelpack: EINE Datei (der Behaelter) mit so vielen Untertiteln, wie er
    /// Mitglieder hat. Der Pack zaehlt nicht zusaetzlich als Einzelabgabe.
    /// </summary>
    /// <param name="members">Zahl der Mitglieder im angenommenen Behaelter.</param>
    /// <returns>Dateien (immer 1) und Untertitel.</returns>
    public static (int Files, int Subs) ForPack(int members)
    {
        return (1, Math.Max(1, members));
    }
}
