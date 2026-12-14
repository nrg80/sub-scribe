// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Registry;

namespace WorkerRunsRun;

/// <summary>
/// F-M1008: die Worker-Zeile muss in der DATEI landen, nicht nur im Kontext.
/// Befund 13.12.2026: der Upload-Lauf war um 15:02 fertig, die Zeile stand aber weiter auf „run",
/// und der naechste Start schrieb „failed — process ended mid-run" darueber. Ursache: Start und
/// Finish riefen nur Upsert, ohne zu schreiben — dieselbe Fehlerklasse wie bei der Statistik.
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
        var dir = Path.Combine(Path.GetTempPath(), "scribe-worker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // WICHTIG: die Sitzung bleibt OFFEN. Im Betrieb ist der Kontext langlebig — wer erst beim
            // Dispose speichert, hat den Fehler nur im Test nicht. Genau so blieb die Zeile auf prod
            // von 15:02 bis 15:36 auf „run" stehen.
            using (var db = new ScribeDbContext(dir, null))
            {
                var registry = new WorkerRunRegistry(db, null);
                registry.Start("SubdlSyncUploadTask", "Upload", "running");
                var startVorher = db.WorkerRuns.FindById("SubdlSyncUploadTask")?.Started;

                // F-M1013: der Fortschritt schreibt IN die laufende Zeile und laesst Start/Ende in Ruhe.
                registry.NoteProgress("SubdlSyncUploadTask", "scanning 750 of 2649");
                using (var zwischen = new ScribeDbContext(dir, null))
                {
                    var laufend = zwischen.WorkerRuns.FindById("SubdlSyncUploadTask");
                    Check("F-M1013: der Fortschritt steht in der laufenden Zeile",
                        laufend != null && string.Equals(laufend.Detail, "scanning 750 of 2649", StringComparison.Ordinal),
                        "Detail: " + (laufend?.Detail ?? "keine Zeile"));
                    Check("F-M1013: der Fortschritt laesst den Startzeitpunkt unberuehrt",
                        laufend?.Started == startVorher,
                        "vorher " + startVorher?.ToString("O") + ", nachher " + laufend?.Started?.ToString("O"));
                }

                registry.Finish("SubdlSyncUploadTask", "Upload", WorkerRunRegistry.Outcome.Ok, "2 upload queued");

                // ZWEITE Sitzung auf derselben Datei, waehrend die erste noch offen ist.
                using var db2 = new ScribeDbContext(dir, null);
                var zeile = db2.WorkerRuns.FindById("SubdlSyncUploadTask");
                Check("F-M1008: das Laufende steht in der Datei",
                    zeile != null && string.Equals(zeile.Outcome, WorkerRunRegistry.Outcome.Ok, StringComparison.Ordinal),
                    "gelesen: " + (zeile?.Outcome ?? "keine Zeile"));
                // Eine abgeschlossene Zeile darf der Fortschritt NICHT wiederbeleben.
                registry.NoteProgress("SubdlSyncUploadTask", "scanning 1000 of 2649");
                var nachher = db2.WorkerRuns.FindById("SubdlSyncUploadTask");
                Check("F-M1013: ein Fortschritt weckt keine abgeschlossene Zeile",
                    nachher != null
                    && string.Equals(nachher.Outcome, WorkerRunRegistry.Outcome.Ok, StringComparison.Ordinal)
                    && string.Equals(nachher.Detail, "2 upload queued", StringComparison.Ordinal),
                    "Outcome " + (nachher?.Outcome ?? "-") + ", Detail " + (nachher?.Detail ?? "-"));

                Check("F-M1008: der Endzeitpunkt steht in der Datei",
                    zeile?.Ended != null, "Ended: " + (zeile?.Ended?.ToString("O") ?? "leer"));
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        Console.WriteLine(fehler == 0 ? ">>> WORKER-ZEILEN OK" : $">>> WORKER-ZEILEN: {fehler} Fehler");
        return fehler == 0 ? 0 : 1;
    }
}
