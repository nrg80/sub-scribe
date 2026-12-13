// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using Jellyfin.Plugin.SubScribe.Data;

namespace UploadMarkRun;

/// <summary>
/// F-M1007: die Upload-Marke am ECHTEN Store geprueft.
/// Der Fehler vom 13.12.2026 war keine Theorie: der Erfolgszweig der Einzelabgabe schrieb die Spur
/// als „uploaded" und die Marke gar nicht — WriteTrackMark laesst einen Aufruf ohne Zeitpunkt und
/// ohne Kennung ausdruecklich fallen. Der naechste Lauf bot dieselbe Spur deshalb wieder an
/// (gemessen: 209 Abgaben desselben Films, EN/ES/FR je 18-mal).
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
        var dir = Path.Combine(Path.GetTempPath(), "scribe-mark-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var db = new ScribeDbContext(dir, null);

            // Wie im echten Weg (F-M672): erst die Zeile, dann die Marke. Eine Marke ohne Spur, auf die
            // sie zeigt, hat kein Subjekt — SubjectsAt findet dann nichts.
            db.EnsureFile("hash1");
            db.EnsureFile("hash2");
            db.Tracks.Upsert(new TrackEntity { MediaHash = "hash1", SubPos = 3, Language = "ENG" });
            db.Tracks.Upsert(new TrackEntity { MediaHash = "hash2", SubPos = 3, Language = "ENG" });
            db.SaveNow();

            // 1. DER FEHLER: eine Marke ohne Zeitpunkt und ohne Kennung wird nicht geschrieben.
            SourceStore.WriteTrackMark(db, null, "hash1", SourceStore.Subdl, "ENG", false, 3, null, null, null);
            db.SaveNow();
            Check("F-M1007: ohne Zeitpunkt und Kennung entsteht KEINE Marke (das war der Fehler)",
                !SourceStore.TrackMarkAt(db, "hash1", SourceStore.Subdl, "ENG", false, 3).IsClosed, "");

            // 2. Der Erfolg schreibt Zeitpunkt und Kennung — die Marke steht.
            SourceStore.WriteTrackMark(db, null, "hash2", SourceStore.Subdl, "ENG", false, 3, DateTime.UtcNow, null, "abc123");
            db.SaveNow();
            Check("F-M1007: mit Zeitpunkt und Kennung ist das Paar geschlossen",
                SourceStore.TrackMarkAt(db, "hash2", SourceStore.Subdl, "ENG", false, 3).IsClosed, "");

            // 3. Die Kennung der Quelle landet in der Marke (sie ist der Beleg, nicht nur ein Haken).
            Check("F-M1007: die Marke traegt die Kennung der Quelle",
                SourceStore.TrackMarkAt(db, "hash2", SourceStore.Subdl, "ENG", false, 3).UploadId == "abc123",
                "gelesen: " + (SourceStore.TrackMarkAt(db, "hash2", SourceStore.Subdl, "ENG", false, 3).UploadId ?? "nichts"));

            // 4. Eine andere Quelle bleibt offen — die Marke gilt je Quelle, nicht global.
            Check("F-M1007: die Marke gilt nur fuer die Quelle, die angenommen hat",
                !SourceStore.TrackMarkAt(db, "hash2", SourceStore.TvSubtitles, "ENG", false, 3).IsClosed, "");

            // 5. Eine andere POSITION derselben Sprache bleibt offen (zwei Spuren sind zwei Marken).
            Check("F-M1007: eine andere Position derselben Sprache bleibt offen",
                !SourceStore.TrackMarkAt(db, "hash2", SourceStore.Subdl, "ENG", false, 4).IsClosed, "");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        Console.WriteLine(fehler == 0 ? ">>> UPLOAD-MARKE OK" : $">>> UPLOAD-MARKE: {fehler} Fehler");
        return fehler == 0 ? 0 : 1;
    }
}
