// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System.Collections.Generic;

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// F-M247 (user decision 28.09.2026: "Dryrun geht nie in die Statistik"): the cumulative counters a
/// finished run contributes — with a dry run contributing nothing.
/// <para>
/// A dry run does real work: it searches, ranks, runs the id test and the QA gates, and every
/// one of those steps bumps a counter in its summary. But it saves and uploads NOTHING. Letting
/// those numbers through means the statistics report subtitles nobody wrote, which is what
/// happened live on 28.09.2026 — 771 of the 858 "downloaded" entries came from one afternoon of
/// dry runs.
/// </para>
/// <para>
/// The rule lives HERE and only here, because <see cref="ScheduledTasks.ScribeEventDispatcher"/>
/// is the single writer of the statistics row. Gating the counters at each increment site would
/// mean six places that can each drift; gating them once, at the boundary, means a new counter
/// added later is either routed through this type or is visibly outside it.
/// </para>
/// </summary>
public readonly struct StatusCounterDelta
{
    /// <summary>
    /// Initializes a new instance of the <see cref="StatusCounterDelta"/> struct.
    /// </summary>
    public StatusCounterDelta(
        long uploaded,
        long downloaded,
        long rejectedDownload,
        long rejectedUpload,
        long fittedToAudio,
        long languageCodesAllocated,
        long looseSubtitlesRenamed,
        long brokenReported = 0,
        long seasonPacksUploaded = 0,
        long seasonPacksDownloaded = 0,
        long fittedToSubtitle = 0,
        long downloadedSubs = 0,
        long seasonPackSubs = 0,
        IReadOnlyDictionary<string, int>? rejectedReasons = null,
        long seasonPackSubsUploaded = 0,
        long uploadedSubs = 0)
    {
        Uploaded = uploaded;
        Downloaded = downloaded;
        RejectedDownload = rejectedDownload;
        RejectedUpload = rejectedUpload;
        FittedToAudio = fittedToAudio;
        LanguageCodesAllocated = languageCodesAllocated;
        LooseSubtitlesRenamed = looseSubtitlesRenamed;
        BrokenReported = brokenReported;
        SeasonPacksUploaded = seasonPacksUploaded;
        SeasonPacksDownloaded = seasonPacksDownloaded;
        DownloadedSubs = downloadedSubs; // F-M980
        SeasonPackSubs = seasonPackSubs; // F-M980
        SeasonPackSubsUploaded = seasonPackSubsUploaded; // F-M985
        UploadedSubs = uploadedSubs; // F-M999
        FittedToSubtitle = fittedToSubtitle; // F-M928
        RejectedReasons = rejectedReasons ?? new Dictionary<string, int>(); // F-M939
    }

    /// <summary>Gets subtitles uploaded by this run.</summary>
    public long Uploaded { get; }

    /// <summary>Gets subtitles downloaded by this run.</summary>
    public long Downloaded { get; }

    /// <summary>Gets the F-M286 download candidates fetched and then thrown away.</summary>
    public long RejectedDownload { get; }

    /// <summary>Gets the F-M286 upload candidates discarded from the upload.</summary>
    public long RejectedUpload { get; }

    /// <summary>Gets the F-M308 downloaded subtitles fitted to their audio track.</summary>
    public long FittedToAudio { get; }

    /// <summary>Gets the F-M928 downloaded subtitles fitted against the embedded subtitle track.</summary>
    public long FittedToSubtitle { get; }

    /// <summary>
    /// F-M939: die Gründe der verworfenen Kandidaten dieses Laufs (Grund → Zahl). Leer, wenn nichts
    /// verworfen wurde oder der Lauf trocken war.
    /// </summary>
    public IReadOnlyDictionary<string, int> RejectedReasons { get; }

    /// <summary>Gets the F-M311 media files whose language codes were written into their container.</summary>
    public long LanguageCodesAllocated { get; }

    /// <summary>Gets the F-M313 loose subtitle files renamed so their name carries the language.</summary>
    public long LooseSubtitlesRenamed { get; }

    /// <summary>Gets the F-M455 broken subtitles this run reported to SubDL and the portal accepted.</summary>
    public long BrokenReported { get; }

    /// <summary>
    /// F-M759: season packs uploaded by this run — one accepted container is one pack, and its members
    /// are counted nowhere else.
    /// </summary>
    public long SeasonPacksUploaded { get; }

    /// <summary>
    /// F-M759: season packs downloaded by this run — one fetched archive is one pack; further episodes
    /// from the same archive count neither as a pack nor as a subtitle.
    /// </summary>
    public long SeasonPacksDownloaded { get; }

    /// <summary>Gets F-M980: subtitles contained in the saved single files of this run.</summary>
    public long DownloadedSubs { get; }

    /// <summary>Gets F-M980: subtitles contained in the saved season archives of this run.</summary>
    public long SeasonPackSubs { get; }

    /// <summary>Gets the subtitles inside the season packs uploaded by this run (F-M985).</summary>
    public long SeasonPackSubsUploaded { get; }

    /// <summary>Gets die Untertitel in den einzelnen Abgaben (F-M999).</summary>
    public long UploadedSubs { get; }

    /// <summary>Gets a value indicating whether this delta leaves the statistics row untouched.</summary>
    public bool IsEmpty
        => Uploaded == 0 && Downloaded == 0
           && RejectedDownload == 0 && RejectedUpload == 0 && FittedToAudio == 0 && FittedToSubtitle == 0
           && LanguageCodesAllocated == 0 && LooseSubtitlesRenamed == 0 && BrokenReported == 0
           && SeasonPacksUploaded == 0 && SeasonPacksDownloaded == 0
           && DownloadedSubs == 0 && SeasonPackSubs == 0;

    /// <summary>
    /// F-M247: builds the delta for one direction run, discarding everything a dry run produced.
    /// <para>
    /// At most one of the two summaries is non-null for a given run, so each is judged on its own
    /// flag: a dry upload must not zero a real download's numbers, and the other way round.
    /// </para>
    /// </summary>
    /// <param name="upload">The upload summary, or null when this run was a download.</param>
    /// <param name="download">The download summary, or null when this run was an upload.</param>
    /// <param name="languageCodesAllocated">F-M311: codes the SEEDER wrote for this run. Not part of
    /// either summary — the seeder runs before both directions — so it arrives on its own and is
    /// passed through untouched. Zero already when a dry run or the switch stood the write down, so
    /// no dry-run filter is needed here: the count cannot exist in a run that wrote nothing.</param>
    /// <returns>The counters to add to the statistics row.</returns>
    public static StatusCounterDelta From(RunSummary? upload, DownloadRunSummary? download, long languageCodesAllocated = 0, long looseSubtitlesRenamed = 0)
    {
        bool uploadDry = upload?.IsDryRun == true;
        bool downloadDry = download?.IsDryRun == true;

        return new StatusCounterDelta(
            uploaded: uploadDry ? 0 : upload?.Uploaded ?? 0,
            // F-M958 (Betreiber-Anweisung 10.12.2026: „Ein download ist etwas das runtergeladen wurde
            // und weiterverarbeitet wird … Hier gezählt als pack und als einzelsub", Auswahl: „Alles"):
            // ein Download ist der Abruf. Also zählen abgelegte Einzelsubs, die ohne Signifikanz
            // abgelegten und die nach der Verarbeitung verworfenen zusammen — Packs getrennt, denn ein
            // Archiv ist ein Download und nicht zwanzig.
            // F-M987: dieselbe Zahl, die der laufende Lauf zeigt — eine Quelle fuer beide Anzeigen.
            downloaded: downloadDry ? 0 : download?.StatisticDownloaded ?? 0,
            // F-M958: die Zeile heißt „rejected after being fetched" — also nur, was wirklich kam.
            rejectedDownload: downloadDry ? 0 : download?.StatisticRejected ?? 0,
            // F-M595: die Statistik zaehlt nur die QA-Urteile, nicht jede verworfene Spur.
            rejectedUpload: uploadDry ? 0 : upload?.RejectedQaFail ?? 0,
            fittedToAudio: downloadDry ? 0 : download?.FittedToAudio ?? 0,
            fittedToSubtitle: downloadDry ? 0 : download?.FittedToSubtitle ?? 0, // F-M928
            languageCodesAllocated: languageCodesAllocated,
            looseSubtitlesRenamed: looseSubtitlesRenamed,
            brokenReported: downloadDry ? 0 : download?.Reported ?? 0,
            // F-M759: ein trockener Lauf liefert nichts, also zaehlt er auch keine Packs.
            seasonPacksUploaded: uploadDry ? 0 : upload?.SeasonPacksUploaded ?? 0,
            seasonPacksDownloaded: downloadDry ? 0 : download?.StatisticSeasonPacks ?? 0, // F-M987
            // F-M980: die files/subs-Zahlen. Ein trockener Lauf hat nichts abgelegt, also 0.
            downloadedSubs: downloadDry ? 0 : download?.DownloadedSubs ?? 0,
            seasonPackSubs: downloadDry ? 0 : download?.SeasonPackSubs ?? 0,
            seasonPackSubsUploaded: uploadDry ? 0 : upload?.SeasonPackSubsUploaded ?? 0, // F-M985
            uploadedSubs: uploadDry ? 0 : upload?.UploadedSubs ?? 0, // F-M999
            // F-M939: die Aufschlüsselung gehört zum Abruf; ein trockener Lauf trägt keine bei.
            rejectedReasons: downloadDry ? null : download?.RejectedByReason);
    }
}
