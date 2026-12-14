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
using Jellyfin.Plugin.SubScribe.Api;

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// F-M1002 (Betreiber-Auftrag 13.12.2026: „Eine Gesamtprobe statt Zahlenjagd"): die Upload-Seite
/// zaehlt nach derselben Regel wie die Download-Seite — Dateien und Untertitel sind zwei Zahlen.
/// <para>
/// F-M1030 (Betreiber, 14.12.2026: „Zip datei nehmen inhalte zählen"): gezaehlt wird, was
/// TATSAECHLICH abgegeben wurde — ein Archiv wird geoeffnet und seine Untertitel gezaehlt, kein
/// Wert wird aus der Mitgliederzahl des Plans geschlossen.
/// </para>
/// <para>
/// Die Regel steht hier EINMAL. Der Lauf bucht ueber diese Funktion, und der Pruefstand
/// (<see cref="Api.StatsProbe"/>) ruft dieselbe — sonst bewiese der Test eine Kopie.
/// </para>
/// </summary>
public static class UploadCount
{
    /// <summary>
    /// F-M1030: die Untertitel in EINEM abgegebenen Koerper — ein SRT ist einer, ein Archiv so
    /// viele, wie seine Eintraege hergeben. Dieselbe Zaehlung wie auf der Download-Seite
    /// (F-M1029), damit beide Richtungen dasselbe unter einem Untertitel verstehen.
    /// </summary>
    /// <param name="body">Der Koerper, wie er rausgeht.</param>
    /// <returns>Die Zahl der Untertitel darin, mindestens 1.</returns>
    public static int SubtitlesIn(byte[]? body)
    {
        return Math.Max(1, ArchiveDiskCache.CountSubtitleEntries(body));
    }

    /// <summary>
    /// Eine einzelne Abgabe: je annehmender Quelle eine Datei. Die Untertitel kommen aus dem
    /// Koerper, der an diese Quelle geht — ein SRT ist einer, ein Archiv mit zwei Fassungen
    /// (HI und Klartext) sind zwei. Wird dieselbe Abgabe von zwei Quellen angenommen, sind das
    /// zwei Dateien.
    /// </summary>
    /// <param name="acceptedSources">Anzahl der Quellen, die die Abgabe angenommen haben.</param>
    /// <param name="body">Der abgegebene Koerper; ohne Angabe zaehlt eine Abgabe als ein Untertitel.</param>
    /// <returns>Dateien und Untertitel.</returns>
    public static (int Files, int Subs) ForSingle(int acceptedSources, byte[]? body = null)
    {
        int n = Math.Max(1, acceptedSources);
        return (n, n * SubtitlesIn(body));
    }

    /// <summary>
    /// F-M1030: ein angenommener Staffelpack ist EINE Datei — der Behaelter. Wie viele Untertitel
    /// darin liegen, sagt der Behaelter selbst: ein fertiges Archiv wird geoeffnet und gezaehlt.
    /// Traegt der Auftrag keinen Koerper (SubDL baut seinen Behälter aus den Mitgliedsdateien),
    /// zaehlen die Mitglieder, die Inhalt mitbekommen haben — das sind genau seine Eintraege.
    /// Der Pack zaehlt nicht zusaetzlich als Einzelabgabe.
    /// </summary>
    /// <param name="container">Der Behaelter, wie er rausgeht (leer, wenn die Quelle ihn selbst baut).</param>
    /// <param name="membersWithContent">Mitglieder, die Inhalt mitbekommen haben.</param>
    /// <returns>Dateien (immer 1) und Untertitel.</returns>
    public static (int Files, int Subs) ForDeliveredContainer(byte[]? container, int membersWithContent)
    {
        int imKoerper = ArchiveDiskCache.CountSubtitleEntries(container);
        if (imKoerper > 0)
        {
            return (1, imKoerper);
        }

        return (1, Math.Max(1, membersWithContent));
    }

    /// <summary>
    /// Ein angenommener Staffelpack ohne Koerper: EINE Datei (der Behaelter) mit so vielen
    /// Untertiteln, wie er Mitglieder hat. Bleibt fuer Aufrufer, die nur die Zahl kennen; der Lauf
    /// selbst zaehlt ueber <see cref="ForDeliveredContainer"/>.
    /// </summary>
    /// <param name="members">Zahl der Mitglieder im angenommenen Behaelter.</param>
    /// <returns>Dateien (immer 1) und Untertitel.</returns>
    public static (int Files, int Subs) ForPack(int members)
    {
        return (1, Math.Max(1, members));
    }
}
