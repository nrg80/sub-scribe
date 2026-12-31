using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Data;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// TM-19 (operator approval 18.11.2026: "Ok", after the question "Yes but do we not also create
/// at tvst?"): the **no of a source** is remembered together with the signature of the track, so that the same track is not
/// asked again in every run.
/// <para>
/// Cause: TM-18 closed only the case "created, identifier not readable". Every other state of an
/// address — for tvsubtitles <c>would-create</c>, <c>create-already-tried</c>, <c>refused</c>,
/// <c>unclear</c>, <c>no-title</c>, <c>no-year</c>, for moviesubtitles the corresponding movie states —
/// still ended as a SKIP without a mark. That left the pair open, the file returned in every run,
/// was extracted every time and ended with 0 uploads (measured on "The End Of Oak Street":
/// 209 open rows, 176 SKIPs, 0 uploads, ~20 s per run).
/// </para>
/// <para>
/// Only a **substantive** no is remembered (<see cref="ShouldRemember"/>): "the source does not know the movie",
/// "the site rejected the show", "no TMDb entry". A temporary no — rate
/// limit, timeout, HTTP 5xx, abort of the run — is NOT remembered, that has to be
/// asked again in the next run.
/// </para>
/// <para>
/// Key: <c>mediaHash|subPos|langTag|source</c>. Signature: the content hash of the subtitle. A
/// new text (different file, corrected version) carries a different signature, then the question is asked again;
/// likewise for a newly ripped medium, because then the <c>mediaHash</c> is a different one.
/// </para>
/// </summary>
public static class SourceRefusalStore
{
    private static readonly object Gate = new();

    private static ScribeSqliteContext? _db;

    /// <summary>UP-49: all refusals of a scan, read once — grouped by <c>hash|pos|</c>.</summary>
    private static Dictionary<string, List<SourceRefusalEntity>>? _scanRows;

    /// <summary>
    /// UP-40: file-wide refusals, once per scan — grouped by <c>hash|source|</c>. Every remembered
    /// substantive refusal closes the whole file for this source; the reason does not matter.
    /// Pauses (<see cref="TitleFailureStore"/>, NoVerdict, accepted-without-id-ladder) are not
    /// refusals and never land in this table (see <see cref="ShouldRemember"/>).
    /// </summary>
    private static Dictionary<string, List<SourceRefusalEntity>>? _fileLevelRows;

    /// <summary>
    /// UP-49 (27.12.2026): reads the refusal table ONCE per scan.
    /// <para>
    /// Reason: <see cref="RefusedAtPosition"/> used to ask per track and source with
    /// <c>StartsWith</c> AND <c>EndsWith</c> against the table — measured on 26.12.2026 the source check
    /// in the upload scan cost 110 s for 1,881 files, and the mark index alone (UP-49)
    /// brought nothing of it. A prefix scan per question is the most expensive way to find a row.
    /// </para>
    /// </summary>
    /// <param name="db">The plugin's database context.</param>
    /// <returns>How many refusals were loaded.</returns>
    public static int BeginScanRefusals(ScribeSqliteContext? db)
    {
        EndScanRefusals();
        if (db == null)
        {
            return 0;
        }

        var rows = db.SourceRefusalRows.AsNoTracking().ToList();
        var store = new Dictionary<string, List<SourceRefusalEntity>>(StringComparer.Ordinal);
        var fileStore = new Dictionary<string, List<SourceRefusalEntity>>(StringComparer.Ordinal);
        foreach (var r in rows)
        {
            var parts = r.Id.Split('|');
            if (parts.Length < 2)
            {
                continue;
            }

            string key = parts[0] + "|" + parts[1] + "|";
            if (!store.TryGetValue(key, out var list))
            {
                list = new List<SourceRefusalEntity>();
                store[key] = list;
            }

            list.Add(r);

            // UP-40: every remembered refusal of a source for this file closes the whole file
            // for this source. The reason is not distinguished.
            if (parts.Length >= 4)
            {
                string fileKey = parts[0] + "|" + parts[3] + "|";
                if (!fileStore.TryGetValue(fileKey, out var fileList))
                {
                    fileList = new List<SourceRefusalEntity>();
                    fileStore[fileKey] = fileList;
                }

                fileList.Add(r);
            }
        }

        _scanRows = store;
        _fileLevelRows = fileStore;
        return rows.Count;
    }

    /// <summary>UP-49: closes the scan-wide refusal index.</summary>
    public static void EndScanRefusals()
    {
        _scanRows = null;
        _fileLevelRows = null;
    }

    /// <summary>
    /// TM-18 (operator instruction 18.11.2026): the whitelist is GONE. Everything is remembered
    /// <see cref="UploadVerdict.Refused"/> — that is, every decision, no matter whether the site made it
    /// or one of our pre-checks. The earlier prefixes (`film-source-*`, `second-source-show-*`,
    /// "no TMDb entry") were only an approximation of the same statement: back then every new
    /// reason had to be entered by hand, and "season must be 1..22" slipped through — the season therefore cost
    /// four failed attempts including ffmpeg extraction in EVERY run (measured 18.11.2026, Grey's Anatomy S23).
    /// Only the disturbances remain excluded, and they are now recognisable from the verdict
    /// (<see cref="UploadVerdict.NoVerdict"/>), not from the wording.
    /// </summary>
    private static readonly string[] Unused_prefixes_removed_F_M609 =
    {
        "film-source-",
        "second-source-show-",
        "second-source-no-tmdb-id",
        "second-source-no-series-record",
        "second-source-title-closed",
    };

    /// <summary>
    /// Attaches the store. Called once when the plugin builds its data context; without it every source
    /// is asked again on every run, exactly as before.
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
    /// Answers whether a reason is a substantive refusal (worth remembering) or a transient one.
    /// </summary>
    /// <param name="reason">The reason a source gave.</param>
    /// <returns>True when the refusal should be remembered.</returns>
    public static bool ShouldRemember(string? reason, Api.UploadVerdict verdict)
    {
        // TM-18: the verdict decides, not the wording. A "no" without justification is always
        // still a no; a disturbance is never remembered, even if it sounds like a refusal.
        _ = reason;
        return verdict == Api.UploadVerdict.Refused;
    }

    /// <summary>
    /// Builds the key of one refusal.
    /// </summary>
    /// <param name="mediaHash">Hash of the media file.</param>
    /// <param name="subPos">Stream position of the track on an embedded subtitle, -1 for a loose file.</param>
    /// <param name="langTag">Language tag (with the HI marker, as the plugin writes it).</param>
    /// <param name="source">The source that said no.</param>
    /// <returns>The key.</returns>
    public static string KeyOf(string mediaHash, int subPos, string langTag, string source)
        => (mediaHash ?? string.Empty).Trim().ToLowerInvariant()
           + "|" + subPos.ToString(CultureInfo.InvariantCulture)
           + "|" + (langTag ?? string.Empty).Trim().ToLowerInvariant()
           + "|" + (source ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>
    /// Reads a remembered refusal, but only when it belongs to exactly this content.
    /// </summary>
    /// <param name="mediaHash">Hash of the media file.</param>
    /// <param name="subPos">Stream position, -1 for a loose file.</param>
    /// <param name="langTag">Language tag.</param>
    /// <param name="source">The source.</param>
    /// <param name="signature">Content hash of the subtitle right now.</param>
    /// <param name="reason">The remembered reason.</param>
    /// <returns>True when this exact content was already refused.</returns>
    public static bool StillRefused(
        string mediaHash, int subPos, string langTag, string source, string signature, out string reason)
    {
        reason = string.Empty;
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(mediaHash) || string.IsNullOrEmpty(signature))
        {
            return false;
        }

        string id = KeyOf(mediaHash, subPos, langTag, source);
        try
        {
            lock (Gate)
            {
                var row = db.SourceRefusalRows.AsNoTracking().FirstOrDefault(r => r.Id == id);
                if (row == null || !string.Equals(row.Signature, signature, StringComparison.Ordinal))
                {
                    return false;
                }

                reason = row.Reason ?? string.Empty;
                return true;
            }
        }
        catch (Exception)
        {
            // A store that does not answer must not stop sending — then the question is simply asked.
            return false;
        }
    }

    /// <summary>
    /// Remembers a refusal.
    /// </summary>
    /// <param name="mediaHash">Hash of the media file.</param>
    /// <param name="subPos">Stream position, -1 for a loose file.</param>
    /// <param name="langTag">Language tag.</param>
    /// <param name="source">The source that said no.</param>
    /// <param name="signature">Content hash of the subtitle.</param>
    /// <param name="reason">Why it said no.</param>
    public static void Put(
        string mediaHash, int subPos, string langTag, string source, string signature, string reason,
        Api.UploadVerdict verdict = Api.UploadVerdict.Refused)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(mediaHash) || string.IsNullOrEmpty(signature)
            || !ShouldRemember(reason, verdict))
        {
            return;
        }

        string id = KeyOf(mediaHash, subPos, langTag, source);
        try
        {
            lock (Gate)
            {
                var row = db.SourceRefusalRows.FirstOrDefault(r => r.Id == id);
                if (row == null)
                {
                    db.SourceRefusalRows.Add(new SourceRefusalEntity
                    {
                        Id = id,
                        Signature = signature,
                        Reason = Trunc(reason, 200),
                        Written = DateTime.UtcNow,
                    });
                }
                else
                {
                    row.Signature = signature;
                    row.Reason = Trunc(reason, 200);
                    row.Written = DateTime.UtcNow;
                }

                db.SaveChanges();
            }
        }
        catch (Exception)
        {
            // A no that was not saved costs only one question in the next run — never this run.
        }
    }

    /// <summary>
    /// Forgets a refusal — called when the source finally took the subtitle, so a later, changed file
    /// does not inherit an old judgement.
    /// </summary>
    /// <param name="mediaHash">Hash of the media file.</param>
    /// <param name="subPos">Stream position, -1 for a loose file.</param>
    /// <param name="langTag">Language tag.</param>
    /// <param name="source">The source that took it.</param>
    public static void Forget(string mediaHash, int subPos, string langTag, string source)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(mediaHash))
        {
            return;
        }

        string id = KeyOf(mediaHash, subPos, langTag, source);
        try
        {
            lock (Gate)
            {
                var row = db.SourceRefusalRows.FirstOrDefault(r => r.Id == id);
                if (row != null)
                {
                    db.SourceRefusalRows.Remove(row);
                    db.SaveChanges();
                }
            }
        }
        catch (Exception)
        {
            // Forgetting is hygiene, not a must.
        }
    }

    /// <summary>
    /// ST-40: does the remembered NO of this source stand on THIS TRACK? The question is asked via the position
    /// — the key is <c>mediaHash|subPos|langTag|source</c> — and not via the language tag:
    /// the store keeps ISO (ENG, UP-36), the refusal stands under the code of the source (EN), and
    /// both mean the same track, because the track IS the position (ST-19). Valid only for the same
    /// signature: a new text (different version) carries a different hash and is asked again.
    /// </summary>
    /// <param name="mediaHash">Hash of the media file.</param>
    /// <param name="subPos">Stream position, -1 for a loose file.</param>
    /// <param name="provider">The source in question.</param>
    /// <param name="signature">Content hash of the subtitle right now.</param>
    /// <param name="reason">The remembered reason.</param>
    /// <returns>True when this source already said no to exactly this content on this track.</returns>
    public static bool RefusedAtPosition(
        string? mediaHash,
        int subPos,
        Configuration.SubtitleProvider provider,
        string? signature,
        out string reason)
    {
        reason = string.Empty;
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(mediaHash) || string.IsNullOrEmpty(signature))
        {
            return false;
        }

        string prefix = (mediaHash ?? string.Empty).Trim().ToLowerInvariant()
                        + "|" + subPos.ToString(CultureInfo.InvariantCulture) + "|";
        string suffix = "|" + provider.ToString().Trim().ToLowerInvariant();

        // UP-49: if the scan-wide index exists, the decision is made in memory — same condition
        // (prefix, suffix, signature), just without table lookup.
        var wide = _scanRows;
        if (wide != null)
        {
            if (wide.TryGetValue(prefix, out var candidates))
            {
                foreach (var k in candidates)
                {
                    if (k.Id.EndsWith(suffix, StringComparison.Ordinal)
                        && string.Equals(k.Signature, signature, StringComparison.Ordinal))
                    {
                        reason = k.Reason ?? string.Empty;
                        return true;
                    }
                }
            }

            return false;
        }
        try
        {
            lock (Gate)
            {
                var row = db.SourceRefusalRows.AsNoTracking()
                    .Where(r => r.Id.StartsWith(prefix) && r.Id.EndsWith(suffix) && r.Signature == signature)
                    .FirstOrDefault();
                if (row == null)
                {
                    return false;
                }

                reason = row.Reason ?? string.Empty;
                return true;
            }
        }
        catch (Exception)
        {
            // A store that does not answer must close nothing — then the question is simply asked.
            return false;
        }
    }

    /// <summary>
    /// UP-40: was any remembered substantive refusal written for this medium at this source?
    /// If yes, every position of the file is terminal for this source — regardless
    /// of <c>subPos</c>, language tag, content signature and reason wording. Other sources stay open.
    /// <para>
    /// The title lock (<see cref="TitleFailureStore"/>), the title pause and the title ladder
    /// also close the title file-wide, but they are kept there and are not refusals.
    /// This method asks only the source-refusal table; because <see cref="ShouldRemember"/>
    /// only stores <see cref="Api.UploadVerdict.Refused"/>, pauses/NoVerdict never land here.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Hash of the media file.</param>
    /// <param name="provider">The source in question.</param>
    /// <returns>True when any refusal was remembered for this file and source.</returns>
    public static bool RefusedForFile(string? mediaHash, Configuration.SubtitleProvider provider)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(mediaHash))
        {
            return false;
        }

        string hashPrefix = (mediaHash ?? string.Empty).Trim().ToLowerInvariant() + "|";
        string sourceName = provider.ToString().Trim().ToLowerInvariant();

        // UP-49 / UP-40: if the scan-wide index exists, the decision is made in memory.
        var fileRows = _fileLevelRows;
        if (fileRows != null)
        {
            return fileRows.TryGetValue(hashPrefix + sourceName + "|", out var candidates) && candidates.Count > 0;
        }

        try
        {
            lock (Gate)
            {
                // UP-49: the hot path runs via _fileLevelRows. The fallback here is rare;
                // the whole table is small (only refusals).
                return db.SourceRefusalRows.AsNoTracking().ToList()
                    .Any(r => r.Id.StartsWith(hashPrefix, StringComparison.Ordinal)
                              && r.Id.EndsWith("|" + sourceName, StringComparison.Ordinal));
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string Trunc(string? text, int max)
        => string.IsNullOrEmpty(text) ? string.Empty : (text.Length <= max ? text : text[..max]);

    /// <summary>
    /// ST-17: fetches a missing context ITSELF instead of silently working in memory — the same
    /// self-help that the TMDb store has had since QA-09. Attaching via
    /// <c>Plugin.AttachStores</c> remains the regular path; this here is the net underneath.
    /// </summary>
    /// <returns>The data context, or null when there is none.</returns>
    private static ScribeSqliteContext? Store()
    {
        lock (Gate)
        {
            if (_db == null)
            {
                try
                {
                    _db = Plugin.Instance?.SharedDbContext?.Context;
                }
                catch (Exception)
                {
                    // No plugin context reachable: then it stays with memory.
                }
            }

            return _db;
        }
    }
}

/// <summary>
/// TM-19: one remembered source refusal — which track, which source, which content it was refused for.
/// </summary>
public class SourceRefusalEntity
{
    /// <summary>Primary key: <c>mediaHash|subPos|langTag|source</c>.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Content hash of the subtitle the refusal belongs to.</summary>
    public string Signature { get; set; } = string.Empty;

    /// <summary>The reason the source gave.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>When it was written (UTC).</summary>
    public DateTime Written { get; set; } = DateTime.UtcNow;
}
