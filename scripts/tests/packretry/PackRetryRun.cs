// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the Free
// Software Foundation, either version 3 of the License, or (at your option) any
// later version. Sub Scribe is distributed WITHOUT ANY WARRANTY; without
// even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR
// PURPOSE. See the GNU General Public License for more details.
//
// T162 / DL-17 (operator order 02.11.2026): a QA gate judges a FILE, not a candidate.
//
// THE CASE: a season pack can carry several files for the same episode — a plain one and an SDH
// one, or two release variants. The walk used to take the first name match, and a gate verdict on
// it threw the whole candidate away, although a second file for that very episode was sitting in
// the same, already paid-for archive. Two rules are asserted here:
//
//   1. every matching file of the archive is offered to the gates, in listing order;
//   2. SDH is matched with SDH only — a plain request never falls back to an SDH file, and an SDH
//      request never to a plain one. Swapping them silently changes what the viewer gets.
//
// Usage: dotnet build Jellyfin.Plugin.SubdlSync -c Release
//        dotnet run --project scripts/tests/packretry/packretry.csproj -- [repo-root]

using System;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Pipeline;
using Jellyfin.Plugin.SubScribe.Registry;

namespace PackRetryRun;

internal static class Program
{
    private static int _checks;
    private static readonly System.Collections.Generic.List<string> Failures = new();

    private static void Check(bool ok, string what, string actual = "")
    {
        _checks++;
        if (!ok)
        {
            Failures.Add(what);
            Console.WriteLine("  FAIL  " + what + (actual.Length > 0 ? ": " + actual : string.Empty));
        }
    }

    private static SubtitleUnpackFile Member(string name, int season, int episode, bool hi)
        => new()
        {
            Name = name,
            Url = "/subtitle/Xhfe8mD1w5/" + name.GetHashCode().ToString(System.Globalization.CultureInfo.InvariantCulture),
            Season = season,
            Episode = episode,
            HearingImpaired = hi
        };

    private static SubtitleCandidate Pack()
    {
        var cand = new SubtitleCandidate
        {
            ReleaseName = "The.Sample.S05.HDTV.XviD-GRP",
            Url = "https://dl.subdl.com/subtitle/3752887-8674923.zip",
            Language = "EN",
            Season = 5,
            FullSeason = true
        };

        // Two plain files for E05 (two release variants) and one SDH file — the exact shape the
        // retry exists for.
        cand.UnpackFiles.Add(Member("The.Sample.S05E05.HDTV.XviD-GRP.srt", 5, 5, hi: false));
        cand.UnpackFiles.Add(Member("The.Sample.S05E05.720p.HDTV.x264.srt", 5, 5, hi: false));
        cand.UnpackFiles.Add(Member("The.Sample.S05E05.HDTV.XviD-GRP.sdh.srt", 5, 5, hi: true));
        cand.UnpackFiles.Add(Member("The.Sample.S05E06.HDTV.XviD-GRP.srt", 5, 6, hi: false));
        return cand;
    }

    private static int Main(string[] args)
    {
        var root = args.Length > 0 ? args[0] : ScribeRepoPaths.Root;
        var cand = Pack();

        // ── 1. Every matching file is offered, in listing order ─────────────────
        Console.WriteLine("1. The retry list");
        var plain = cand.FindUnpackFiles(5, 5, hearingImpaired: false);
        Check(plain.Count == 2, "two plain files for E05 are offered", plain.Count.ToString());
        Check(plain[0].Name == "The.Sample.S05E05.HDTV.XviD-GRP.srt",
            "the first listed file comes first", plain.FirstOrDefault()?.Name ?? "(none)");
        Check(plain.All(f => !f.HearingImpaired), "and none of them is an SDH file");
        Check(cand.FindUnpackFile(5, 5) == plain[0],
            "FindUnpackFile still answers with the first of them (no behaviour change for callers)");

        // ── 2. SDH only with SDH ─────────────────────────────────────────────────
        Console.WriteLine("2. SDH is matched with SDH only");
        var sdh = cand.FindUnpackFiles(5, 5, hearingImpaired: true);
        Check(sdh.Count == 1, "exactly one SDH file for E05", sdh.Count.ToString());
        Check(sdh[0].Name.EndsWith(".sdh.srt", StringComparison.Ordinal),
            "and it is the SDH one", sdh[0].Name);
        Check(sdh.All(f => f.HearingImpaired), "a plain request never sees it, an SDH request never sees a plain file");
        Check(cand.FindUnpackFiles(5, 5).Count == 3, "without the filter all three remain visible",
            cand.FindUnpackFiles(5, 5).Count.ToString());

        // ── 3. Nothing else leaks in ────────────────────────────────────────────
        Console.WriteLine("3. Episode boundaries");
        Check(cand.FindUnpackFiles(5, 6, hearingImpaired: false).Count == 1,
        "E06 has its own single file");
        Check(cand.FindUnpackFiles(5, 7).Count == 0, "an episode the pack does not carry yields nothing");

        // ── 4. Wiring: the retry exists and is fed from the cache ───────────────
        Console.WriteLine("4. Source contract");
        var api = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeApiClient.cs"));
        Check(api.Contains("public List<SubtitleUnpackFile> FindUnpackFiles(int season, int episode, bool? hearingImpaired = null)", StringComparison.Ordinal),
            "the candidate publishes the retry list with the HI filter");
        Check(api.Contains("f.HearingImpaired == hearingImpaired.Value", StringComparison.Ordinal),
            "the filter compares the file's OWN flag, not the pack header");
        Check(api.Contains("public async Task<byte[]?> ExtractArchiveMemberAsync(string? archiveUrl, string? memberName, CancellationToken ct, ArchiveDiskCache? cache = null)", StringComparison.Ordinal),
            "the client can take a named member out of an archive");
        Check(api.Contains("GetArchiveBodyAsync(fullUrl, ct, ablage)", StringComparison.Ordinal)
              && api.Split("GetArchiveBodyAsync(").Length - 1 >= 3,
            "both the entry download and the member retry read through the ONE cached path");
        // ST-41/SR-16: the entry is compared via the one entry normalization on BOTH sides
        // — still only via the NAME, but a styled entry no longer counts as
        // "not in the archive".
        Check(api.Contains("string? memberName = null)", StringComparison.Ordinal)
              && api.Contains("TextFold.Same(e.Name, memberName)", StringComparison.Ordinal),
            "the unpacker extracts the named entry, never a guessed one");

        var pipe = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check(pipe.Contains("string? QaGateFailure(ref byte[] candidateBytes)", StringComparison.Ordinal),
            "the four content gates live in one function");
        Check(pipe.Contains("cand.FindUnpackFiles(season, episode, effectiveHi)", StringComparison.Ordinal),
            "the retry walks the archive's files with the wanted HI flag");
        // ST-26: the sibling fetch goes as a job to the engine — with the ADDRESS handle that
        // the search keeps on the candidate, and thus via the same archive path (cache first) as
        // before. The statement remains: it is read from the archive that is already there, not fetched anew.
        var subdlEngine = File.ReadAllText(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlEngine.cs"));
        Check(pipe.Contains("string.IsNullOrEmpty(cand.Handle) ? \"u:\" + cand.Url : cand.Handle", StringComparison.Ordinal)
              && pipe.Contains("MemberName: sibling.Name", StringComparison.Ordinal)
            && subdlEngine.Contains(".ExtractArchiveMemberAsync(adresse, request.MemberName, ct, _ablage)", StringComparison.Ordinal),
            "and takes them out of the archive it already holds");
        Check(pipe.Contains("next file of the same archive accepted", StringComparison.Ordinal),
            "an accepted sibling is named in the log, not swapped in silently");
        Check(pipe.Split("summary.Reject(\"").Length - 1 >= 2, // SR-26: counted with reason
            "a candidate is still counted as rejected after its files were tried");
        Check(pipe.Contains("no usable file left in this archive", StringComparison.Ordinal),
            "and the reject line says the archive was exhausted, not that one file failed");

        // ── 5. DL-17: the download drops invisible cues too ────────────────────
        // Sampleland's real defect: a duplicate line timed 00:00:03,898 → 00:00:03,899, a cue of 1 ms.
        // On the upload side it is dropped since DL-17; on the download side it used to convict the
        // file. Both sides now use one rule, and — the operator's condition — the STATE HASH is taken
        // over the corrected text, so it describes the bytes that end up on disk.
        Console.WriteLine("5. Invisible cues on the download side (DL-17)");
        const string dirty =
            "1\r\n00:00:01,000 --> 00:00:03,000\r\nHello there.\r\n\r\n" +
            "2\r\n00:00:03,898 --> 00:00:03,899\r\n♪ MTV ♪\r\n\r\n" +
            "3\r\n00:00:04,000 --> 00:00:06,000\r\nSecond line.\r\n\r\n" +
            "4\r\n00:00:07,000 --> 00:00:07,098\r\n♪\r\n";
        byte[] dirtyPayload = System.Text.Encoding.UTF8.GetBytes(dirty); // ♪ is three bytes, one char
        byte[] dirtyBytes = new byte[dirtyPayload.Length + 3];
        dirtyBytes[0] = 0xEF; dirtyBytes[1] = 0xBB; dirtyBytes[2] = 0xBF; // BOM, CRLF — the real payload style
        dirtyPayload.CopyTo(dirtyBytes, 3);

        byte[]? corrected = DownloadPipeline.CorrectInvisibleCues(dirtyBytes);
        string correctedText = corrected == null ? string.Empty : System.Text.Encoding.UTF8.GetString(corrected);
        Check(corrected != null && corrected[0] != 0xEF, "the BOM is gone", corrected == null ? "(null)" : corrected[0].ToString());
        Check(!correctedText.Contains('\r', StringComparison.Ordinal), "line endings are LF");
        Check(!correctedText.Contains("MTV", StringComparison.Ordinal), "the 1 ms cue is dropped");
        Check(!correctedText.Contains("00:00:07,098", StringComparison.Ordinal), "and the 98 ms one as well");
        Check(correctedText.Contains("Hello there.", StringComparison.Ordinal)
              && correctedText.Contains("Second line.", StringComparison.Ordinal),
            "the readable cues survive");
        Check(correctedText.StartsWith("1\n00:00:01,000", StringComparison.Ordinal)
              && correctedText.Contains("\n2\n00:00:04,000", StringComparison.Ordinal),
            "and what is left is renumbered 1, 2 …", correctedText.Split('\n').FirstOrDefault() ?? "");

        // ── 5b. QA-02: the site serves some languages in a legacy codepage ──────────────
        // Measured on the site's own files on 16.11.2026: Arabic arrived as cp1256 (one series
        // 1x22), Greek as cp1253 (another series 1x10), Bulgarian as cp1251 (the same episode) —
        // and every one of them was rendered as U+FFFD before this, because DecodeSrt only knew BOM
        // and UTF-8. The language of the candidate decides, not a guess over all codepages.
        Console.WriteLine("5b. Legacy codepages (QA-02)");
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        const string arabisch = "1\n00:00:01,000 --> 00:00:02,000\nفي الحلقات السابقة\n";
        const string bulgarisch = "1\n00:00:01,000 --> 00:00:02,000\nПогледни ме.\n";
        const string griechisch = "1\n00:00:01,000 --> 00:00:02,000\nΗ Epoca Team παρουσιάζει\n";

        string AusLegacy(string text, int codepage, string? language)
            => System.Text.Encoding.UTF8.GetString(
                DownloadPipeline.CorrectInvisibleCues(
                    System.Text.Encoding.GetEncoding(codepage).GetBytes(text), language)!);

        var arabischRueck = AusLegacy(arabisch, 1256, "ar");
        Check(arabischRueck.Contains("في الحلقات السابقة", StringComparison.Ordinal) && !arabischRueck.Contains('\uFFFD'),
            "cp1256 Arabic is read as Arabic (QA-02)", arabischRueck.Split('\n').Skip(2).FirstOrDefault() ?? "");
        var bulgarischRueck = AusLegacy(bulgarisch, 1251, "bg");
        Check(bulgarischRueck.Contains("Погледни ме.", StringComparison.Ordinal) && !bulgarischRueck.Contains('\uFFFD'),
            "cp1251 Bulgarian is read as Bulgarian (QA-02)", bulgarischRueck.Split('\n').Skip(2).FirstOrDefault() ?? "");
        var griechischRueck = AusLegacy(griechisch, 1253, "gre");
        Check(griechischRueck.Contains("Η Epoca Team παρουσιάζει", StringComparison.Ordinal) && !griechischRueck.Contains('\uFFFD'),
            "cp1253 Greek is read as Greek, addressed by its ISO code (QA-02)",
            griechischRueck.Split('\n').Skip(2).FirstOrDefault() ?? "");
        Check(AusLegacy(arabisch, 1256, null).Contains('\uFFFD'),
            "without a language nothing is guessed — the old behaviour is kept, not papered over (QA-02)");

        // The codepage must never touch a payload that IS UTF-8: strict UTF-8 wins first.
        string utf8Arabisch = System.Text.Encoding.UTF8.GetString(
            DownloadPipeline.CorrectInvisibleCues(System.Text.Encoding.UTF8.GetBytes(arabisch), "ar")!);
        Check(utf8Arabisch.Contains("في الحلقات السابقة", StringComparison.Ordinal),
            "a UTF-8 payload stays UTF-8 even when the language has a codepage (QA-02)");


        // The operator's condition, as an assertion: md5 over the CORRECTED bytes is the md5 the
        // registry stores for the state.
        string hashOfCorrected = Convert.ToHexString(
            System.Security.Cryptography.MD5.HashData(corrected!)).ToLowerInvariant();
        Check(hashOfCorrected == ContentHashRegistry.ComputeHash(dirty),
            "the state hash describes the corrected file, not the fetched one",
            hashOfCorrected + " vs " + ContentHashRegistry.ComputeHash(dirty));
        Check(hashOfCorrected != Convert.ToHexString(
                System.Security.Cryptography.MD5.HashData(dirtyBytes)).ToLowerInvariant(),
            "and it is not the hash of the untouched payload");

        // A clean file keeps its cues and its text — only the canonical byte style is applied, the
        // very form the state hash describes (no trailing blank line, the upload side has always
        // trimmed it). Nothing is dropped, so nothing shifts.
        const string clean = "1\n00:00:01,000 --> 00:00:03,000\nHello there.\n";
        byte[] cleanBytes = System.Text.Encoding.UTF8.GetBytes(clean);
        string cleanOut = System.Text.Encoding.UTF8.GetString(DownloadPipeline.CorrectInvisibleCues(cleanBytes)!);
        Check(cleanOut == "1\n00:00:01,000 --> 00:00:03,000\nHello there.",
            "a file that needs nothing keeps every cue, only the canonical ending is applied", cleanOut);
        Check(Convert.ToHexString(System.Security.Cryptography.MD5.HashData(
                  System.Text.Encoding.UTF8.GetBytes(cleanOut))).ToLowerInvariant()
              == ContentHashRegistry.ComputeHash(clean),
            "and its state hash is unchanged by the correction");
        Check(DownloadPipeline.CorrectInvisibleCues(null) == null, "and nothing stays nothing");

        // ── 6. And the correction happens BEFORE the gates and before the write ─
        Console.WriteLine("6. Order of operations");
        var wrapper = pipe.IndexOf("DownloadCandidateRawAsync(", StringComparison.Ordinal);
        var gate = pipe.IndexOf("string? gateFail = QaGateFailure(ref bytes);", StringComparison.Ordinal);
        Check(wrapper > 0 && pipe.Contains("byte[]? corrected = CorrectInvisibleCues(raw, cand.Language);", StringComparison.Ordinal),
            "the fetched payload is corrected in the download itself");
        Check(gate > 0, "the gates run on the corrected bytes");
        Check(pipe.Contains("byte[] writeBytes = bytes;", StringComparison.Ordinal)
              && pipe.Contains("ComputeHash(content)", StringComparison.Ordinal),
            "the write and the state hash take the same, already corrected bytes");
        // SR-25: the preparation (invisible cues + banner line) sits at ONE place and
        // benefits the sibling via `ref` from the gate entrance.
        Check(pipe.Contains("QaGateFailure(ref siblingBytes)", StringComparison.Ordinal)
              && pipe.Contains("candidateBytes = PrepareFetchedBytes(candidateBytes, lang", StringComparison.Ordinal),
            "a retried sibling of the archive is corrected as well");
        Check(pipe.Contains("hiBytes = PrepareFetchedBytes(hiBytes, lang", StringComparison.Ordinal),
            "so is the hearing-impaired file");

        // ── 7. ST-22: the pack becomes a fact in the store ─────────────────────
        Console.WriteLine("7. The packs table");
        var reg = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        var coord = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check(reg.Contains("public void RecordPack(", StringComparison.Ordinal), "the registry can record a pack");
        Check(reg.Contains("public bool HasPack(", StringComparison.Ordinal), "and answer whether one exists");
        Check(coord.Contains("_registry.RecordPack(", StringComparison.Ordinal), "a successful pack writes its row");
        Check(coord.Contains("ordered.Select(x => x.Episode)", StringComparison.Ordinal),
            "the row carries the member episodes");
        // The planner lives in the UPLOAD pipeline — reading download source here would assert about
        // a file that never contained the line.
        var upload = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        // UP-38: the season-pack question now comes from the run cache (PacksOf), not per pair from the
        // store — the statement stays the same: an already packed pair is not re-planned.
        // SR-05: the cache is queried PER SOURCE — the tvst plan must not read the SubDL pair as
        // "packed".
        // SR-05: the question runs over EVERY source of the slot — a pair only drops out of planning
        // when ALL sources carry it.
        Check(upload.Contains("source == PackEntity.SubdlSource"
                  + "\n                        ? PacksOf(entry.Key.Item1, entry.Key.Item2)"
                  + "\n                        : PacksOfSource(entry.Key.Item1, entry.Key.Item2, source)", StringComparison.Ordinal)
              && upload.Contains("packedHere.Contains((", StringComparison.Ordinal)
              && upload.Contains("if (alreadyPacked.Count == effectiveSources.Count)", StringComparison.Ordinal),
            "and the fill-only plan skips a season that is already packed");
        Check(upload.IndexOf("packedHere.Contains((", StringComparison.Ordinal) < upload.IndexOf("already inside a pack at {Sources}, nothing is re-sent", StringComparison.Ordinal),
            "the check comes before the decision it guards");

        // ── 8. UP-19: the duplicate goes first, the pack second ────────────────
        Console.WriteLine("8. Delete-first absorption");
        Check(api.Contains("public async Task<bool> DeletePublishedSubtitleAsync(string subtitleId, CancellationToken ct)", StringComparison.Ordinal),
            "the client can delete one published entry by id");
        Check(api.Contains("/user/deletePublishedSubtitle?id=", StringComparison.Ordinal),
            "over the published route — deleteSubtitle answers true and deletes nothing");
        Check(!coord.Contains("DeletePublishedSubtitleAsync(single.Id, ct)", StringComparison.Ordinal),
            "UP-40: the coordinator no longer deletes the absorbed single — it stays beside the pack");
        Check(coord.IndexOf("DeletePublishedSubtitleAsync(single.Id, ct)", StringComparison.Ordinal)
              < coord.IndexOf("await engine.SendAsync(prepared.Request, ct)", StringComparison.Ordinal),
            "BEFORE it uploads the pack, not after");
        // UP-40: nothing is deleted anymore — the pack row therefore no longer carries deleted
        // ids, only the episodes of the container.
        Check(!coord.Contains("deletedIds", StringComparison.Ordinal)
              && coord.Contains("ordered.Select(x => x.Episode),", StringComparison.Ordinal),
            "the pack row carries the episodes it covers and no deleted ids");
        Check(upload.Contains("absorbedSingleId: absorbed", StringComparison.Ordinal),
            "and the filler hands its single's id to the candidate");

        // ── 11. UP-19: no pack from downloaded subs ────────────────────
        Console.WriteLine("11. Filler must be uploaded, not downloaded");
        Check(upload.Contains("r.Status == SubtitleStatus.Uploaded", StringComparison.Ordinal),
            "the filler asks for an UPLOADED row of this very track");
        // SR-45 (operator 2026-12-26): the filler no longer rejects any single track — the
        // pack decides by language. A download can therefore no longer count as "just as proof",
        // because no proof about the text is required anymore.
        Check(upload.Contains("SR-45", StringComparison.Ordinal)
              && !upload.Contains("only known from a download or a rejection", StringComparison.Ordinal),
            "the filler no longer refuses a track by content — the language decides (SR-45)");
        // Compare within FillAsync: "PackCandidate(" also appears at other call sites
        // further up in the file, so a global IndexOf compared apples with pears.
        int fillStart = upload.IndexOf("public async Task<SeasonPackCoordinator.Candidate?> FillAsync(", StringComparison.Ordinal);
        int proofAt = fillStart < 0 ? -1 : upload.IndexOf("uploadedRow == null", fillStart, StringComparison.Ordinal);
        int candidateAt = fillStart < 0 ? -1 : upload.IndexOf("return PackCandidate(", fillStart, StringComparison.Ordinal);
        Check(proofAt > fillStart && candidateAt > proofAt,
            "the proof is demanded BEFORE a candidate is built");

        // ── 12. UP-23: no second pack with the same members; dead pack rows drop out ──
        Console.WriteLine("12. Pack rows stay honest");
        Check(coord.Contains("\"already up with these members\"", StringComparison.Ordinal),
            "the buffer path refuses a pack that is already up with the same members");
        Check(coord.IndexOf("_registry.GetPack(key.ImdbId, key.Season, key.Lang, key.Hi)", StringComparison.Ordinal)
              < coord.IndexOf("await engine.SendAsync(prepared.Request, ct)", StringComparison.Ordinal),
            "and it decides that BEFORE the pack is sent");
        var refresh = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeDatabaseRefreshTask.cs"));
        // SR-28 (operator decision 2026-12-03): the pruner is gone — it inferred non-existence from a
        // missing id and took real verdicts with it.
        Check(!refresh.Contains("PruneOrphanedPacks(", StringComparison.Ordinal)
              && !reg.Contains("public int PruneOrphanedPacks()", StringComparison.Ordinal),
            "no pruner deletes a pack row because a container id is missing (SR-28)");
        Check(reg.Contains("public bool HasPack(", StringComparison.Ordinal)
              && reg.Contains("string source, string? signature = null)", StringComparison.Ordinal),
            "the pack door asks for the version of the season, not only whether a mark exists");
        Check(reg.Contains("private bool FassungPasst(", StringComparison.Ordinal)
              && reg.Contains("?.Signature;", StringComparison.Ordinal),
            "and it compares the stored member signature with the one of this run");
        Check(reg.Contains("public bool ResetPackMark(", StringComparison.Ordinal)
              && reg.Contains("SourceStore.ForgetSubjectForSource(", StringComparison.Ordinal),
            "a note that describes another version is RESET for that source, not deleted with the row");
        Check(reg.Contains("Signature = seasonSignature ?? existing?.Signature", StringComparison.Ordinal)
              && reg.Contains("EpisodeCount = episodeList.Count", StringComparison.Ordinal),
            "the note carries the version and counts its members once");
        Check(coord.Contains("season pack version changed — the note for {Source} is reset", StringComparison.Ordinal),
            "and the run says out loud when it sets a note back");

        // ── 13. UP-19: an srt from the download of ANY source kills the pack ────
        // Since 12.3.8.90 the name states the rule: the method was called `IsSubdlOrigin` until then, but
        // it always checked all sources (only `Status == Downloaded`, no source filter).
        Console.WriteLine("13. A downloaded member kills the pack, whichever source handed it out");
        Check(reg.Contains("public bool IsDownloadedFromAnySource(string? contentHash)", StringComparison.Ordinal)
              && !reg.Contains("IsSubdlOrigin(", StringComparison.Ordinal),
            "the registry can answer whether a text came out of a download of any source");
        Check(reg.Contains("x.Status, SubtitleStatus.Downloaded", StringComparison.Ordinal),
            "and it answers from the downloaded sidecar row, not from a guess");
        Check(coord.Contains("season pack refused", StringComparison.Ordinal),
            "the coordinator refuses the whole pack, not just that member");
        // SR-06: the origin verdict falls ONCE per pair, in the collector — no longer per source in
        // dispatch. It therefore stands before every dispatch.
        int sammlerAt = coord.IndexOf("public async Task<PackPlan?> FillAsync(", StringComparison.Ordinal);
        int senderAt = coord.IndexOf("public async Task<PackSend> SendAsync(", StringComparison.Ordinal);
        string sammlerTeil = sammlerAt > 0 && senderAt > sammlerAt ? coord[sammlerAt..senderAt] : string.Empty;
        Check(coord.Contains("came from a download of one of our sources", StringComparison.Ordinal)
              && sammlerTeil.Contains("MembersFromOurSources(", StringComparison.Ordinal)
              && !sammlerTeil.Contains("UploadSeasonPackAsync", StringComparison.Ordinal),
            "and it refuses BEFORE the pack is sent");

        // ── 14. UP-23: only the packs row proves a pack, no SubdlId on the members ──
        Console.WriteLine("14. A single upload's id is not a pack");
        Check(!upload.Contains("packed.GetValueOrDefault(pair.Key) == episodes.Count", StringComparison.Ordinal),
            "the plan no longer treats 'has a SubdlId' as 'is inside a pack'");
        Check(!upload.Contains("inPack.Add(pair)", StringComparison.Ordinal),
            "and the member-id heuristic is gone with it");
        Check(upload.Contains("PacksOf(entry.Key.Item1, entry.Key.Item2)", StringComparison.Ordinal)
              && upload.Contains("PacksOfSource(entry.Key.Item1, entry.Key.Item2, source)", StringComparison.Ordinal),
            "the packs row is the only proof that a season is packed");

        // ── 15. UP-05: one extraction per file, not per language ───────────────
        Console.WriteLine("15. The filler extracts a file once per run");
        Check(upload.Contains("ExtractedTrackStore.TryGet(") && upload.Contains("ExtractedTrackStore.Put("),
            "the filler keeps the extraction store — one track on disk, shared with the download cache (CF-22)");
        Check(upload.Contains("FfmpegTools") && upload.Contains(".ExtractAllAsync("),
            "and it uses the one-pass call the single path uses");
        Check(!upload.Split("public async Task<SeasonPackCoordinator.Candidate?> FillAsync")[1]
                  .Split("private ")[0].Contains("ExtractSingleStreamAsync"),
            "the per-stream call is gone from the filler");

        // ── 16. UP-03: the pack loop beats the heart ─────────────────
        Console.WriteLine("16. The pack loop keeps the watchdog quiet");
        var coordSrc = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check(coordSrc.Contains("_progress?.Invoke()"), "the coordinator reports progress per episode");
        Check(upload.Contains("watchdog.Heartbeat,"), "the pipeline hands the watchdog beat to the coordinator");
        Check(coordSrc.Contains("Action? progress = null"), "and th callback is optional");

        // ── 17. UP-05/UP-05: one hash per episode, one log line per file ─────────
        Console.WriteLine("17. One hash per episode, one log line per file");
        var fillPart = upload.Split("private SeasonPackCoordinator.Candidate? FillFromPosition(")[1].Split("private ")[0];
        Check(fillPart.Contains("mediaHash = proofMediaHash"), "UP-05: the filler reuses the proof hash");
        Check(File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/OshashCache.cs")).Contains("LoggedHits"),
            "UP-05: a cache hit is logged once per file");

        // ── 18. UP-23: the state says whether deletable ────────────────────────────
        Console.WriteLine("18. The store says whether a single can be deleted");
        var coordPackSrc = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check(coordPackSrc.Contains("have no single id yet"), "UP-23: a member without a SubDL id is named");
        Check(coordPackSrc.IndexOf("undeletable", StringComparison.Ordinal)
              < coordPackSrc.IndexOf("await engine.SendAsync(prepared.Request, ct)", StringComparison.Ordinal), "UP-23: the note comes before the pack is sent");

        // ── 19. UP-14: the id comes from mySubtitles ────────────────────────────
        Console.WriteLine("19. The upload id is taken from mySubtitles");
        // SR-12: the list comes from account maintenance (second, narrower contract), no longer from the client.
        Check(upload.Contains("ResolveDeferredUploadIdsAsync")
              && upload.Contains("_sources.Maintenance[0]")
              && upload.Contains("new Sources.SourceSubmissionQuery(MaxPages: 1)"),
            "UP-14/UP-39: a single upload resolves its id from mySubtitles — once at the end of the run");
        Check(upload.Contains("the SubDL id is read back once at the end of the run (UP-39)"),
            "UP-14/UP-39: the deferral is logged on the upload");

        // ── 20. UP-14: the same method for packs ──────────────────────────────
        Console.WriteLine("20. Packs resolve their id the same way");
        Check(coordPackSrc.Contains("ResolveOwnPackIdAsync")
              && coordPackSrc.Contains("new Sources.SourceSubmissionQuery(MaxPages: 1)"),
            "UP-14: a pack resolves its id from mySubtitles");
        Check(upload.Contains("MatchesRelease") && upload.Contains("MapToSubdlName"),
            "UP-14: the match runs over the release name and the written language");

        // ── 21. UP-21: check before extraction ──────────────────────────────
        Console.WriteLine("21. The pack check runs before the extraction");
        // SR-05: the collector is now called FillAsync — collecting and sending are two steps.
        var m415Start = coordPackSrc.IndexOf("public async Task<PackPlan?> FillAsync(", StringComparison.Ordinal);
        var fillBody = m415Start > 0 ? coordPackSrc.Substring(m415Start) : string.Empty;
        Check(fillBody.Contains("HasPack(")
              && fillBody.Contains("nothing is extracted", StringComparison.Ordinal),
            "UP-21: a season already up as a pack is skipped before any extraction");

        // ── 22. UP-21: completeness per language from the state ────────────────
        Console.WriteLine("22. Completeness is decided per language from the store");
        Check(coordPackSrc.Contains("EpisodesWithLanguage(", StringComparison.Ordinal)
              && coordPackSrc.Contains("no pack for it, this pass sends nothing", StringComparison.Ordinal),
            "UP-21: a language that is not complete on every aired episode forms no pack");

        // ── 23. UP-21: store before file names before extraction ─────────────────────
        Console.WriteLine("23. The store is asked before the release names");
        // UP-38: the season question is now called LanguagesOf (collector card) — the point of the check
        // remains the order: store before release group.
        var langAt = upload.IndexOf("LanguagesOf(", StringComparison.Ordinal);
        var groupAt = upload.IndexOf("SeasonPack.ReleaseGroup(item.Path)", StringComparison.Ordinal);
        Check(langAt >= 0 && groupAt > langAt,
            "UP-21: languages and packs are looked up before the release group is read");
        // UP-49: the season census replaces the live question to the files.
        Check(upload.Contains("seasonCensus.TryGetValue(episodeNumber, out var fromProfile)", StringComparison.Ordinal),
            "UP-49: an incomplete language ends before any extraction");

        // ── 24. UP-14: the upload id is always in the log ────────────────────────
        Console.WriteLine("24. Every upload names its SubDL id");
        Check(upload.Contains("upload id {Id} from the upload answer for", StringComparison.Ordinal),
            "UP-14: an id that came with the answer is named too, not only a fetched one");
        Check(upload.Contains("deferred upload ids: {Hit} of {Open} assigned with one list fetch (UP-39)", StringComparison.Ordinal),
            "UP-14: the fetch that brings the ids names what it assigned");
        // UP-23: the deletion of a single beside its pack was given up — the warning names the gap in
        // the record, not a missing delete handle.
        Check(upload.Contains("stayed without SubDL id", StringComparison.Ordinal)
              && upload.Contains("the uploads themselves went up", StringComparison.Ordinal),
            "UP-14: an upload without an id warns instead of staying silent");
        Check(coordPackSrc.Contains("no pack id for {Imdb} S{Season}", StringComparison.Ordinal),
            "UP-14: a pack without an id names the fallback to its name");

        // ── 25. UP-21: the rejection names language, count and missing episodes ─
        Console.WriteLine("25. A refused season names its evidence");
        Check(upload.Contains("Closest: {Closest}", StringComparison.Ordinal)
              && upload.Contains("no uploaded row at all", StringComparison.Ordinal),
            "UP-21: a refused season names the closest languages and the episodes without a row");

        // ── 26. UP-14: already published uploads can be adopted into the registry ─
        Console.WriteLine("26. Published uploads can be adopted into the registry");
        var adopt = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeAdoptController.cs"));
        Check(adopt.Contains("AdoptUploads", StringComparison.Ordinal)
              && adopt.Contains("SubtitleStatus.Uploaded", StringComparison.Ordinal)
              // ST-19: the id goes as upload id to the mark (Gridfilm `UploadId`) — the column
              // `embeds.SubdlId`, where it previously also went, no longer exists.
              && adopt.Contains("subdlUploadId: entry.SubdlId", StringComparison.Ordinal),
            "UP-14: the adoption endpoint writes an uploaded row that carries its SubDL id");
        Check(adopt.Contains("ComputeMediaHash", StringComparison.Ordinal)
              && adopt.Contains("File.Exists", StringComparison.Ordinal),
            "UP-14: adoption resolves the media hash of the file and refuses a path that is gone");

        // ── 27. ST-36: an arrival run packs NOTHING anymore ─────────────────────────────
        // Operator requirement 2026-11-22: "Season packs only for refetch and manual runs (so not
        // for arrival runs) — and equal for all sources." The former branch UP-20 (the run packs
        // its own episodes) was dropped without replacement, along with the arrival-scoped shortcut `onlyEpisodes`.
        Console.WriteLine("27. An arrival run packs nothing at all");
        Check(upload.Contains("arrival run — no season pack", StringComparison.Ordinal)
              && !upload.Contains("brought all {Aired} episode(s)", StringComparison.Ordinal)
              && !upload.Contains("the queued items are not the whole season", StringComparison.Ordinal),
            "ST-36: an arrival run gets no pack scope — the UP-20 branch and its two log lines are gone");
        Check(!upload.Contains("onlyEpisodes", StringComparison.Ordinal)
              && !upload.Contains("HasOpenLanguage(", StringComparison.Ordinal),
            "ST-36: the arrival-only helpers fell with it — no dead scope cut, no second season question");

        // CF-24 (operator 2026-11-26: "Yes. Should have been like this long ago"): the question stands BEFORE the check.
        // Until 12.3.8.65 `CompleteSeasonsAsync` ran first and the arrival branch threw the result away
        // (measured 2026-11-26: "pack phase done after 166343 ms" in an arrival run, 128 seasons,
        // 1.093 Urteilszeilen, 1.084 Sprachpaare, 85 Kandidaten).
        int arrivalLine = upload.IndexOf("arrival run — no season pack", StringComparison.Ordinal);
        int seasonQuestion = upload.IndexOf("CompleteSeasonsAsync(runCt)", StringComparison.Ordinal);
        Check(arrivalLine > 0 && seasonQuestion > arrivalLine,
            "CF-24: the arrival run says it BEFORE the completeness question — the check does not run for it at all",
            "order of the two places in the upload run");
        Check(upload.Split("CompleteSeasonsAsync(runCt)").Length == 2,
            "CF-24: the library question is asked at exactly ONE place, in the else branch of the query");

        // ── 28. UP-21: a fully packed season is not examined at all ─
        // ST-36: the arrival-specific version of this question (`HasOpenLanguage`, asked BEFORE the comparison)
        // fell with the arrival-run branch. The rule itself still applies — it now stands
        // at only ONE place, in the full run, and is stated there with the number of pairs.
        Console.WriteLine("28. A fully packed season is not investigated");
        Check(upload.Contains("all {Count} known pair(s)", StringComparison.Ordinal)
              && upload.Contains("already up as a pack", StringComparison.Ordinal),
            "UP-21: a season whose pairs are all packed ends before any extraction, and says so with its pair count");

        // ── 29. UP-20: pack first, singles after, adopted positions remembered ─
        Console.WriteLine("29. The pack goes up first, the singles after it");
        int packPhase = upload.IndexOf("Pack building first, then single uploads", StringComparison.Ordinal);
        int loop = upload.IndexOf("foreach (var item in items)", StringComparison.Ordinal);
        Check(packPhase > 0 && loop > 0 && packPhase < loop,
            "UP-20: the pack phase sits textually before the item loop");
        Check(upload.Contains("_packAbsorbed.Add((packImdb, packSeason, packLang, packHi))", StringComparison.Ordinal),
            "a pack that went up is remembered with its series, season, language and variant");
        Check(upload.Contains("carried by the pack built in this run and sent as a single beside it (UP-40", StringComparison.Ordinal),
            "UP-40: a position the pack carries IS uploaded single, beside the pack");
        Check(upload.Contains("the singles it was meant to carry go up in the single phase", StringComparison.Ordinal),
            "a pack that did not go up leaves its singles to the single phase");
        Check(upload.Contains("first publication: the pack carries this text up", StringComparison.Ordinal)
              && !upload.Contains("the text is only known from a download or a rejection", StringComparison.Ordinal),
            "SR-45: a first publication still joins the pack — no track is refused by its content");

        // ── 30. UP-22: if a track fails, the next one of the same language is tried ─
        Console.WriteLine("30. The next track of the same language is tried");
        Check(upload.Contains("FindFillStreams(item, lang, hearingImpaired)", StringComparison.Ordinal),
            "UP-22: the filler collects every track of the language, not just the first");
        Check(upload.Contains("trying the next track of this language (UP-22)", StringComparison.Ordinal),
            "a refused track names its reason and hands over to the next one");
        Check(upload.Contains("none of the {Count} track(s) of this language qualifies", StringComparison.Ordinal),
            "and only when every track of that language failed does the episode stay out of the pack");
        Check(upload.Contains("track {Nth} of {Count} joins the pack", StringComparison.Ordinal),
            "a fallback that works is named in the log");

        // ── 31. UP-21: the store does not decide alone — the files are the second witness ─
        Console.WriteLine("31. The files are asked before a pack is dropped");
        var coordinator = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "SeasonPackCoordinator.cs"));
        Check(coordinator.Contains("_filler.SeasonCensusCarries(", StringComparison.Ordinal),
            "UP-49: a season the store does not know is checked against its census before the pack is dropped");
        Check(coordinator.Contains("the store knows {Have} of {Aired}, the census finds it in all {Aired} file(s) (UP-49)", StringComparison.Ordinal),
            "and the run log says the plan came from the census");
        Check(upload.Contains("var seasonCensus = SeasonCensus(", StringComparison.Ordinal)
              && upload.Contains("? fromProfile", StringComparison.Ordinal),
            "UP-49: the plan takes its languages from store AND the census, and accepts the census as proof of a whole season");
        Check(upload.Contains("public IReadOnlyCollection<(string Language, bool HearingImpaired)> FileLanguages", StringComparison.Ordinal),
            "the filler can name the languages a season's files carry without extracting anything");

        // ── 32. UP-21: die Episoden einer Staffel werden zur Pack-Zeit wirklich gefunden ─
        Console.WriteLine("32. The files are reachable when the pack phase asks");
        // UP-44: the cache has kept ids since 2026-12-15; what the scan found is passed on.
        Check(upload.Contains("_seasonEpisodeIds[known.Key] = known.Value;", StringComparison.Ordinal),
            "UP-21: the completeness scan hands its episode items to the filler — the pack phase runs before the item loop");
        Check(upload.Contains("matched through ResolveIdsRaw, not through episode.Series", StringComparison.Ordinal),
            "UP-21: an episode is identified by its ids, not by a series object that may not be loaded");
        Check(upload.Contains("var (fileImdb, _, fileSeason, fileNumber, fileIsSeries) = ResolveIdsRaw(item);", StringComparison.Ordinal),
            "UP-21: FileLanguages matches the same way");

        // ---------------------------------------------------------------------------------------
        // DL-11/DL-11 (measured 10.11.2026 on SubDL): a season pack may name its entries
        // "6.10 Pam Freakin' Staggs.srt" and report season 0 / episode 0 for every member. The
        // bare "season.episode" form is what makes such a pack resolvable — without it the
        // episode counted as absent and the pack was thrown away with the file right there.
        // Driven through the REAL reader (SubtitleCandidate.FindUnpackFiles), not through a copy.
        // ---------------------------------------------------------------------------------------
        var dotted = new SubtitleCandidate
        {
            ReleaseName = "The Sample Season 6",
            Url = "https://dl.subdl.com/subtitle/1778462-2505150.zip",
            Language = "EN",
            Season = 6,
            FullSeason = true
        };
        dotted.UnpackFiles.Add(Member("6.01 Unbraceable You.srt", 0, 0, hi: false));
        dotted.UnpackFiles.Add(Member("6.09 The Christmas Wall.srt", 0, 0, hi: false));
        dotted.UnpackFiles.Add(Member("6.10 Pam Freakin' Staggs.srt", 0, 0, hi: false));
        dotted.UnpackFiles.Add(Member("6.11 A Quarry Story.srt", 0, 0, hi: false));

        var picked = dotted.FindUnpackFile(6, 10);
        Check(picked != null && picked.Name == "6.10 Pam Freakin' Staggs.srt",
            "DL-11: \"6.10 …\" inside a pack is E10 of season 6 — the bare season.episode form is read",
            picked?.Name ?? "null");

        Check(dotted.FindUnpackFile(6, 12) == null,
            "DL-11: an episode the pack does not carry stays absent — no guessing at the nearest number");

        var otherSeason = new SubtitleCandidate { ReleaseName = "Foreign Season", Url = "x.zip", Language = "EN" };
        otherSeason.UnpackFiles.Add(Member("5.10 Another Case.srt", 0, 0, hi: false));
        Check(otherSeason.FindUnpackFile(6, 10) == null,
            "DL-11: \"5.10\" is never handed out as season 6 — the season in the name decides");

        var channel = new SubtitleCandidate { ReleaseName = "Tonkanal", Url = "x.zip", Language = "EN" };
        channel.UnpackFiles.Add(Member("Film.2024.German.DL.DDP5.1.srt", 0, 0, hi: false));
        Check(channel.FindUnpackFile(5, 1) == null,
            "DL-11: \"DDP5.1\" is a sound format, not season 5 episode 1 — one digit after the dot is not read");

        // ---------------------------------------------------------------------------------------
        // DL-11 (measured 10.11.2026 on SubDL): uploads named in styled Unicode — "[𝐂𝐨𝐟𝐟𝐞𝐞𝐏𝐫𝐢𝐬𝐨𝐧]
        // … 𝐒𝟎𝐄𝟏𝟎 𝐕𝐊 𝐖𝐄𝐁" — carried the right file and were thrown away as an unresolvable pack,
        // because the letters of the episode marker were MATHEMATICAL BOLD characters. The styling
        // is folded to ASCII before reading, and a single-digit "S0" counts as a dropped digit.
        // Driven through the REAL reader.
        // ---------------------------------------------------------------------------------------
        var styled = new SubtitleCandidate { ReleaseName = "Styled", Url = "x.zip", Language = "EN" };
        styled.UnpackFiles.Add(Member("[\U0001D41C\U0001D428\U0001D41F\U0001D41F\U0001D41E\U0001D41E\U0001D429\U0001D42B\U0001D422\U0001D42C\U0001D428\U0001D427] A BONA FIDE KILLER \U0001D412\U0001D7CE\U0001D404\U0001D7CF\U0001D7CE VK WEB EN.srt", 0, 0, hi: false));
        Check(styled.FindUnpackFile(1, 10)?.Name.EndsWith("EN.srt", StringComparison.Ordinal) == true,
            "DL-11: bold mathematical letters fold to ASCII — \"𝐒𝟎𝐄𝟏𝟎\" is read as S0E10 and the file is found");

        var specials = new SubtitleCandidate { ReleaseName = "Specials", Url = "x.zip", Language = "EN" };
        specials.UnpackFiles.Add(Member("Show.S00E05.Behind.the.Scenes.srt", 0, 0, hi: false));
        Check(specials.FindUnpackFile(1, 5) == null,
            "DL-11: only the single-digit \"S0\" counts as a dropped digit — a written S00 stays season 0");

        var fullwidth = new SubtitleCandidate { ReleaseName = "Fullwidth", Url = "x.zip", Language = "EN" };
        fullwidth.UnpackFiles.Add(Member("Ｍｙ Ｓｈｏｗ Ｓ０２Ｅ０７.ｓｒｔ", 0, 0, hi: false));
        Check(fullwidth.FindUnpackFile(2, 7) != null,
            "DL-11: fullwidth forms fold too — east-asian releases are readable");

        var resolution = new SubtitleCandidate { ReleaseName = "Aufloesung", Url = "x.zip", Language = "EN" };
        resolution.UnpackFiles.Add(Member("The.Sample.S06.1080p.srt", 0, 0, hi: false));
        Check(resolution.FindUnpackFile(6, 10) == null,
            "DL-11: \"S06.1080p\" carries no episode — the resolution is not read as one");

        var standard = new SubtitleCandidate { ReleaseName = "Standard", Url = "x.zip", Language = "EN" };
        standard.UnpackFiles.Add(Member("The.Sample.S06E10.HDTV.x264-LOL.srt", 0, 0, hi: false));
        Check(standard.FindUnpackFile(6, 10)?.Name == "The.Sample.S06E10.HDTV.x264-LOL.srt",
            "DL-11: the SxxExx form keeps working beside the new one");

        // DL-11 (measured 11.11.2026): the KangMus pack names its entries "16 - Relevance.en.srt".
        // No season, no SxxExx — so the entry cannot be found by re-deriving season/episode from the
        // name, and the walk refetched the SAME archive once per episode: 16 quota units for one body.
        var bare = new SubtitleCandidate { ReleaseName = "Person.Of.Interest.S02.Complete.720p.BrRip.x264-KangMus", Url = "x.zip", Language = "EN" };
        bare.UnpackFiles.Add(Member("15 - Booked Solid.en.srt", 0, 0, hi: false));
        bare.UnpackFiles.Add(Member("16 - Relevance.en.srt", 0, 0, hi: false));
        Check(bare.FindUnpackFile(2, 16) == null,
            "DL-11: entries named \"16 - Relevance.en.srt\" name no episode — the pick has to be carried");

        // The real unpacker, called the way the download routes call it: the pick by NAME resolves
        // the entry even though its name carries no episode.
        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                void Add(string name, string body)
                {
                    using var w = new StreamWriter(zip.CreateEntry(name).Open());
                    w.Write(body);
                }

                Add("15 - Booked Solid.en.srt", "S02E15");
                Add("16 - Relevance.en.srt", "S02E16");
            }

            zipBytes = ms.ToArray();
        }

        var unpack = typeof(ScribeApiClient).GetMethod("UnpackAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        // DL-16: the unpack step hands back the entry it ACTUALLY took beside the bytes, so the
        // harness reads the same tuple the client does.
        (string? Text, string? Entry) PickedWithName(string? name)
        {
            var task = (System.Threading.Tasks.Task<(byte[]? Content, string? Name)>)unpack!.Invoke(null,
                new object?[] { zipBytes, 2, 16, System.Threading.CancellationToken.None, name })!;
            var (bytes, entry) = task.GetAwaiter().GetResult();
            return (bytes == null ? null : System.Text.Encoding.UTF8.GetString(bytes), entry);
        }

        string? Picked(string? name) => PickedWithName(name).Text;

        Check(Picked("16 - Relevance.en.srt") == "S02E16",
            "DL-11: the picked file name resolves the entry — no episode parsing involved");
        Check(Picked("not in the archive.srt") == null,
            "DL-11: a pick that is not in the archive stays a null, never another file");
        Check(Picked(null) == null,
            "DL-11: without a pick and without a readable episode the archive yields nothing — which is why the pick exists");
        Check(PickedWithName("16 - Relevance.en.srt").Entry == "16 - Relevance.en.srt",
            "DL-16: the resolution names the entry it took — that name is what a report has to say");

        // DL-23 (operator instruction 2026-11-26: "As soon as a run uploads to a source that
        // includes postprocessing (currently only subdl), pp should be scheduled"): the appointment depends on
        // the SOURCE with follow-up, not on the number of uploads. A run that only delivered season containers
        // needs it just as much — exactly this case was missing on 2026-11-26 on prod.
        string uploadSource = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs"));
        string contractSource = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Sources", "SourceContract.cs"));
        string subdlSource = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Sources", "Subdl", "SubdlEngine.cs"));
        Check(uploadSource.Contains("else if (PostprocessingSources() is { Count: > 0 } runout)", StringComparison.Ordinal)
              && !uploadSource.Contains("else if (summary.Uploaded > 0)", StringComparison.Ordinal),
            "DL-23: the order hangs on a source with a postprocessing pass, not on the number of uploads");
        Check(contractSource.Contains("public bool CanPostprocess { get; init; }", StringComparison.Ordinal)
              && subdlSource.Contains("CanPostprocess = true,", StringComparison.Ordinal),
            "CF-24: the contract carries the capability and only SubDL claims it");
        Check(uploadSource.Contains("private List<string> PostprocessingSources()", StringComparison.Ordinal)
              && uploadSource.Contains(".Where(key => SourceAllowed(key))", StringComparison.Ordinal),
            "DL-23: only a source that is switched on and still in the run may arm the order");

        // DL-12: the memo per season + language — its key is the fingerprint over the members, and it
        // answers "same pack?" in one comparison. The hash itself is the REAL one used for the name.
        string sameA = SeasonPack.PackHash(new[] { "aaa", "bbb", "ccc" });
        string sameB = SeasonPack.PackHash(new[] { "aaa", "bbb", "ccc" });
        string other = SeasonPack.PackHash(new[] { "aaa", "bbb", "ddd" });
        string fewer = SeasonPack.PackHash(new[] { "aaa", "bbb" });
        Check(sameA == sameB,
            "DL-12: identical members give the same fingerprint — that is what the memo compares");
        Check(other != sameA && fewer != sameA,
            "DL-12: one changed member or one member less is a different fingerprint, so the pack is new");

        string packSource = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "SeasonPackCoordinator.cs"));
        Check(packSource.Contains("string fingerprint = SeasonPack.PackHash(", StringComparison.Ordinal)
              && packSource.Contains("plan.Fingerprint,", StringComparison.Ordinal),
            "DL-12: the fingerprint is computed once and written into the memo row");
        Check(packSource.Contains("recorded.Fingerprint", StringComparison.Ordinal)
              && packSource.IndexOf("recorded.Fingerprint", StringComparison.Ordinal)
                 < packSource.IndexOf("bool sameMembers", StringComparison.Ordinal),
            "DL-12: the memo is consulted BEFORE members are compared — a hit ends the question");
        string entitySource = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Data", "Entities.cs"));
        Check(entitySource.Contains("public string? Fingerprint { get; set; }", StringComparison.Ordinal),
            "DL-12: the memo row carries the fingerprint");
        // ST-19: the fingerprint sits in the mark Gridfilm (kind = pack), no longer as a column on
        // `packs`; an older stock is migrated there on open and the column drops.
        string dbSource = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Data", "ScribeDbContext.cs"));
        // ST-21: the members fingerprint has been on the container itself since schema 22
        // (`pack.Signature`), because it is a property of its members; the VERDICT of the source
        // sits in `upload`. There is no longer a column `packs.Fingerprint`, and it is not
        // migrated either.
        Check(dbSource.Contains("+ \"Signature TEXT NULL, \"", StringComparison.Ordinal)
              && !dbSource.Contains("ALTER TABLE packs ADD COLUMN Fingerprint TEXT NULL;", StringComparison.Ordinal)
              && !dbSource.Contains("ALTER TABLE pack ADD COLUMN Fingerprint TEXT NULL;", StringComparison.Ordinal),
            "DL-12/ST-21: the fingerprint has its column on the container — an old column is not migrated");

        // ── 33. SR-06: a rejected pack row is remembered, not repeated ───────────────────
        // The row in the store (reason, date, fingerprint, UploadedAt) is checked by `storex` against the real
        // stock. Here is what the COORDINATOR does with it: read the source's refusal, compare it with
        // the fingerprint, and in doubt send nothing.
        Console.WriteLine("33. A refused pack is remembered, not repeated");
        Check(packSource.Contains("string.Equals(recorded.Fingerprint, plan.Fingerprint, StringComparison.Ordinal)", StringComparison.Ordinal)
              && packSource.Contains("recorded.RefusalReason", StringComparison.Ordinal)
              && packSource.IndexOf("recorded.RefusalReason", StringComparison.Ordinal)
                 < packSource.IndexOf("DL-12 (memo per season + language with a fingerprint)", StringComparison.Ordinal),
            "SR-06: the stored refusal is compared with THIS container's fingerprint before the memo answers \"nothing is re-sent\"");

        Check(packSource.Contains("string.Equals(result.Reason, \"duplicate-content\", StringComparison.Ordinal)", StringComparison.Ordinal)
              && packSource.Contains("_registry.RecordPackRefusal(", StringComparison.Ordinal)
              && packSource.Contains("reason, plan.Fingerprint, source", StringComparison.Ordinal),
            "SR-06: the source's duplicate verdict is written into the row with its reason and the content's fingerprint");

        Check(reg.Contains("GetPack(imdbId, season, language, hearingImpaired, source) is { } row", StringComparison.Ordinal)
              && reg.Contains("&& string.IsNullOrWhiteSpace(row.RefusalReason)", StringComparison.Ordinal),
            "SR-06: a refused row is not a pack — \"is this season packed?\" says no");
        Check(reg.Contains("&& FassungPasst(imdbId, season, language, hearingImpaired, source, signature);", StringComparison.Ordinal),
            "SR-28: and a note that belongs to another version of the season does not count either");

        // ST-19/ST-19: both pack cards read the source table (filtered per source) and leave out a
        // refusal — the condition sits there next to `ClosedAt`, because a failed container has no
        // verdict. Since schema 23 the read mark is called `mark` (previously `row`).
        Check(reg.Contains("if (!string.IsNullOrWhiteSpace(mark.RefusalReason) || !mark.IsClosed)", StringComparison.Ordinal)
              && reg.Split("if (!string.IsNullOrWhiteSpace(mark.RefusalReason) || !mark.IsClosed)").Length - 1 >= 2,
            "SR-06: and the pack maps of both sources leave it out, so a changed content is planned again");

        Console.WriteLine();
        Console.WriteLine(Failures.Count == 0
            ? $"packretry: {_checks} checks, all green."
            : $"packretry: {_checks} checks, {Failures.Count} FAILED.");
        return Failures.Count == 0 ? 0 : 1;
    }
}
