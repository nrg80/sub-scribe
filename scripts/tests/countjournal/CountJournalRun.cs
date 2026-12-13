// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Pipeline;

namespace CountJournalRun;

/// <summary>
/// F-M1006: das Zaehler-Journal am ECHTEN Store geprueft, nicht am Quelltext.
/// Die Zweitmeinung hat genau diese Luecke benannt: Textpruefungen koennen nicht zeigen, dass ein
/// wiederholter Vorgang einmal zaehlt, dass die Uebernahme des alten Stands nicht doppelt und dass
/// ein Reset wirklich leert.
/// </summary>
public static class Program
{
    private static int fehler;

    private static void Check(string was, bool ok, string detail = "")
    {
        if (!ok)
        {
            fehler++;
            Console.WriteLine($"[FAIL] {was} — {detail}");
        }
        else
        {
            Console.WriteLine($"[PASS] {was}");
        }
    }

    public static int Main()
    {
        var dir = Path.Combine(Path.GetTempPath(), "scribe-count-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var db = new ScribeDbContext(dir, null);

            StatisticsLedger.RecordAll(db, "op1", new[] { ("Uploaded", 2L), ("UploadedSubs", 2L) });
            Check("F-M1006: ein Vorgang landet im Journal",
                StatisticsLedger.Sum(db, "Uploaded") == 2 && StatisticsLedger.Sum(db, "UploadedSubs") == 2,
                $"Uploaded {StatisticsLedger.Sum(db, "Uploaded")}, UploadedSubs {StatisticsLedger.Sum(db, "UploadedSubs")}");

            StatisticsLedger.RecordAll(db, "op1", new[] { ("Uploaded", 2L), ("UploadedSubs", 2L) });
            Check("F-M1006: ein wiederholter Vorgang zaehlt nicht doppelt",
                StatisticsLedger.Sum(db, "Uploaded") == 2,
                "Uploaded steht auf " + StatisticsLedger.Sum(db, "Uploaded"));

            StatisticsLedger.RecordAll(db, "op2", new[] { ("Uploaded", 1L) });
            Check("F-M1006: ein neuer Vorgang zaehlt dazu",
                StatisticsLedger.Sum(db, "Uploaded") == 3,
                "Uploaded steht auf " + StatisticsLedger.Sum(db, "Uploaded"));


        // Die Zeile vollstaendig anlegen: status_stats hat NOT NULL-Spalten ohne Vorgabewert, ein
        // Teil-INSERT wird von SQLite still verworfen (INSERT OR IGNORE) — genau das war im Prueflauf
        // zu sehen. Deshalb werden alle Spalten aus der Tabelle selbst genommen.
        var spalten = new System.Collections.Generic.List<string>();
        var werte = new System.Collections.Generic.List<string>();
        foreach (var name in db.ExecuteStringList("SELECT name AS Value FROM pragma_table_info('status_stats');"))
        {
            spalten.Add(name);
            werte.Add(name switch
            {
                "Id" => "'status'",
                // ExecuteSql formatiert die Anweisung — geschweifte Klammern muessen verdoppelt werden.
                "RejectedReasons" => "'{{}}'",
                _ => name is "SinceUtc" or "Updated" ? "'" + DateTime.UtcNow.ToString("O") + "'" : "0"
            });
        }

        db.ExecuteSql("INSERT INTO status_stats (" + string.Join(", ", spalten) + ") VALUES (" + string.Join(", ", werte) + ");");
        db.ExecuteSql("UPDATE status_stats SET Uploaded = 7, UploadedSubs = 5 WHERE Id = 'status';");
        StatisticsLedger.EnsureBaseline(db);
            StatisticsLedger.EnsureBaseline(db);
                Check("F-M1006: der alte Stand wird genau einmal uebernommen",
                StatisticsLedger.Sum(db, "Uploaded") == 3 + 7 && StatisticsLedger.Sum(db, "UploadedSubs") == 2 + 5,
                $"Uploaded {StatisticsLedger.Sum(db, "Uploaded")} (erwartet 10), UploadedSubs {StatisticsLedger.Sum(db, "UploadedSubs")} (erwartet 7)");

            // F-M1014 (Befund 13.12.2026, 18:34): zwei Laeufe im SELBEN Zyklus. Vorher trugen beide
            // dieselbe Kennung ("cycle-<start>"), der zweite Satz fiel stillschweigend weg.
            StatisticsLedger.Record(db, "cycle-2026-12-13T18:31:00Z|1", "Uploaded", 40);
            StatisticsLedger.Record(db, "cycle-2026-12-13T18:31:00Z|2", "Uploaded", 28);
            Check("F-M1014: zwei Laeufe desselben Zyklus zaehlen beide",
                StatisticsLedger.Sum(db, "Uploaded") == 3 + 7 + 40 + 28,
                "Summe " + StatisticsLedger.Sum(db, "Uploaded") + " (erwartet " + (3 + 7 + 40 + 28) + ")");

            StatisticsLedger.Record(db, "cycle-2026-12-13T18:31:00Z|2", "Uploaded", 28);
            Check("F-M1014: derselbe Lauf zweimal gemeldet zaehlt einmal",
                StatisticsLedger.Sum(db, "Uploaded") == 3 + 7 + 40 + 28,
                "Summe " + StatisticsLedger.Sum(db, "Uploaded") + " nach der Wiederholung");

            StatisticsLedger.Clear(db);
            Check("F-M1006: ein Reset leert das Journal",
                StatisticsLedger.Sum(db, "Uploaded") == 0 && StatisticsLedger.Sum(db, "UploadedSubs") == 0,
                "nach dem Reset steht Uploaded auf " + StatisticsLedger.Sum(db, "Uploaded"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        Console.WriteLine(fehler == 0 ? ">>> ZAEHLER-JOURNAL OK" : $">>> ZAEHLER-JOURNAL: {fehler} Fehler");
        return fehler == 0 ? 0 : 1;
    }
}
