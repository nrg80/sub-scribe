// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Data;

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// F-M1006: die eine Stelle, an der ein Zaehler fortgeschrieben wird.
/// <para>
/// Jedes Delta wird zuerst als Ereignis gebucht (<see cref="CountEventEntity"/>). Die Summenzeile
/// <c>status_stats</c> wird nur dann angefasst, wenn das Buchen wirklich eine neue Zeile angelegt hat —
/// ein Vorgang, der seine Zahlen erneut meldet, aendert damit nichts mehr. Aus den Ereignissen laesst
/// sich die Summenzeile jederzeit neu bauen; sie ist Anzeige, nicht Wahrheit.
/// </para>
/// </summary>
public static class StatisticsLedger
{
    /// <summary>Die Spalten der Summenzeile, die ueber das Journal laufen.</summary>
    public static readonly string[] Columns =
    {
        "Uploaded", "UploadedSubs", "SeasonPacksUploaded", "SeasonPackSubsUploaded",
        "Downloaded", "DownloadedSubs", "SeasonPacksDownloaded", "SeasonPackSubs",
        "RejectedDownload", "RejectedUpload", "FittedToAudio", "FittedToSubtitle",
        "LanguageCodesAllocated", "LooseSubtitlesRenamed", "BrokenReported"
    };

    /// <summary>
    /// Bucht ein Delta. <paramref name="operationId"/> ist die Kennung des VORGANGs (ein Lauf, ein
    /// Reparaturlauf): sie entscheidet, ob diese Zahl schon gebucht wurde.
    /// </summary>
    /// <param name="db">Der Store.</param>
    /// <param name="operationId">Kennung des Vorgangs — bei Wiederholung dieselbe.</param>
    /// <param name="column">Spalte der Statistik.</param>
    /// <param name="units">Delta.</param>
    /// <returns>True, wenn dieses Delta neu gebucht wurde; false bei einer Wiederholung.</returns>
    public static bool Record(ScribeDbContext db, string operationId, string column, long units)
    {
        if (db == null || string.IsNullOrWhiteSpace(operationId) || units == 0)
        {
            return false;
        }

        int neu = db.ExecuteSql(
            "INSERT OR IGNORE INTO count_event (Id, Kind, Units, CreatedAt) VALUES ({0}, {1}, {2}, {3});",
            operationId + "|" + column,
            column,
            units,
            DateTime.UtcNow);
        return neu > 0;
    }

    /// <summary>True, wenn das Journal ueberhaupt Ereignisse kennt.</summary>
    /// <param name="db">Der Store.</param>
    /// <returns>True bei mindestens einem gebuchten Ereignis.</returns>
    public static bool HatEreignisse(ScribeDbContext db)
        => db.ExecuteScalar("SELECT COUNT(*) AS Value FROM count_event;") > 0;

    /// <summary>Schreibt eine Spalte auf den Stand des Journals (nur beim Heilen nach oben benutzt).</summary>
    /// <param name="db">Der Store.</param>
    /// <param name="column">Spalte der Statistik.</param>
    /// <param name="wert">Der neue Stand.</param>
    public static void SetzeSpalte(ScribeDbContext db, string column, long wert)
    {
        // F-M1006: der Spaltenname wird in die Anweisung eingesetzt — deshalb darf er NUR aus der
        // festen Liste kommen. Ein Name von aussen waere eine Einschleusung, kein Tippfehler.
        if (System.Array.IndexOf(Columns, column) < 0)
        {
            return;
        }

        db.ExecuteSql(
            "UPDATE status_stats SET " + column + " = {0}, Updated = {1} WHERE Id = 'status';",
            wert,
            DateTime.UtcNow);
    }

    /// <summary>Die Summe einer Spalte aus dem Journal, 0 wenn noch nichts gebucht wurde.</summary>
    /// <param name="db">Der Store.</param>
    /// <param name="column">Spalte der Statistik.</param>
    /// <returns>Summe der gebuchten Deltas.</returns>
    public static long Sum(ScribeDbContext db, string column)
        => db.ExecuteScalar("SELECT IFNULL(SUM(Units), 0) AS Value FROM count_event WHERE Kind = {0};", column);

    /// <summary>
    /// Baut die Summenzeile aus dem Journal neu und meldet die Spalten, in denen sie abwich. Aufgerufen
    /// beim Start: eine Zeile, deren Schreibvorgang verloren ging, heilt damit, statt stehen zu bleiben.
    /// </summary>
    /// <param name="db">Der Store.</param>
    /// <returns>Die Spalten mit (Journal, Zeile) bei Abweichung, leer wenn alles stimmt.</returns>
    public static Dictionary<string, (long Journal, long Zeile)> Rebuild(ScribeDbContext db)
    {
        var abweichungen = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
        var zeile = db.StatusStats.ReadFresh("status");
        if (zeile == null)
        {
            return abweichungen;
        }

        // F-M1006: Nur NACH OBEN heilen. Ein Bestand, der vor dem Journal entstanden ist, hat keine
        // Ereignisse — ein Neuaufbau wuerde ihn auf null setzen und damit Zahlen loeschen, die niemand
        // nachrechnen kann. Gemeldet wird beides; geschrieben nur der fehlende Zuwachs.
        if (!HatEreignisse(db))
        {
            return abweichungen;
        }

        foreach (var spalte in Columns)
        {
            long journal = Sum(db, spalte);
            long gespeichert = spalte switch
            {
                "Uploaded" => zeile.Uploaded,
                "UploadedSubs" => zeile.UploadedSubs,
                "SeasonPacksUploaded" => zeile.SeasonPacksUploaded,
                "SeasonPackSubsUploaded" => zeile.SeasonPackSubsUploaded,
                "Downloaded" => zeile.Downloaded,
                "DownloadedSubs" => zeile.DownloadedSubs,
                "SeasonPacksDownloaded" => zeile.SeasonPacksDownloaded,
                "SeasonPackSubs" => zeile.SeasonPackSubs,
                "RejectedDownload" => zeile.RejectedDownload,
                "RejectedUpload" => zeile.RejectedUpload,
                "FittedToAudio" => zeile.FittedToAudio,
                "FittedToSubtitle" => zeile.FittedToSubtitle,
                "LanguageCodesAllocated" => zeile.LanguageCodesAllocated,
                "LooseSubtitlesRenamed" => zeile.LooseSubtitlesRenamed,
                "BrokenReported" => zeile.BrokenReported,
                _ => 0
            };

            if (journal > gespeichert)
            {
                abweichungen[spalte] = (journal, gespeichert);
            }
        }

        return abweichungen;
    }
}
