// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using Jellyfin.Plugin.SubScribe.Data;

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// F-M1006: der Zaehler ist ein Journal, keine gepflegte Zahl.
/// <para>
/// Jedes gezaehlte Ereignis ist eine Zeile in <c>count_event</c>. Die Summe einer Spalte ist die
/// Auskunft — es gibt keine zweite Kopie mehr, die man fortschreiben, gegenlesen oder heilen muesste.
/// Die Kennung <c>&lt;Vorgang&gt;|&lt;Spalte&gt;</c> sorgt dafuer, dass ein Lauf, der seine Zahlen
/// zweimal meldet, genau einmal zaehlt.
/// </para>
/// <para>
/// Was vor dem Journal gezaehlt wurde, steht als <c>baseline</c>-Zeile darin: einmal beim ersten
/// Lesen aus der alten Summenzeile uebernommen, danach unveraendert. Damit bleibt die Geschichte
/// erhalten, ohne dass jemand sie pflegen muss.
/// </para>
/// </summary>
public static class StatisticsLedger
{
    /// <summary>Die Spalten, die im Journal liegen.</summary>
    public static readonly string[] Columns =
    {
        "Uploaded", "UploadedSubs", "SeasonPacksUploaded", "SeasonPackSubsUploaded",
        "Downloaded", "DownloadedSubs", "SeasonPacksDownloaded", "SeasonPackSubs",
        "RejectedDownload", "RejectedUpload", "FittedToAudio", "FittedToSubtitle",
        "LanguageCodesAllocated", "LooseSubtitlesRenamed", "BrokenReported"
    };

    private const string BaselineScope = "baseline";

    /// <summary>
    /// Bucht ein Delta. <paramref name="operationId"/> ist die Kennung des VORGANGs: meldet derselbe
    /// Vorgang dieselbe Spalte erneut, legt der Primaerschluessel keine zweite Zeile an.
    /// </summary>
    /// <param name="db">Der Store.</param>
    /// <param name="operationId">Kennung des Vorgangs.</param>
    /// <param name="column">Spalte der Statistik.</param>
    /// <param name="units">Delta.</param>
    /// <returns>True, wenn neu gebucht wurde.</returns>
    public static bool Record(ScribeDbContext db, string operationId, string column, long units)
    {
        if (db == null || string.IsNullOrWhiteSpace(operationId) || units == 0
            || Array.IndexOf(Columns, column) < 0)
        {
            return false;
        }

        return db.ExecuteSql(
            "INSERT OR IGNORE INTO count_event (Id, Kind, Units, CreatedAt) VALUES ({0}, {1}, {2}, {3});",
            operationId + "|" + column,
            column,
            units,
            DateTime.UtcNow) > 0;
    }

    /// <summary>
    /// Bucht ALLE Deltas eines Vorgangs in einer Transaktion. Ohne das konnte ein Absturz mitten im
    /// Vorgang die Haelfte buchen und die andere Haelfte verlieren (Einwand der Zweitmeinung zu F-M1006).
    /// </summary>
    /// <param name="db">Der Store.</param>
    /// <param name="operationId">Kennung des Vorgangs.</param>
    /// <param name="deltas">Spalte und Delta je Eintrag.</param>
    /// <returns>True, wenn mindestens ein Delta neu gebucht wurde.</returns>
    public static bool RecordAll(ScribeDbContext db, string operationId, IEnumerable<(string Spalte, long Wert)> deltas)
    {
        if (db == null || string.IsNullOrWhiteSpace(operationId))
        {
            return false;
        }

        var schritte = new List<(string Sql, object?[] Args)>();
        foreach (var (spalte, wert) in deltas)
        {
            if (wert != 0 && Array.IndexOf(Columns, spalte) >= 0)
            {
                schritte.Add((
                    "INSERT OR IGNORE INTO count_event (Id, Kind, Units, CreatedAt) VALUES ({0}, {1}, {2}, {3});",
                    new object?[] { operationId + "|" + spalte, spalte, wert, DateTime.UtcNow }));
            }
        }

        if (schritte.Count == 0)
        {
            return false;
        }

        var ergebnisse = db.ExecuteSqlAtomically(schritte.ToArray());
        var etwas = false;
        foreach (var betroffen in ergebnisse)
        {
            etwas |= betroffen > 0;
        }

        return etwas;
    }

    /// <summary>True, wenn das Journal ueberhaupt Ereignisse kennt.</summary>
    /// <param name="db">Der Store.</param>
    /// <returns>True bei mindestens einem gebuchten Ereignis.</returns>
    public static bool HatEreignisse(ScribeDbContext db)
        => db.ExecuteScalar("SELECT COUNT(*) AS Value FROM count_event;") > 0;

    /// <summary>Die Summe einer Spalte — Ereignisse plus einmalige Uebernahme des alten Stands.</summary>
    /// <param name="db">Der Store.</param>
    /// <param name="column">Spalte der Statistik.</param>
    /// <returns>Summe.</returns>
    public static long Sum(ScribeDbContext db, string column)
        => db.ExecuteScalar(
            "SELECT IFNULL(SUM(Units), 0) AS Value FROM count_event WHERE Kind = {0} OR Id = {1};",
            column,
            BaselineScope + "|" + column);

    /// <summary>
    /// Uebernimmt den Stand der alten Summenzeile EINMAL ins Journal. Ohne das waeren alle Zahlen, die
    /// vor dem Journal entstanden sind, beim Umstieg verschwunden. Laeuft nur, solange es keine
    /// Baseline gibt — ein zweiter Aufruf aendert nichts.
    /// </summary>
    /// <param name="db">Der Store.</param>
    /// <returns>True, wenn die Baseline in diesem Aufruf angelegt wurde.</returns>
    public static bool EnsureBaseline(ScribeDbContext db)
    {
        if (db == null)
        {
            return false;
        }

        // F-M1006: den alten Stand DIREKT aus der Datei lesen. Der Weg ueber den Zeilenspeicher hat im
        // Prueflauf nichts geliefert (ReadFresh sah die gerade geschriebene Zeile nicht), und eine
        // Uebernahme, die davon abhaengt, wuerde beim Umstieg die ganze Geschichte verlieren.
        bool etwas = false;
        foreach (var spalte in Columns)
        {
            long alt = db.ExecuteScalar(
                "SELECT IFNULL(" + spalte + ", 0) AS Value FROM status_stats WHERE Id = 'status';");
            if (alt == 0)
            {
                continue;
            }

            // Jede Spalte fuer sich idempotent: ein Abbruch mitten in der Uebernahme schliesst die
            // uebrigen Spalten nicht aus (Einwand der Zweitmeinung: „partial migration is sticky").
            etwas |= db.ExecuteSql(
                "INSERT OR IGNORE INTO count_event (Id, Kind, Units, CreatedAt) VALUES ({0}, 'baseline', {1}, {2});",
                BaselineScope + "|" + spalte,
                alt,
                DateTime.UtcNow) > 0;
        }

        return etwas;
    }

    /// <summary>Loescht das Journal (der Reset der Statistik).</summary>
    /// <param name="db">Der Store.</param>
    /// <returns>Zahl der geloeschten Zeilen.</returns>
    public static int Clear(ScribeDbContext db)
        => db.ExecuteSql("DELETE FROM count_event;");
}
