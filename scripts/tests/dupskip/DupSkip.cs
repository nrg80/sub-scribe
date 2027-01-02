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
//
// T113 (ST-11): a duplicate-content skip must NOT overwrite an already existing uploaded mark.
//
// Reproduced is the prod case from 06.10.2026 (Lanterns S01E08 "Dirt and Stars"):
//   1. The upload runs and the language lands as "uploaded" in the registry.
//   2. A later seeder run writes language tags into the container; the file gets a
//      NEW media hash, and ReplaceMediaIdentity migrates the rows to the new identity.
//   3. The next upload run sees the same content, IsContentKnown() reports "known" (a
//      rejected row counts there just like an uploaded row) and the skip wrote "rejected"
//      over the carried uploaded mark. Result on prod: 39x rejected, 0x uploaded — the
//      file was considered unfinished and was newly extracted and newly rejected in every further run.
//
// The test drives the REAL decision (ContentHashRegistry.RecordSkippedContent), not a
// copy of it. Two cases:
//   A) Content is demonstrably up  -> the mark stays "uploaded", nothing is counted.
//   B) Content is NOT up (only a rejected row) -> the rejection is written as before.
//
// Case B is the safeguard: without it a fix that simply books every duplicate-content skip
// as uploaded would also report "OK" here — and lie.
using System;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Registry;

internal static class DupSkip
{
    private static int Main(string[] args)
    {
        string root = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "dupskip");
        if (File.Exists(Path.Combine(root, "build.yaml"))
            || Directory.Exists(Path.Combine(root, ".git"))
            || File.Exists(Path.Combine(root, ".gitignore")))
        {
            Console.WriteLine($">>> ERROR: '{root}' is a repository, not a working directory — this run deletes all FileList there.");
            return 3;
        }

        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);

        using var db = new ScribeDbContext(Path.Combine(root, "db"), null);
        var reg = new ContentHashRegistry(db, null, null);

        const string oldHash = "e621029b4734e366";
        const string newHash = "6c0dd8e8143a2e52";
        const string lang = "EN";
        string text = "\uFEFF1\r\n00:00:01,000 --> 00:00:03,000\r\nHello there.\r\n\r\n";
        string contentHash = ContentHashRegistry.ComputeHash(text);

        // ---- State before tag writing: the language is up and recorded as uploaded.
        reg.EnsureFile(oldHash, "tt1234567", "/media/films/Lanterns/S01/Lanterns.S01E08.mkv");
        reg.MarkEmbed(oldHash, 0, lang, false, SubtitleStatus.Uploaded, contentHash: contentHash);
        Console.WriteLine("Step 1  old=" + oldHash + " uploaded-rows=" + UploadedRows(db, contentHash));

        int moved = reg.ReplaceMediaIdentity(oldHash, newHash);
        Console.WriteLine("Step 2  identity moved, " + moved + " row(s) migrated -> " + newHash);
        Console.WriteLine("           uploaded-rows under new identity=" + UploadedRows(db, contentHash));

        // ---- Step 3a: the next run sees the same content and skips it.
        // IsContentKnown() is true here — a rejected row counted the same, so the skip fires
        // even when the content has long been up. Exactly that was the trap.
        Console.WriteLine();
        Console.WriteLine("Step 3  content known (IsContentKnown) = " + reg.IsContentKnown(contentHash));
        bool settled = reg.RecordSkippedContent(
            newHash, false, 0, lang, false, false, contentHash, RejectReason.DuplicateContent,
            new[] { SubtitleProvider.Subdl });

        string statusAfter = reg.GetEmbed(newHash, 0)?.Status ?? "<no row>";
        Console.WriteLine("           RecordSkippedContent -> settled=" + settled + ", status after=" + statusAfter);
        Console.WriteLine("           uploaded-rows=" + UploadedRows(db, contentHash));

        bool caseA = settled
            && statusAfter == SubtitleStatus.Uploaded
            && UploadedRows(db, contentHash) == 1;

        // ---- Case B: content is NOT up. Only a rejected row exists (foreign rejection,
        // e.g. duplicate-remote). Here the rejection must stay — otherwise the fix claims
        // an upload that never happened.
        string otherText = "1\n00:00:05,000 --> 00:00:07,000\nSome other line.\n\n";
        string otherHash = ContentHashRegistry.ComputeHash(otherText);
        reg.MarkEmbed(newHash, 3, "DE", false, SubtitleStatus.Rejected,
            contentHash: otherHash, reason: RejectReason.DuplicateRemote);

        bool otherSettled = reg.RecordSkippedContent(
            newHash, false, 4, "DE", false, false, otherHash, RejectReason.DuplicateContent,
            new[] { SubtitleProvider.Subdl });

        string otherStatus = reg.GetEmbed(newHash, 4)?.Status ?? "<no row>";
        string otherReason = reg.GetEmbed(newHash, 4)?.Reason ?? "<no reason>";
        Console.WriteLine();
        Console.WriteLine("Case B     content NOT up: settled=" + otherSettled + ", status=" + otherStatus + ", reason=" + otherReason);
        bool caseB = !otherSettled && otherStatus == SubtitleStatus.Rejected
            && otherReason == RejectReason.DuplicateContent;

        // ---- ST-40 / ST-40_T: the remembered NO of a source closes the TRACK of this source.
        // Measured on 24.11.2026 on "Resident.Evil.2026": mst refused with "film-source-id-not-usa",
        // the track stayed open, and the file was unpacked and read in an ffmpeg pass again at 06:30, 08:12, 09:04 and 09:52 —
        // 37 tracks, 112 DUE rows, 0 uploads.
        SourceRefusalStore.Attach(db.Context);
        const string refusedText = "1\r\n00:00:10,000 --> 00:00:12,000\r\nRefused line.\r\n\r\n";
        string refusedHash = ContentHashRegistry.ComputeHash(refusedText);
        // UP-42: the receipt applies per pair (medium, language, source) — a separate file for this
        // section, otherwise the EN mark from case A handles the track for SubDL and the test no longer
        // checks the source's no.
        const string refusedMedia = "af31c0d7e2b45819";
        reg.EnsureFile(refusedMedia, "tt1234567", "/media/films/Refused/Refused.mkv");
        reg.MarkEmbed(refusedMedia, 7, "EN", false, SubtitleStatus.Observed, contentHash: refusedHash);
        SourceRefusalStore.Put(refusedMedia, 7, "EN non-HI", SubtitleProvider.MovieSubtitles.ToString(),
            refusedHash, "film-source-id-not-usable");

        bool closedForMst = reg.IsEmbedTerminalFor(refusedMedia, 7, SubtitleProvider.MovieSubtitles);
        bool stillOpenForSubdl = !reg.IsEmbedTerminalFor(refusedMedia, 7, SubtitleProvider.Subdl);

        // UP-40: a remembered substantive refusal of this source on any track of this file closes
        // every position of this file for this source, no matter which subPos or content signature.
        // A new text on a different position is therefore terminal too, while the other source stays open.
        string changedText = "1\r\n00:00:10,000 --> 00:00:12,000\r\nCorrected line.\r\n\r\n";
        string changedHash = ContentHashRegistry.ComputeHash(changedText);
        reg.MarkEmbed(refusedMedia, 8, "EN", false, SubtitleStatus.Observed, contentHash: changedHash);
        bool newTextClosedByFileRefusal = reg.IsEmbedTerminalFor(refusedMedia, 8, SubtitleProvider.MovieSubtitles);

        // The sidecar (position -1) follows the same rule — otherwise a file stays open
        // because mst never gets it ("Sister.Act.2 ... still open: moviesubtitles").
        // Own text that is NOT known to the store — otherwise the "content known" rule
        // (TM-13) handles the sidecar for every source, and the test no longer checked the no.
        string looseText = "1\r\n00:00:20,000 --> 00:00:22,000\r\nSidecar line.\r\n\r\n";
        string looseRefusedHash = ContentHashRegistry.ComputeHash(looseText);
        string loosePath = Path.Combine(root, "Loose.en.srt");
        File.WriteAllText(loosePath, looseText);
        var loose = new System.Collections.Generic.List<(string Path, string langCode, bool HearingImpaired, bool Forced)>
        {
            (loosePath, "EN", false, false),
        };
        // Own medium: on `newHash` case A already carries the EN mark for SubDL, and the
        // pair question would handle the sidecar for SubDL — the test then no longer checks the no.
        const string looseMedia = "b41d0c7a55e21f83";
        reg.EnsureFile(looseMedia, "tt1234567", "/media/films/Loose/Loose.mkv");
        SourceRefusalStore.Put(looseMedia, -1, "EN non-HI", SubtitleProvider.MovieSubtitles.ToString(),
            looseRefusedHash, "film-source-title-closed");
        bool looseClosedForMst = !Jellyfin.Plugin.SubScribe.Pipeline.UploadPipeline.SidecarsNeedWorkFor(
            loose, looseMedia, SubtitleProvider.MovieSubtitles, reg);
        bool looseOpenForSubdl = Jellyfin.Plugin.SubScribe.Pipeline.UploadPipeline.SidecarsNeedWorkFor(
            loose, looseMedia, SubtitleProvider.Subdl, reg);

        // ---- UP-19 / ST-40_T: the re-up lock. A sidecar whose CONTENT this plugin fetched
        // must NOT be returned to any source. The kept original (slot 51–99) already drops out when
        // queued by name (DL-20); its corrected twin carries different bytes and therefore needs the
        // content question. What is checked is the content, not the source — a lock that only names
        // its own source lets cross-contamination through (TM-13).
        string dlText = "1\r\n00:00:30,000 --> 00:00:32,000\r\nDownloaded line.\r\n\r\n";
        string dlHash = ContentHashRegistry.ComputeHash(dlText);
        const string dlMedia = "c9f2a1b7d0e45836";
        reg.EnsureFile(dlMedia, "tt1234567", "/media/films/Downloaded/Downloaded.mkv");
        reg.MarkDownloaded(dlHash, dlMedia, "EN", fileName: "Downloaded.en.srt",
            path: "/media/films/Downloaded/Downloaded.en.srt",
            origin: "subdl", originId: "12345");
        bool dlLockedAnySource = reg.IsDownloadedFromAnySource(dlHash);

        // The corrected twin: own bytes, own row, also recorded as a find (TM-12).
        string corrText = "1\r\n00:00:30,500 --> 00:00:32,500\r\nDownloaded line.\r\n\r\n";
        string corrHash = ContentHashRegistry.ComputeHash(corrText);
        reg.MarkDownloaded(corrHash, dlMedia, "EN", fileName: "Downloaded.en.01.srt",
            path: "/media/films/Downloaded/Downloaded.en.01.srt",
            origin: "subdl", originId: "12345");
        bool correctedLockedToo = corrHash != dlHash && reg.IsDownloadedFromAnySource(corrHash);

        // The control: a content that WE uploaded must not be caught by the lock.
        bool uploadedNotLocked = !reg.IsDownloadedFromAnySource(contentHash);

        // And the 5x are excluded by their NAME, not by content.
        bool reservedByName = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsOriginalSlot(51)
            && Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsOriginalSlot(99)
            && !Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsOriginalSlot(1);

        // ---- SR-45_T / TM-12: Sidecar provenance follows the same relaxed/strict rule as embedded tracks.
        // A fitted sidecar (slot 01-49) from source A is open for source B when relaxed mode is on,
        // locked for source A (same-source reup), and locked for every source when relaxed mode is off.
        // Unknown provenance or a bare find trace without origin stays open everywhere.
        string fittedText = "1\r\n00:00:40,000 --> 00:00:42,000\r\nFitted sidecar line.\r\n\r\n";
        string fittedHash = ContentHashRegistry.ComputeHash(fittedText);
        string fittedPath = Path.Combine(root, "Fitted.en.srt");
        File.WriteAllText(fittedPath, fittedText);
        var fittedLoose = new System.Collections.Generic.List<(string Path, string langCode, bool HearingImpaired, bool Forced)>
        {
            (fittedPath, "EN", false, false),
        };
        const string fittedMedia = "d22e1f9c8b3a4d51";
        reg.EnsureFile(fittedMedia, "tt1234567", "/media/films/Fitted/Fitted.mkv");
        reg.MarkDownloaded(fittedHash, fittedMedia, "EN", fileName: "Fitted.en.srt",
            path: fittedPath, origin: "subdl", originId: "67890");

        bool fittedRelaxedOpenForTvst = Jellyfin.Plugin.SubScribe.Pipeline.UploadPipeline.SidecarsNeedWorkFor(
            fittedLoose, fittedMedia, SubtitleProvider.TvSubtitles, reg, relaxedReupProtection: true);
        bool fittedRelaxedClosedForSubdl = !Jellyfin.Plugin.SubScribe.Pipeline.UploadPipeline.SidecarsNeedWorkFor(
            fittedLoose, fittedMedia, SubtitleProvider.Subdl, reg, relaxedReupProtection: true);
        bool fittedStrictClosedForTvst = !Jellyfin.Plugin.SubScribe.Pipeline.UploadPipeline.SidecarsNeedWorkFor(
            fittedLoose, fittedMedia, SubtitleProvider.TvSubtitles, reg, relaxedReupProtection: false);
        bool fittedStrictClosedForSubdl = !Jellyfin.Plugin.SubScribe.Pipeline.UploadPipeline.SidecarsNeedWorkFor(
            fittedLoose, fittedMedia, SubtitleProvider.Subdl, reg, relaxedReupProtection: false);

        // Unknown provenance: open for both sources in both modes.
        string unknownText = "1\r\n00:00:50,000 --> 00:00:52,000\r\nUnknown provenance line.\r\n\r\n";
        string unknownPath = Path.Combine(root, "Unknown.en.srt");
        File.WriteAllText(unknownPath, unknownText);
        var unknownLoose = new System.Collections.Generic.List<(string Path, string langCode, bool HearingImpaired, bool Forced)>
        {
            (unknownPath, "EN", false, false),
        };
        const string unknownMedia = "e33f2a0d9c4b5e62";
        reg.EnsureFile(unknownMedia, "tt1234567", "/media/films/Unknown/Unknown.mkv");
        bool unknownOpenForSubdlRelaxed = Jellyfin.Plugin.SubScribe.Pipeline.UploadPipeline.SidecarsNeedWorkFor(
            unknownLoose, unknownMedia, SubtitleProvider.Subdl, reg, relaxedReupProtection: true);
        bool unknownOpenForSubdlStrict = Jellyfin.Plugin.SubScribe.Pipeline.UploadPipeline.SidecarsNeedWorkFor(
            unknownLoose, unknownMedia, SubtitleProvider.Subdl, reg, relaxedReupProtection: false);

        // Bare find trace without origin: open for the target (trace alone does not prove origin).
        string traceText = "1\r\n00:01:00,000 --> 00:01:02,000\r\nFind trace line.\r\n\r\n";
        string traceHash = ContentHashRegistry.ComputeHash(traceText);
        string tracePath = Path.Combine(root, "Trace.en.srt");
        File.WriteAllText(tracePath, traceText);
        var traceLoose = new System.Collections.Generic.List<(string Path, string langCode, bool HearingImpaired, bool Forced)>
        {
            (tracePath, "EN", false, false),
        };
        const string traceMedia = "f44b3c1e0d5a6f73";
        reg.EnsureFile(traceMedia, "tt1234567", "/media/films/Trace/Trace.mkv");
        reg.MarkDownloaded(traceHash, traceMedia, "EN", fileName: "Trace.en.srt",
            path: tracePath, origin: null, originId: null);
        bool traceOpenForTvst = Jellyfin.Plugin.SubScribe.Pipeline.UploadPipeline.SidecarsNeedWorkFor(
            traceLoose, traceMedia, SubtitleProvider.TvSubtitles, reg, relaxedReupProtection: false)
            && Jellyfin.Plugin.SubScribe.Pipeline.UploadPipeline.SidecarsNeedWorkFor(
                traceLoose, traceMedia, SubtitleProvider.TvSubtitles, reg, relaxedReupProtection: true);

        // Already uploaded to this source: locked for this source, still open for the other in relaxed mode.
        reg.MarkSidecar(fittedHash, fittedMedia, "EN", false, false, SubtitleStatus.Uploaded,
            subdlUploadId: "up-1", subdlUploadedAt: DateTime.UtcNow);
        bool fittedUploadedClosedForSubdl = !Jellyfin.Plugin.SubScribe.Pipeline.UploadPipeline.SidecarsNeedWorkFor(
            fittedLoose, fittedMedia, SubtitleProvider.Subdl, reg, relaxedReupProtection: true);
        bool fittedUploadedStillOpenForTvst = Jellyfin.Plugin.SubScribe.Pipeline.UploadPipeline.SidecarsNeedWorkFor(
            fittedLoose, fittedMedia, SubtitleProvider.TvSubtitles, reg, relaxedReupProtection: true);

        // Original slot 51-99 is never a candidate at all (FindLooseSrts filters it out).
        string originalName = Path.Combine(root, "Original.en.51.srt");
        File.WriteAllText(originalName, "1\r\n00:01:10,000 --> 00:01:12,000\r\nOriginal line.\r\n\r\n");
        var originalLoose = new System.Collections.Generic.List<(string Path, string langCode, bool HearingImpaired, bool Forced)>
        {
            (originalName, "EN", false, false),
        };
        bool originalNotCandidate = !Jellyfin.Plugin.SubScribe.Pipeline.UploadPipeline.FindLooseSrts(
            Path.Combine(root, "Original.mkv")).Any(x => x.Path == originalName);

        int checks = 0;
        void Case(bool ok, string what)
        {
            if (ok) checks++;
            Console.WriteLine(ok ? "  OK   " + what : "  FAIL " + what);
        }

        Console.WriteLine();
        Case(closedForMst, "ST-40_T: the mst-no closes the track for mst");
        Case(stillOpenForSubdl, "ST-40_T: the same track stays open for SubDL");
        Case(newTextClosedByFileRefusal, "UP-40: a remembered refusal also closes a new text on another track");
        Case(looseClosedForMst, "ST-40_T: sidecar (position -1) closes for mst");
        Case(looseOpenForSubdl, "ST-40_T: sidecar stays open for SubDL");
        Case(dlLockedAnySource, "UP-19: a find is locked to every source for packs and strict-mode singles");
        Case(correctedLockedToo, "UP-19: the corrected 0x from the 5x is locked for packs and strict-mode singles too");
        Case(uploadedNotLocked, "UP-19: control — self-uploaded remains free");
        Case(reservedByName, "UP-19: the 5x are excluded by name (51-99, not 1)");
        Case(fittedRelaxedOpenForTvst, "SR-45/TM-12: relaxed mode opens a fitted sidecar from subdl for tvst");
        Case(fittedRelaxedClosedForSubdl, "SR-45/TM-12: relaxed mode still blocks same-source sidecar reup to subdl");
        Case(fittedStrictClosedForTvst, "SR-45/TM-12: strict mode blocks a fitted sidecar from subdl for tvst");
        Case(fittedStrictClosedForSubdl, "SR-45/TM-12: strict mode blocks a fitted sidecar from subdl for subdl");
        Case(unknownOpenForSubdlRelaxed, "SR-45/TM-12: unknown provenance is open in relaxed mode");
        Case(unknownOpenForSubdlStrict, "SR-45/TM-12: unknown provenance is open in strict mode");
        Case(traceOpenForTvst, "SR-45/TM-12: a find trace without origin stays open for every source");
        Case(fittedUploadedClosedForSubdl, "SR-45/TM-12: sidecar already uploaded to subdl is closed for subdl");
        Case(fittedUploadedStillOpenForTvst, "SR-45/TM-12: sidecar uploaded to subdl stays open for tvst in relaxed mode");
        Case(originalNotCandidate, "SR-45/TM-12: original slot 51-99 is not an upload candidate");

        Console.WriteLine();
        Console.WriteLine("Case A (content up -> uploaded stays): " + (caseA ? "OK" : "ERROR"));
        Console.WriteLine("Case B (content not up -> rejected):  " + (caseB ? "OK" : "ERROR"));
        Console.WriteLine();
        bool all = caseA && caseB && checks == 19;
        Console.WriteLine(all
            ? ">>> OK: a duplicate-content skip does not delete any uploaded mark, but also does not invent one;"
              + " the no of a source closes the track of this source; no find goes back to a pack or to a strict-mode single (ST-11, ST-40, UP-19, TM-12)"
            : ">>> ERROR: ST-11/ST-40/UP-19/TM-12 not fulfilled");
        Console.WriteLine("dupskip: " + (checks + 2) + " checks");
        return all ? 0 : 1;
    }

    /// <summary>Counts the uploaded rows for this content in the whole inventory.</summary>
    private static int UploadedRows(ScribeDbContext db, string contentHash)
    {
        int n = db.Tracks.FindAll().Count(x => x.ContentHash == contentHash && x.Status == SubtitleStatus.Uploaded);
        return n + db.Sidecars.FindAll().Count(x => x.ContentHash == contentHash && x.Status == SubtitleStatus.Uploaded);
    }
}
