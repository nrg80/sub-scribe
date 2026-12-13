// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// F-M1021: der Text einer Spur lag am 13.12.2026 umsonst im Speicher. Der Schluessel trug Groesse und
// Zeit der Datei; ein Schreibvorgang in den Container machte daraus einen Fehltreffer, und dieselbe
// Staffel wurde ein zweites Mal entpackt. Der Test prueft die Eigenschaft, auf die es ankommt:
// der genaue Schluessel MUSS sich bei einer Aenderung der Datei aendern, der inhaltliche DARF es nicht.
using System;
using System.IO;
using Jellyfin.Plugin.SubScribe.Api;

namespace TrackKeyRun;

public static class Program
{
    private static int fehler;

    private static void Check(string was, bool ok, string detail = "")
    {
        if (ok)
        {
            Console.WriteLine("[PASS] " + was);
        }
        else
        {
            fehler++;
            Console.WriteLine($"[FAIL] {was} — {detail}");
        }
    }

    public static int Main()
    {
        string ordner = Path.Combine(Path.GetTempPath(), "trackkey-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(ordner);
        string datei = Path.Combine(ordner, "Folge.S01E01.mkv");

        File.WriteAllText(datei, "erster-stand");
        string? genauVorher = ExtractedTrackStore.KeyFor("abc123", datei, 3);
        string? inhaltVorher = ExtractedTrackStore.ContentKeyFor("abc123", 3, ExtractedTrackStore.SignatureOf("subrip", "", false, false));

        Check("der genaue Schluessel wird gebaut", genauVorher != null, "KeyFor lieferte null");
        Check("der inhaltliche Schluessel wird gebaut", inhaltVorher != null, "ContentKeyFor lieferte null");

        // Die Datei "umtaggen": Inhalt waechst, Zeit aendert sich.
        File.WriteAllText(datei, "zweiter-stand-mit-sprachkennzeichen");
        File.SetLastWriteTimeUtc(datei, DateTime.UtcNow.AddMinutes(5));

        string? genauNachher = ExtractedTrackStore.KeyFor("abc123", datei, 3);
        string? inhaltNachher = ExtractedTrackStore.ContentKeyFor("abc123", 3, ExtractedTrackStore.SignatureOf("subrip", "", false, false));

        Check("der genaue Schluessel aendert sich mit der Datei", genauVorher != genauNachher,
            $"{genauVorher} == {genauNachher}");
        Check("der inhaltliche Schluessel bleibt gleich", inhaltVorher == inhaltNachher,
            $"{inhaltVorher} != {inhaltNachher}");

        string? andereSpur = ExtractedTrackStore.ContentKeyFor("abc123", 3, ExtractedTrackStore.SignatureOf("hdmv_pgs_subtitle", "", false, false));
        Check("eine andere Spur Signatur ergibt einen anderen Schluessel", andereSpur != inhaltNachher,
            $"{andereSpur} == {inhaltNachher}");

        string? anderePosition = ExtractedTrackStore.ContentKeyFor("abc123", 4, ExtractedTrackStore.SignatureOf("subrip", "", false, false));
        Check("eine andere Position ergibt einen anderen Schluessel", anderePosition != inhaltNachher,
            $"{anderePosition} == {inhaltNachher}");

        Check("ohne Signatur gibt es keinen inhaltlichen Schluessel", ExtractedTrackStore.ContentKeyFor("abc123", 3, null) == null, "");
        Check("Sigantur ohne Codec und Titel ist keine Signatur", ExtractedTrackStore.SignatureOf(null, null, false, false) == null, "");

        Directory.Delete(ordner, recursive: true);

        Console.WriteLine(fehler == 0
            ? ">>> TRACK-SCHLUESSEL OK: 8 Pruefungen bestanden"
            : $">>> TRACK-SCHLUESSEL FEHLER: {fehler} von 8");
        return fehler == 0 ? 0 : 1;
    }
}
