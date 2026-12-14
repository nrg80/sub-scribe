using System;
using System.Globalization;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// F-M919 (Betreiber-Auftrag 06.12.2026, wörtlich: „I want the upload and download run in jellyfin, the
/// bar, run the correct percentage. Ie current seeding in upload and download as a ratio of the total
/// queue"): der Fortschritt eines Laufs, gemessen an der GANZEN Warteschlange der Richtung.
/// <para>
/// Bis hierher meldeten die Pipelines ihren Fortschritt gegen `items.Count` — die Menge, die dieser Lauf
/// nach allen Filtern noch anfasst — und der Verteiler reichte ihn an ein <c>Progress&lt;double&gt;</c>
/// ohne Empfänger weiter. Die Fortschrittsbalken in Jellyfins Aufgabenliste blieben deshalb stehen, und
/// niemand konnte sehen, wie weit die Warteschlange ist (gemessen 06.12.2026 auf prod: 1520 Punkte in
/// der Warteschlange, Balken ohne Wert).
/// </para>
/// <para>
/// Der Zähler ist bewusst KEIN Ereignis, sondern ein Zustand: der wartende Aufgaben-Aufruf und die GUI
/// lesen ihn, der Lauf schreibt ihn. Ein Abonnent, der zu spät kommt, verpasst nichts.
/// </para>
/// </summary>
public static class LiveRunProgress
{
    private static readonly object Gate = new();

    private static readonly LiveRun Download = new();
    private static readonly LiveRun Upload = new();

    /// <summary>Beginnt einen Lauf gegen eine Warteschlange dieser Größe.</summary>
    /// <param name="upload">True für die Abgabe, false für den Abruf.</param>
    /// <param name="total">Die Zahl der Punkte in der Warteschlange.</param>
    public static void Begin(bool upload, int total)
    {
        var slot = Slot(upload);
        lock (Gate)
        {
            slot.Running = total > 0;
            slot.Total = Math.Max(total, 0);
            // F-M922: der Nenner der Warteschlange bleibt fest, auch wenn eine Vorlaufphase
            // (Staffel-Packs) zeitweise gegen ihre eigene Menge zählt.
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
            slot.DownloadedSubs = 0; // F-M980
            slot.SeasonPackSubs = 0; // F-M980
            slot.SeasonPackSubsUploaded = 0; // F-M985
            slot.UploadedSubs = 0; // F-M999
            slot.FittedToAudio = 0;
        }
    }

    /// <summary>Setzt die Phase eines laufenden Laufs (frei wählbarer kurzer Text).</summary>
    /// <param name="upload">True für die Abgabe, false für den Abruf.</param>
    /// <param name="phase">Zum Beispiel "seeding", "download", "upload", "auto-sync".</param>
    public static void SetPhase(bool upload, string phase)
    {
        var slot = Slot(upload);
        lock (Gate)
        {
            slot.Phase = phase;
            slot.UpdatedUtc = DateTime.UtcNow;
        }
    }

    /// <summary>Meldet einen abgearbeiteten Punkt der Warteschlange.</summary>
    /// <param name="upload">True für die Abgabe, false für den Abruf.</param>
    /// <param name="done">Der Stand nach diesem Punkt (1-basiert).</param>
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
    /// F-M920: der Zählerstand DIESES Laufs, damit die Statistik nicht erst nach dem Lauf springt.
    /// Negative Werte werden auf null gezogen; ein Lauf kann nur zulegen.
    /// </summary>
    /// <param name="upload">True für die Abgabe, false für den Abruf.</param>
    /// <param name="done">Der gerade verarbeitete Punkt.</param>
    /// <param name="downloaded">Was dieser Lauf bis hierher abgelegt hat.</param>
    /// <param name="uploaded">Was dieser Lauf bis hierher abgegeben hat.</param>
    /// <param name="rejectedDownload">Verworfene Kandidaten im Abruf.</param>
    /// <param name="rejectedUpload">Verworfene Kandidaten in der Abgabe.</param>
    /// <param name="seasonPacksDownloaded">Pakete im Abruf.</param>
    /// <param name="seasonPacksUploaded">Pakete in der Abgabe.</param>
    /// <param name="fittedToAudio">Ausrichtungen auf den Ton.</param>
    /// <param name="total">
    /// F-M922: der Nenner, gegen den <paramref name="done"/> in DIESER Phase zählt — der Vorlauf der
    /// Staffel-Packs meldet seine Paare, die Einzelposten-Schleife die Warteschlange. Ohne Angabe
    /// bleibt der zuletzt gesetzte Nenner stehen.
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
        long fittedToSubtitle = 0)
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
            slot.DownloadedSubs = Math.Max(0, downloadedSubs); // F-M980
            slot.SeasonPackSubs = Math.Max(0, seasonPackSubs); // F-M980
            slot.SeasonPackSubsUploaded = Math.Max(0, seasonPackSubsUploaded); // F-M985
            slot.UploadedSubs = Math.Max(0, uploadedSubs); // F-M999
            slot.SeasonPacksUploaded = Math.Max(0, seasonPacksUploaded);
            slot.FittedToAudio = Math.Max(0, fittedToAudio);
            slot.FittedToSubtitle = Math.Max(0, fittedToSubtitle); // F-M928
            slot.UpdatedUtc = DateTime.UtcNow;
        }
    }

    /// <summary>Beendet den Lauf dieser Richtung; der Zähler bleibt für die Statistik stehen.</summary>
    /// <param name="upload">True für die Abgabe, false für den Abruf.</param>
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

    /// <summary>Liest den Stand einer Richtung.</summary>
    /// <param name="upload">True für die Abgabe, false für den Abruf.</param>
    /// <returns>Eine unveränderliche Kopie des Stands.</returns>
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
                DownloadedSubs = slot.DownloadedSubs, // F-M980
                SeasonPackSubs = slot.SeasonPackSubs, // F-M980
            SeasonPackSubsUploaded = slot.SeasonPackSubsUploaded, // F-M985
                // F-M1005: F-M999 hat das Feld am Platz und in der Statistik verdrahtet, aber hier im
                // Schnappschuss vergessen — die Seite addierte live "0" zur Abgabe-Zeile, waehrend des
                // Laufs stand dort "2/0". Jedes Feld des Schnappschusses muss aus dem Platz kommen.
                UploadedSubs = slot.UploadedSubs,
                SeasonPacksUploaded = slot.SeasonPacksUploaded,
                FittedToAudio = slot.FittedToAudio,
                FittedToSubtitle = slot.FittedToSubtitle // F-M928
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

        /// <summary>F-M985: die Untertitel in den hochgeladenen Behältern.</summary>
        public long SeasonPackSubsUploaded;

        /// <summary>F-M999: die Untertitel in den einzelnen Abgaben.</summary>
        public long UploadedSubs;
        public long SeasonPacksUploaded;
        public long FittedToAudio;
        public long FittedToSubtitle;
    }
}

/// <summary>F-M919: eine Momentaufnahme des Laufs einer Richtung.</summary>
public sealed class LiveRunSnapshot
{
    /// <summary>True, solange der Lauf arbeitet.</summary>
    public bool Running { get; init; }

    /// <summary>Die Zahl der Punkte in der Warteschlange dieses Laufs.</summary>
    public int Total { get; init; }

    /// <summary>
    /// F-M922: die Größe der Warteschlange dieses Laufs — fest, auch wenn <see cref="Total"/> in einer
    /// Vorlaufphase (Staffel-Packs) gegen deren eigene Menge zählt.
    /// </summary>
    public int QueueTotal { get; init; }

    /// <summary>Die Zahl der bis hierher abgearbeiteten Punkte.</summary>
    public int Done { get; init; }

    /// <summary>Die Phase als kurzes Wort ("seeding", "download", "upload", …).</summary>
    public string Phase { get; init; } = "idle";

    /// <summary>Beginn des Laufs (UTC).</summary>
    public DateTime StartedUtc { get; init; }

    /// <summary>Letzte Meldung des Laufs (UTC).</summary>
    public DateTime UpdatedUtc { get; init; }

    /// <summary>F-M920: was dieser Lauf bis hierher abgelegt hat.</summary>
    public long Downloaded { get; init; }

    /// <summary>F-M920: was dieser Lauf bis hierher abgegeben hat.</summary>
    public long Uploaded { get; init; }

    /// <summary>F-M920: verworfene Kandidaten im Abruf.</summary>
    public long RejectedDownload { get; init; }

    /// <summary>F-M920: verworfene Kandidaten in der Abgabe.</summary>
    public long RejectedUpload { get; init; }

    /// <summary>F-M920: Pakete im Abruf.</summary>
    public long SeasonPacksDownloaded { get; init; }

    /// <summary>Gets F-M980: Untertitel in den abgelegten Einzeldateien dieses Laufs.</summary>
    public long DownloadedSubs { get; init; }

    /// <summary>Gets F-M980: Untertitel in den abgelegten Staffelpacks dieses Laufs.</summary>
    public long SeasonPackSubs { get; init; }

    /// <summary>Gets F-M985: Untertitel in den abgegebenen Staffelpacks dieses Laufs.</summary>
    public long SeasonPackSubsUploaded { get; init; }

    /// <summary>F-M999: die Untertitel in den einzelnen Abgaben.</summary>
    public long UploadedSubs { get; init; }

    /// <summary>F-M920: Pakete in der Abgabe.</summary>
    public long SeasonPacksUploaded { get; init; }

    /// <summary>F-M920: Ausrichtungen auf den Ton.</summary>
    public long FittedToAudio { get; init; }

    /// <summary>F-M928: wie viele Untertitel dieses Laufs gegen die eingebettete Textspur ausgerichtet wurden.</summary>
    public long FittedToSubtitle { get; init; }

    /// <summary>Der Anteil der erledigten Punkte an der Warteschlange, 0 bis 100.</summary>
    public double Percent => Total <= 0 ? 0d : Math.Min(100d, Math.Round(Done * 100d / Total, 1));

    /// <summary>Der Stand als kurze Zeile, wie ihn Jellyfins Aufgabenliste zeigt.</summary>
    /// <returns>Zum Beispiel "412 of 1520 (27.1 %)".</returns>
    public string Text()
    {
        if (Total <= 0)
        {
            return Running ? "0 of 0" : string.Empty;
        }

        return string.Format(CultureInfo.InvariantCulture, "{0} of {1} ({2:0.0} %)", Done, Total, Percent);
    }
}
