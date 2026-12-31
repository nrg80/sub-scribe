// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// CF-20: a track's text was sitting in memory unused on 13.12.2026. The key carried size and
// time of the file; a write to the container turned it into a miss, and the same
// season was unpacked a second time. The test checks the property that matters:
// the exact key MUST change when the file changes, the content key MUST NOT.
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

        File.WriteAllText(datei, "first-state");
        string? genauVorher = ExtractedTrackStore.KeyFor("abc123", datei, 3);
        string? inhaltVorher = ExtractedTrackStore.ContentKeyFor("abc123", 3, ExtractedTrackStore.SignatureOf("subrip", "", false, false));

        Check("the exact key is built", genauVorher != null, "KeyFor returned null");
        Check("the content key is built", inhaltVorher != null, "ContentKeyFor returned null");

        // Tag the file: content grows, time changes.
        File.WriteAllText(datei, "second-state-with-language-marker");
        File.SetLastWriteTimeUtc(datei, DateTime.UtcNow.AddMinutes(5));

        string? genauNachher = ExtractedTrackStore.KeyFor("abc123", datei, 3);
        string? inhaltNachher = ExtractedTrackStore.ContentKeyFor("abc123", 3, ExtractedTrackStore.SignatureOf("subrip", "", false, false));

        Check("the exact key changes with the file", genauVorher != genauNachher,
            $"{genauVorher} == {genauNachher}");
        Check("the content key stays the same", inhaltVorher == inhaltNachher,
            $"{inhaltVorher} != {inhaltNachher}");

        string? andereSpur = ExtractedTrackStore.ContentKeyFor("abc123", 3, ExtractedTrackStore.SignatureOf("hdmv_pgs_subtitle", "", false, false));
        Check("a different track signature gives a different key", andereSpur != inhaltNachher,
            $"{andereSpur} == {inhaltNachher}");

        string? anderePosition = ExtractedTrackStore.ContentKeyFor("abc123", 4, ExtractedTrackStore.SignatureOf("subrip", "", false, false));
        Check("a different position gives a different key", anderePosition != inhaltNachher,
            $"{anderePosition} == {inhaltNachher}");

        Check("without signature there is no content key", ExtractedTrackStore.ContentKeyFor("abc123", 3, null) == null, "");
        Check("signature without codec and title is no signature", ExtractedTrackStore.SignatureOf(null, null, false, false) == null, "");

        Directory.Delete(ordner, recursive: true);

        Console.WriteLine(fehler == 0
            ? ">>> TRACK KEY OK: 8 checks passed"
            : $">>> TRACK KEY ERROR: {fehler} of 8");
        return fehler == 0 ? 0 : 1;
    }
}
