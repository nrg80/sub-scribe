// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it under
// the terms of the GNU General Public License as published by the Free Software
// Foundation, either version 3 of the License, or (at your option) any later
// version. Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the
// implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.
//
// DL-21
//
// The checks drive the REAL coverage reader against real files in a temp directory. A rule about
// what a file on disk means cannot be verified by reading source text: the reader has to be asked.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Registry;

namespace CoverageRun;

internal static class Program
{
    private static int _checks;
    private static int _failed;

    private static void Check(bool ok, string text)
    {
        _checks++;
        if (!ok)
        {
            _failed++;
            Console.WriteLine("  [FAIL] " + text);
        }
        else
        {
            Console.WriteLine("  OK   " + text);
        }
    }

    private static int Main(string[] args)
    {
        string dir = Path.Combine(Path.GetTempPath(), "subdl-coverage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string media = Path.Combine(dir, "The_Rainmaker_S02E03-HDTV-X264-NGP.mp4");
            File.WriteAllBytes(media, Array.Empty<byte>());

            var en = new SubtitleRef("EN", hearingImpaired: false);
            var enHi = new SubtitleRef("EN", hearingImpaired: true);
            var de = new SubtitleRef("DE", hearingImpaired: false);

            List<SubtitleRef> Open(params SubtitleRef[] required)
                => SubtitleCoverage.Read(registry: null, media).Open(required);

            // The fit OFF: nothing is ever aligned, so every file lands in the reserved block and
            // the first download has to close the pair — otherwise no pair would ever close.
            List<SubtitleRef> OpenWithoutFit(params SubtitleRef[] required)
                => SubtitleCoverage.Read(registry: null, media, countOriginals: true).Open(required);

            // 1. Nothing on disk: everything is open.
            Check(Open(en, de).Count == 2, "an empty directory proves nothing — both pairs are open");

            // 2. The reserved original alone does NOT close the pair.
            File.WriteAllText(SidecarNaming.Build(media, "EN", hearingImpaired: false, slot: 51), "1\n00:00:01,000 --> 00:00:02,000\nx\n");
            Check(Open(en).Count == 1, "only .en.51.srt exists → EN stays open (an original is no proof)");

            // 3. The hearing-impaired original alone closes neither EN nor EN (HI).
            File.WriteAllText(SidecarNaming.Build(media, "EN", hearingImpaired: true, slot: 51), "1\n00:00:01,000 --> 00:00:02,000\nx\n");
            Check(Open(en, enHi).Count == 2, "only the two 51 originals exist → EN and EN (HI) stay open");

            // 4. A corrected slot closes the pair — that is the version the alignment proved.
            string corrected = SidecarNaming.Build(media, "EN", hearingImpaired: false, slot: 1);
            File.WriteAllText(corrected, "1\n00:00:01,000 --> 00:00:02,000\nx\n");
            Check(Open(en).Count == 0, "with .en.01.srt beside it the pair is closed — a proven version counts");
            Check(Open(enHi).Count == 1,
                "the variant stays open: .en.01 is plain text, and the only HI file is a 51 original");

            // 5. Deleting the corrected file re-opens the pair although the original is still there.
            File.Delete(corrected);
            Check(Open(en).Count == 1, "deleting the 01 re-opens the pair even though the 51 is still on disk");

            // 6. A name without a slot (written before DL-20) is in neither block and still counts.
            File.WriteAllText(Path.Combine(dir, "The_Rainmaker_S02E03-HDTV-X264-NGP.de.srt"), "1\n00:00:01,000 --> 00:00:02,000\nx\n");
            Check(Open(de).Count == 0, "an unnumbered .de.srt still proves DE — the rule only touches the reserved block");

            File.WriteAllText(Path.Combine(dir, "The_Rainmaker_S02E03-HDTV-X264-NGP.it.ass"),
                "[Script Info]\nScriptType: v4.00+\n");
            Check(Open(new SubtitleRef("IT", hearingImpaired: false)).Count == 0,
                "an .ass sidecar proves IT — every sidecar container counts, not only .srt");
            Check(SidecarNaming.List(media).Any(
                      x => x.Path.EndsWith(".ass", StringComparison.OrdinalIgnoreCase)),
                "SidecarNaming.List returns the .ass sidecar (it used to enumerate *.srt only)");

            string undName = Path.Combine(dir, "The_Rainmaker_S02E03-HDTV-X264-NGP.und.01.srt");
            File.WriteAllText(undName, "1\n00:00:01,000 --> 00:00:02,000\nx\n");
            Check(SidecarNaming.Parse("The_Rainmaker_S02E03-HDTV-X264-NGP.und.01",
                                      "The_Rainmaker_S02E03-HDTV-X264-NGP") is { } undParsed
                  && undParsed.langCode == null,
                "an .und.01 sidecar parses as a sidecar with NO language (not 'UN', not invisible)");
            Check(SidecarNaming.List(media).Any(
                      x => x.Path.EndsWith(".und.01.srt", StringComparison.OrdinalIgnoreCase)),
                "the .und.01 sidecar is listed — the detection path can see the file");
            // NL has no file of its own in this directory; IT is already closed by the .ass above.
            Check(Open(new SubtitleRef("NL", hearingImpaired: false)).Count == 1,
                "an .und sidecar proves NO language — it cannot close a pair by name alone");

            // 6b. With the audio fit off, the reserved block DOES close the pair.
            Check(OpenWithoutFit(en).Count == 0,
                "fit off: the 51 download closes EN — there is no alignment that could prove anything");
            Check(OpenWithoutFit(enHi).Count == 0,
                "fit off: the .sdh.51 closes the variant as well");

            // 7. The reader's slot parser is the one the writer writes.
            Check(SidecarNaming.SlotOf("Film.de.51", "Film") == 51
                  && SidecarNaming.SlotOf("Film.de.sdh.99", "Film") == 99
                  && SidecarNaming.SlotOf("Film.de.01", "Film") == 1,
                "SlotOf reads the slot the builder writes, marker or not");
            Check(SidecarNaming.SlotOf("Film.de", "Film") == 0
                  && SidecarNaming.SlotOf("Film", "Film") == 0,
                "a name without a slot reads as 0 — it belongs to neither block");
            Check(SidecarNaming.IsOriginalSlot(51) && SidecarNaming.IsOriginalSlot(99)
                  && !SidecarNaming.IsOriginalSlot(50) && !SidecarNaming.IsOriginalSlot(1),
                "the reserved block is 51–99, exactly as documented");

            // 8. One-copy-per-pair: a REJECTED sidecar in slot 01 still closes the pair, because the
            //    fitted slot itself is the evidence. This uses the registry-only path (no directory read).
            string regDir = Path.Combine(dir, "registry");
            Directory.CreateDirectory(regDir);
            string regMedia = Path.Combine(regDir, "RegistryTest.mkv");
            File.WriteAllBytes(regMedia, new byte[] { 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07 });
            using (var db = new ScribeDbContext(Path.Combine(regDir, "db"), null))
            {
                var reg = new ContentHashRegistry(db, null, null);
                string? mediaHash = reg.GetMediaHash(regMedia);
                if (string.IsNullOrEmpty(mediaHash))
                {
                    _failed++;
                    Console.WriteLine("  [FAIL] could not compute media hash for registry test");
                }
                else
                {
                    reg.EnsureFile(mediaHash, "tt1234567", regMedia);
                    string fittedPath = SidecarNaming.Build(regMedia, "EN", false, 1);
                    reg.MarkSidecar("content-en-01", mediaHash, "EN", false, false, SubtitleStatus.Rejected,
                        fileName: Path.GetFileName(fittedPath), path: fittedPath);

                    var openRejectedFitted = SubtitleCoverage
                        .Read(reg, regMedia, onlyOwnDownloads: false, listDirectory: false)
                        .Open(new[] { en });
                    Check(openRejectedFitted.Count == 0,
                        "a rejected .en.01 sidecar closes the pair — the fitted slot is evidence regardless of status");

                    // 10. The one-copy-per-pair rule applies even in onlyOwnDownloads mode.
                    var openOwnDownloads = SubtitleCoverage
                        .Read(reg, regMedia, onlyOwnDownloads: true, listDirectory: false)
                        .Open(new[] { en });
                    Check(openOwnDownloads.Count == 0,
                        "a fitted .en.01 sidecar closes the pair even in onlyOwnDownloads mode");
                }
            }

            // 11. A rejected sidecar in the reserved block still does NOT close the pair.
            //    This needs a fresh registry because the test above already has an .en.01 on the same file.
            string regDirOriginal = Path.Combine(dir, "registry-original");
            Directory.CreateDirectory(regDirOriginal);
            string regMediaOriginal = Path.Combine(regDirOriginal, "RegistryTestOriginal.mkv");
            File.WriteAllBytes(regMediaOriginal, new byte[] { 0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17 });
            using (var db = new ScribeDbContext(Path.Combine(regDirOriginal, "db"), null))
            {
                var reg = new ContentHashRegistry(db, null, null);
                string? mediaHashOriginal = reg.GetMediaHash(regMediaOriginal);
                if (string.IsNullOrEmpty(mediaHashOriginal))
                {
                    _failed++;
                    Console.WriteLine("  [FAIL] could not compute media hash for original-block test");
                }
                else
                {
                    reg.EnsureFile(mediaHashOriginal, "tt1234567", regMediaOriginal);
                    string originalPath = SidecarNaming.Build(regMediaOriginal, "EN", false, 51);
                    reg.MarkSidecar("content-en-51", mediaHashOriginal, "EN", false, false, SubtitleStatus.Rejected,
                        fileName: Path.GetFileName(originalPath), path: originalPath);

                    var openRejectedOriginal = SubtitleCoverage
                        .Read(reg, regMediaOriginal, onlyOwnDownloads: false, listDirectory: false)
                        .Open(new[] { en });
                    Check(openRejectedOriginal.Count == 1,
                        "a rejected .en.51 sidecar does NOT close the pair — originals still do not count");
                }
            }

            Console.WriteLine($"coverage: {_checks} checks, {(_failed == 0 ? "all green" : _failed + " failed")}.");
            return _failed == 0 ? 0 : 1;
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
