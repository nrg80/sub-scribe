using System;
using System.Globalization;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// UP-33 (operator request 06.12.2026, verbatim: "I want the upload and download run in jellyfin, the
/// bar, run the correct percentage. Ie current seeding in upload and download as a ratio of the total
/// queue"): the progress of a run, measured against the WHOLE queue of the direction.
/// <para>
/// Until here the pipelines reported their progress against `items.Count` — the amount this run
/// still touches after all filters — and the dispatcher passed it on to a <c>Progress&lt;double&gt;</c>
/// without a receiver. The progress bars in Jellyfin's task list therefore stayed put, and
/// nobody could see how far the queue was (measured 06.12.2026 on prod: 1520 points in
/// the queue, bar without a value).
/// </para>
/// <para>
/// The counter is deliberately NOT an event but a state: the waiting task call and the GUI
/// read it, the run writes it. A subscriber that arrives late misses nothing.
/// </para>
/// </summary>
public static class LiveRunProgress
{
    private static readonly object Gate = new();

    private static readonly LiveRun Download = new();
    private static readonly LiveRun Upload = new();

    /// <summary>Starts a run against a queue of this size.</summary>
    /// <param name="upload">True for upload, false for download.</param>
    /// <param name="total">The number of points in the queue.</param>
    public static void Begin(bool upload, int total)
    {
        var slot = Slot(upload);
        lock (Gate)
        {
            slot.Running = total > 0;
            slot.Total = Math.Max(total, 0);
            // UP-33: the queue's denominator stays fixed, even when a lookahead phase
            // (season packs) temporarily counts against its own amount.
            slot.QueueTotal = Math.Max(total, 0);
            slot.Done = 0;
            slot.Phase = "seeding";
            slot.StartedUtc = DateTime.UtcNow;
            slot.UpdatedUtc = slot.StartedUtc;
            slot.Downloaded = 0;
            slot.Uploaded = 0;
            slot.RejectedDownload = 0;
            slot.RejectedUpload = 0;
            slot.SeasonPacksUploaded = 0;
            slot.SeasonPacksDownloaded = 0;
            slot.DownloadedSubs = 0; // SR-34
            slot.SeasonPackSubs = 0; // SR-34
            slot.SeasonPackSubsUploaded = 0; // LG-05
            slot.UploadedSubs = 0; //
            slot.FittedToAudio = 0;
            slot.FittedToSubtitle = 0;
            slot.IdsCorrected = 0; // TM-27
        }
    }

    /// <summary>Sets the phase of a running run (free-choice short text).</summary>
    /// <param name="upload">True for upload, false for download.</param>
    /// <param name="phase">For example "seeding", "download", "upload", "auto-sync".</param>
    public static void SetPhase(bool upload, string phase)
    {
        var slot = Slot(upload);
        lock (Gate)
        {
            slot.Phase = phase;
            slot.UpdatedUtc = DateTime.UtcNow;
        }
    }

    /// <summary>Reports one worked-off point of the queue.</summary>
    /// <param name="upload">True for upload, false for download.</param>
    /// <param name="done">The position after this point (1-based).</param>
    public static void SetDone(bool upload, int done)
    {
        var slot = Slot(upload);
        lock (Gate)
        {
            slot.Done = Math.Max(0, done);
            slot.UpdatedUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// UP-33: the counter value of THIS run, so statistics do not jump only after the run.
    /// Negative values are clamped to zero; a run can only add.
    /// </summary>
    /// <param name="upload">True for upload, false for download.</param>
    /// <param name="done">The point just processed.</param>
    /// <param name="downloaded">What this run has stored so far.</param>
    /// <param name="uploaded">What this run has uploaded so far.</param>
    /// <param name="rejectedDownload">Rejected candidates in the download.</param>
    /// <param name="rejectedUpload">Rejected candidates in the upload.</param>
    /// <param name="seasonPacksDownloaded">Packs in the download.</param>
    /// <param name="seasonPacksUploaded">Packs in the upload.</param>
    /// <param name="fittedToAudio">Fits to the audio.</param>
    /// <param name="total">
    /// UP-33: the denominator the <paramref name="done"/> counts against in THIS phase — the lookahead of the
    /// season packs reports its pairs, the single-item loop the queue. Without an argument
    /// the most recently set denominator stays.
    /// </param>
    public static void Sync(
        bool upload,
        int done,
        long downloaded = 0,
        long uploaded = 0,
        long rejectedDownload = 0,
        long rejectedUpload = 0,
        long seasonPacksDownloaded = 0,
        long seasonPacksUploaded = 0,
        long downloadedSubs = 0,
        long seasonPackSubs = 0,
        long seasonPackSubsUploaded = 0,
        long uploadedSubs = 0,
        long fittedToAudio = 0,
        int? total = null,
        long fittedToSubtitle = 0,
        long idsCorrected = 0)
    {
        var slot = Slot(upload);
        lock (Gate)
        {
            if (total.HasValue)
            {
                slot.Total = Math.Max(0, total.Value);
            }

            slot.Done = Math.Max(0, done);
            slot.Downloaded = Math.Max(0, downloaded);
            slot.Uploaded = Math.Max(0, uploaded);
            slot.RejectedDownload = Math.Max(0, rejectedDownload);
            slot.RejectedUpload = Math.Max(0, rejectedUpload);
            slot.SeasonPacksDownloaded = Math.Max(0, seasonPacksDownloaded);
            slot.DownloadedSubs = Math.Max(0, downloadedSubs); // SR-34
            slot.SeasonPackSubs = Math.Max(0, seasonPackSubs); // SR-34
            slot.SeasonPackSubsUploaded = Math.Max(0, seasonPackSubsUploaded); // LG-05
            slot.UploadedSubs = Math.Max(0, uploadedSubs); //
            slot.SeasonPacksUploaded = Math.Max(0, seasonPacksUploaded);
            slot.FittedToAudio = Math.Max(0, fittedToAudio);
            slot.FittedToSubtitle = Math.Max(0, fittedToSubtitle); // UP-51
            slot.IdsCorrected = Math.Max(0, idsCorrected); // TM-27
            slot.UpdatedUtc = DateTime.UtcNow;
        }
    }

    /// <summary>Ends the run of this direction; the counter stays for statistics.</summary>
    /// <param name="upload">True for upload, false for download.</param>
    public static void End(bool upload)
    {
        var slot = Slot(upload);
        lock (Gate)
        {
            slot.Running = false;
            slot.Phase = "idle";
            slot.UpdatedUtc = DateTime.UtcNow;
        }
    }

    /// <summary>Reads the state of one direction.</summary>
    /// <param name="upload">True for upload, false for download.</param>
    /// <returns>An immutable copy of the state.</returns>
    public static LiveRunSnapshot Get(bool upload)
    {
        var slot = Slot(upload);
        lock (Gate)
        {
            return new LiveRunSnapshot
            {
                Running = slot.Running,
                Total = slot.Total,
                QueueTotal = slot.QueueTotal,
                Done = slot.Done,
                Phase = slot.Phase,
                StartedUtc = slot.StartedUtc,
                UpdatedUtc = slot.UpdatedUtc,
                Downloaded = slot.Downloaded,
                Uploaded = slot.Uploaded,
                RejectedDownload = slot.RejectedDownload,
                RejectedUpload = slot.RejectedUpload,
                SeasonPacksDownloaded = slot.SeasonPacksDownloaded,
                DownloadedSubs = slot.DownloadedSubs, // SR-34
                SeasonPackSubs = slot.SeasonPackSubs, // SR-34
            SeasonPackSubsUploaded = slot.SeasonPackSubsUploaded, // LG-05
                // CF-17:  wired the field in the slot and in the statistics, but forgot it here
                // in the snapshot — the page added a live "0" to the upload line, while during the
                // run it showed "2/0" there. Every field of the snapshot must come from the slot.
                UploadedSubs = slot.UploadedSubs,
                SeasonPacksUploaded = slot.SeasonPacksUploaded,
                FittedToAudio = slot.FittedToAudio,
                FittedToSubtitle = slot.FittedToSubtitle, // UP-51
                IdsCorrected = slot.IdsCorrected // TM-27
            };
        }
    }

    private static LiveRun Slot(bool upload) => upload ? Upload : Download;

    private sealed class LiveRun
    {
        public bool Running;
        public int Total;
        public int QueueTotal;
        public int Done;
        public string Phase = "idle";
        public DateTime StartedUtc = DateTime.MinValue;
        public DateTime UpdatedUtc = DateTime.MinValue;
        public long Downloaded;
        public long Uploaded;
        public long RejectedDownload;
        public long RejectedUpload;
        public long SeasonPacksDownloaded;
        public long DownloadedSubs;
        public long SeasonPackSubs;

        /// <summary>LG-05: the subtitles in the uploaded containers.</summary>
        public long SeasonPackSubsUploaded;

        /// <summary>: the subtitles in the individual uploads.</summary>
        public long UploadedSubs;
        public long SeasonPacksUploaded;
        public long FittedToAudio;
        public long FittedToSubtitle;
        public long IdsCorrected; // TM-27
    }
}

/// <summary>UP-33: a snapshot of the run of one direction.</summary>
public sealed class LiveRunSnapshot
{
    /// <summary>True while the run is working.</summary>
    public bool Running { get; init; }

    /// <summary>The number of points in this run's queue.</summary>
    public int Total { get; init; }

    /// <summary>
    /// UP-33: the size of this run's queue — fixed, even when <see cref="Total"/> in a
    /// lookahead phase (season packs) counts against its own amount.
    /// </summary>
    public int QueueTotal { get; init; }

    /// <summary>The number of points worked off so far.</summary>
    public int Done { get; init; }

    /// <summary>The phase as a short word ("seeding", "download", "upload", …).</summary>
    public string Phase { get; init; } = "idle";

    /// <summary>Start of the run (UTC).</summary>
    public DateTime StartedUtc { get; init; }

    /// <summary>Last report of the run (UTC).</summary>
    public DateTime UpdatedUtc { get; init; }

    /// <summary>UP-33: what this run has stored so far.</summary>
    public long Downloaded { get; init; }

    /// <summary>UP-33: what this run has uploaded so far.</summary>
    public long Uploaded { get; init; }

    /// <summary>UP-33: rejected candidates in the download.</summary>
    public long RejectedDownload { get; init; }

    /// <summary>UP-33: rejected candidates in the upload.</summary>
    public long RejectedUpload { get; init; }

    /// <summary>UP-33: packs in the download.</summary>
    public long SeasonPacksDownloaded { get; init; }

    /// <summary>Gets SR-34: subtitles in the single files stored by this run.</summary>
    public long DownloadedSubs { get; init; }

    /// <summary>Gets SR-34: subtitles in the season packs stored by this run.</summary>
    public long SeasonPackSubs { get; init; }

    /// <summary>Gets LG-05: subtitles in the season packs uploaded by this run.</summary>
    public long SeasonPackSubsUploaded { get; init; }

    /// <summary>: the subtitles in the individual uploads.</summary>
    public long UploadedSubs { get; init; }

    /// <summary>UP-33: packs in the upload.</summary>
    public long SeasonPacksUploaded { get; init; }

    /// <summary>UP-33: fits to the audio.</summary>
    public long FittedToAudio { get; init; }

    /// <summary>UP-51: how many subtitles of this run were aligned to the embedded text track.</summary>
    public long FittedToSubtitle { get; init; }

    /// <summary>TM-27: how many library items had their IMDb/TMDb ids corrected during this run.</summary>
    public long IdsCorrected { get; init; }

    /// <summary>The share of completed points in the queue, 0 to 100.</summary>
    public double Percent => Total <= 0 ? 0d : Math.Min(100d, Math.Round(Done * 100d / Total, 1));

    /// <summary>The state as a short line, as Jellyfin's task list shows it.</summary>
    /// <returns>For example "412 of 1520 (27.1 %)".</returns>
    public string Text()
    {
        if (Total <= 0)
        {
            return Running ? "0 of 0" : string.Empty;
        }

        return string.Format(CultureInfo.InvariantCulture, "{0} of {1} ({2:0.0} %)", Done, Total, Percent);
    }
}
