using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Data;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// F-M740 (operator order 24.11.2026: "Then please delete all plugin db entries of brothers S01"):
/// **remove one season completely from the store.**
/// <para>
/// Why this needs a path of its own: the store holds nothing simple for a season, but
/// a tangle. The file (<see cref="FileEntity"/>) is the anchor; its tracks and their accessories carry
/// the file identifier **inside their own key** (<c>#yyyyy#zzz</c>, F-M676) — the column <c>FileId</c>
/// does not exist, it would state the same thing twice. The marker matrix
/// (<see cref="UploadEntity"/>, <see cref="ReferenceEntity"/>) hangs on the file or track key, the
/// container membership (<see cref="PackTrackEntity"/>) on the container, container and season verdict on
/// the key <c>imdb|season|…</c>, the aired episode count likewise, the language refusals
/// (<see cref="SourceRefusalEntity"/>) on the media hash and the title exhaustion
/// (<see cref="TitleFailureEntity"/>) on the <c>source|title</c> key. Whoever empties only one table
/// leaves the rest behind — and the next run keeps behaving as if the season were done.
/// </para>
/// <para>
/// The order is that of the dependencies: markers and accessories, then tracks, then the files.
/// <c>dryRun</c> only counts and deletes nothing — the numbers are named beforehand so that deleting is no
/// surprise. The caller takes a backup of the store file.
/// </para>
/// </summary>
public static class SeasonPurge
{
    private static readonly object Gate = new();

    private static ScribeSqliteContext? _db;

    /// <summary>
    /// Attaches the store. Called once when the plugin builds its data context.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    public static void Attach(ScribeSqliteContext? db)
    {
        lock (Gate)
        {
            _db = db;
        }
    }

    /// <summary>
    /// Removes every stored row that belongs to one season of one series, or only counts them.
    /// </summary>
    /// <param name="imdbId">Series IMDb id, e.g. <c>tt6773088</c>.</param>
    /// <param name="season">Season number.</param>
    /// <param name="dryRun">True counts only and deletes nothing.</param>
    /// <returns>Per-table counts and whether the delete actually ran (false when no store is attached).</returns>
    public static (Dictionary<string, int> Counts, bool Done) Purge(string imdbId, int season, bool dryRun)
    {
        var zahlen = new Dictionary<string, int>(StringComparer.Ordinal);
        ScribeSqliteContext? db = _db;
        if (db == null || string.IsNullOrWhiteSpace(imdbId) || season <= 0)
        {
            return (zahlen, false);
        }

        string id = imdbId.Trim().ToLowerInvariant();

        lock (Gate)
        {
            // ---- the anchor: the files of the season ------------------------------------------
            var dateien = db.FileRows.Where(f => f.ImdbId == id && f.Season == season).ToList();
            var dateiIds = dateien.Select(f => f.FileId).ToList();

            // ---- tracks and accessories carry the file identifier in their own key ----------
            var spuren = new List<TrackEntity>();
            var beiwerk = new List<SidecarEntity>();
            foreach (string dateiId in dateiIds)
            {
                string praefix = dateiId;
                spuren.AddRange(db.TrackRows.Where(t => t.TrackId.StartsWith(praefix)).ToList());
                beiwerk.AddRange(db.SidecarRows.Where(s => s.TrackId.StartsWith(praefix)).ToList());
            }

            var spurIds = spuren.Select(t => t.TrackId).ToList();

            // ---- the marker matrix hangs on the file OR track key --------------------------
            var hochgeladen = db.UploadRows
                .Where(u => dateiIds.Contains(u.SubjectId) || spurIds.Contains(u.SubjectId))
                .ToList();
            var verweise = db.ReferenceRows
                .Where(r => dateiIds.Contains(r.SubjectId) || spurIds.Contains(r.SubjectId))
                .ToList();

            // ---- season level: containers, membership, verdict ----------------------------
            var packs = db.PackRows.Where(p => p.ImdbId == id && p.Season == season).ToList();
            var packIds = packs.Select(p => p.PackId).ToList();
            // F-M1012: READING a set is also an operation on the context and belongs under the gate.
            List<PackTrackEntity> mitglieder;
            lock (db.Gate)
            {
                mitglieder = db.Set<PackTrackEntity>().Where(m => packIds.Contains(m.PackId)).ToList();
            }
            string urteilPraeferenz = id + "|" + season.ToString(CultureInfo.InvariantCulture) + "|";
            var urteile = db.PackSeasonRows.Where(r => r.Id.StartsWith(urteilPraeferenz)).ToList();

            // F-M1175: the season census of the files goes with the season — it speaks about the
            // files of exactly this season and nothing else.
            string steckbriefPraeferenz = Registry.SeasonCensusStore.KeyPrefix
                + id.Trim().ToLowerInvariant()
                + "|" + season.ToString(CultureInfo.InvariantCulture) + "|";
            var steckbrief = db.SeasonCensusRows.Where(r => r.Id.StartsWith(steckbriefPraeferenz)).ToList();

            // ---- the aired episode count -------------------------------------------------
            string ausgestrahltId = AiredSeasonStore.KeyOf(id, season);
            var ausgestrahlt = db.AiredSeasonRows.Where(r => r.Id == ausgestrahltId).ToList();

            // ---- refusals hang on the media hash, not on the season --------------------------
            var hashes = dateien.Where(f => !string.IsNullOrWhiteSpace(f.OsHash))
                .Select(f => f.OsHash!.Trim().ToLowerInvariant())
                .Concat(spuren.Where(t => !string.IsNullOrWhiteSpace(t.MediaHash))
                    .Select(t => t.MediaHash.Trim().ToLowerInvariant()))
                .Where(h => h.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var absagen = new List<SourceRefusalEntity>();
            foreach (string hash in hashes)
            {
                string praefix = hash + "|";
                absagen.AddRange(db.SourceRefusalRows.Where(r => r.Id.StartsWith(praefix)).ToList());
            }

            absagen = absagen.GroupBy(r => r.Id, StringComparer.Ordinal).Select(g => g.First()).ToList();

            // ---- title exhaustion: source|title ---------------------------------------------
            string titelSchluss = "|" + id;
            var titelFehler = db.TitleFailureRows.Where(r => r.Id.EndsWith(titelSchluss)).ToList();

            zahlen["files"] = dateien.Count;
            zahlen["tracks"] = spuren.Count;
            zahlen["sidecars"] = beiwerk.Count;
            zahlen["uploads"] = hochgeladen.Count;
            zahlen["references"] = verweise.Count;
            zahlen["packs"] = packs.Count;
            zahlen["pack members"] = mitglieder.Count;
            zahlen["season verdicts"] = urteile.Count;
            zahlen["aired counts"] = ausgestrahlt.Count;
            zahlen["source refusals"] = absagen.Count;
            zahlen["title failures"] = titelFehler.Count;
            zahlen["census"] = steckbrief.Count;

            if (dryRun)
            {
                return (zahlen, false);
            }

            try
            {
                db.UploadRows.RemoveRange(hochgeladen);
                db.ReferenceRows.RemoveRange(verweise);
                db.SidecarRows.RemoveRange(beiwerk);
                db.TrackRows.RemoveRange(spuren);
                db.Set<PackTrackEntity>().RemoveRange(mitglieder);
                db.PackRows.RemoveRange(packs);
                db.PackSeasonRows.RemoveRange(urteile);
                db.AiredSeasonRows.RemoveRange(ausgestrahlt);
                db.SourceRefusalRows.RemoveRange(absagen);
                db.TitleFailureRows.RemoveRange(titelFehler);
                db.SeasonCensusRows.RemoveRange(steckbrief);
                db.FileRows.RemoveRange(dateien);
                db.SaveChanges();
                return (zahlen, true);
            }
            catch (DbUpdateException)
            {
                return (zahlen, false);
            }
        }
    }
}
