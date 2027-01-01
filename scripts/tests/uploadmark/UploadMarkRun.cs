// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using Jellyfin.Plugin.SubScribe.Data;

namespace UploadMarkRun;

/// <summary>
/// CF-16: the upload mark checked on the REAL store.
/// The error from 13.12.2026 was no theory: the success branch of the single submission wrote the track
/// as "uploaded" and the mark not at all — WriteTrackMark explicitly drops a call without timestamp and
/// without identifier. The next run therefore offered the same track again
/// (measured: 209 submissions of the same film, EN/ES/FR 18 times each).
/// </summary>
public static class Program
{
    private static int errorText;

    private static void Check(string was, bool ok, string detail = "")
    {
        if (!ok)
        {
            errorText++;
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

            // As in the real path (ST-19): first the row, then the mark. A mark without a track to point to,
            // it points to has no subject — SubjectsAt then finds nothing.
            db.EnsureFile("hash1");
            db.EnsureFile("hash2");
            db.Tracks.Upsert(new TrackEntity { MediaHash = "hash1", SubPos = 3, Language = "ENG" });
            db.Tracks.Upsert(new TrackEntity { MediaHash = "hash2", SubPos = 3, Language = "ENG" });
            db.SaveNow();

            // 1. THE ERROR: a mark without timestamp and without identifier is not written.
            SourceStore.WriteTrackMark(db, null, "hash1", SourceStore.Subdl, "ENG", false, 3, null, null, null);
            db.SaveNow();
            Check("CF-16: without timestamp and identifier NO mark is created (that whatText the error)",
                !SourceStore.TrackMarkAt(db, "hash1", SourceStore.Subdl, "ENG", false, 3).IsClosed, "");

            // 2. Success writes timestamp and identifier — the mark stands.
            SourceStore.WriteTrackMark(db, null, "hash2", SourceStore.Subdl, "ENG", false, 3, DateTime.UtcNow, null, "abc123");
            db.SaveNow();
            Check("CF-16: with timestamp and identifier the pair is closed",
                SourceStore.TrackMarkAt(db, "hash2", SourceStore.Subdl, "ENG", false, 3).IsClosed, "");

            // 3. The source identifier lands in the mark (it is the evidence, not just a checkmark).
            Check("CF-16: the mark carries the source identifier",
                SourceStore.TrackMarkAt(db, "hash2", SourceStore.Subdl, "ENG", false, 3).UploadId == "abc123",
                "read: " + (SourceStore.TrackMarkAt(db, "hash2", SourceStore.Subdl, "ENG", false, 3).UploadId ?? "nothing"));

            // 4. Another source stays open — the mark applies per source, not globally.
            Check("CF-16: the mark applies only to the source that accepted",
                !SourceStore.TrackMarkAt(db, "hash2", SourceStore.TvSubtitles, "ENG", false, 3).IsClosed, "");

            // 5. Another POSITION of the same language stays open (two tracks are two marks).
            Check("CF-16: a different position of the same language stays open",
                !SourceStore.TrackMarkAt(db, "hash2", SourceStore.Subdl, "ENG", false, 4).IsClosed, "");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        Console.WriteLine(errorText == 0 ? ">>> UPLOAD MARK OK" : $">>> UPLOAD MARK: {errorText} errors");
        return errorText == 0 ? 0 : 1;
    }
}
