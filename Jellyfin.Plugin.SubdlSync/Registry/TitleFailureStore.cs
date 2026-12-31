using System;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// TM-18 (operator instruction 18.11.2026: "Create, look up, fail 1: 2 seconds pause, fail 2: 4
/// seconds pause, fail 3: 8 seconds pause. Fail4: permanently close all pairs of the movie of the series"
/// — and "at tvst and mst of course only"): the **creation and lookup** of a title is
/// repeated in stages, and after the last failure the title is **closed**.
/// <para>
/// Why only the two addresses with creation: subdl has no such step — there a subtitle is
/// submitted and that is it. At tvsubtitles and moviesubtitles, by contrast, the show or the movie must first be
/// created and then found again; the site sometimes needs a moment for that, and exactly
/// that moment is the reason for the pauses 2 s / 4 s / 8 s.
/// </para>
/// <para>
/// The lock hangs on the **title** (IMDb id, otherwise TMDb id), not on the content: it therefore closes
/// all pairs of this movie or show at once — exactly as instructed. It falls away via
/// <see cref="Clear"/>, that is, when an attempt succeeds.
/// </para>
/// <para>
/// ST-46 (operator 27.11.2026: "Well, after 7 days one could look again."): the lock is a
/// **pause, not an end**. After <see cref="ProbePause"/> the title opens for **one** attempt, with
/// an offset of a few hours derived from the key, so that not all closed
/// titles knock at the same moment. If the probe succeeds, the lock falls; if it fails, it is
/// closed again at once and the anchor rewritten. Before, the lock held forever, and because a
/// closed title skips the ladder, nothing but a reset could open it again.
/// </para>
/// </summary>
public static class TitleFailureStore
{
    /// <summary>
    /// Number of failed attempts after which a title is closed. Two since the operator shortened the
    /// ladder on 29.11.2026 ("Yes, with the pause I would please shorten the ladder to 2 instead of 4 attempts
    /// " — the five day pause from ST-46 does the waiting, so a second try inside the run is
    /// enough; the third and fourth try only cost 12 seconds per title during an outage.
    /// </summary>
    public const int ClosingAttempt = 2;

    /// <summary>
    /// ST-46: how long a closed title stays closed before it gets its one probe. Five days since the
    /// operator shortened the pause on 03.12.2026 ("Maybe adjust the title lock to 5 days here").
    /// </summary>
    public static readonly TimeSpan ProbePause = TimeSpan.FromDays(5);

    /// <summary>
    /// ST-24 (operator instruction 31.12.2026: "Cascade 12 hours, 50 hours, 156 hours, never"):
    /// The lock grows with every renewed closing. First lock twelve hours, second fifty,
    /// third one hundred fifty-six hours, from the fourth on the title counts as permanently closed.
    /// The reason: the same wrong title match was searched again every few hours without anything
    /// being able to change it.
    /// </summary>
    public static readonly TimeSpan[] CloseLadder =
    {
        TimeSpan.FromHours(12),
        TimeSpan.FromHours(50),
        TimeSpan.FromHours(156),
    };

    /// <summary>
    /// ST-24: the stage at which it is no longer opened (the fourth lock).
    /// </summary>
    public const int NeverRung = 4;

    /// <summary>
    /// TM-19 (operator instruction 31.12.2026: "Cascade 12 hours, 50 hours, 156 hours, never" —
    /// applied to the no-id ladder): a title the site ACCEPTED but named no id for is NOT closed for
    /// good at first sight. Its pause grows 12 → 50 → 156 hours; after the third pause the title counts
    /// as never uploaded and the pairs get their mark then.
    /// <para>
    /// Why its own ladder: ST-24's 12/50/156 answers "the site does not know the title". Here the site
    /// knows it and needs time to put it into its search index — measured 27.12.2026: the film was
    /// created at 17:10 and was findable as 26318 later the same evening. Same table, told apart by
    /// <see cref="NoIdReasonPrefix"/>.
    /// </para>
    /// </summary>
    public static readonly TimeSpan[] NoIdLadder =
    {
        TimeSpan.FromHours(12),
        TimeSpan.FromHours(50),
        TimeSpan.FromHours(156),
    };

    /// <summary>TM-19: the marker that tells the two ladders apart inside one row.</summary>
    public const string NoIdReasonPrefix = "no id: ";

    /// <summary>TM-19: the stage at which a title without an identifier counts as never uploaded.</summary>
    public const int NoIdNeverRung = 4;

    /// <summary>TM-19: was this row written by the no-id ladder?</summary>
    /// <param name="reason">The stored reason.</param>
    /// <returns>True for a row of the no-id ladder.</returns>
    public static bool IsNoIdReason(string? reason)
        => reason != null && reason.StartsWith(NoIdReasonPrefix, StringComparison.Ordinal);

    /// <summary>
    /// ST-46: the window the probe is spread over, so that closed titles do not all ask in the same
    /// minute. The offset is derived from the lock key, so it stays the same for a title instead of
    /// wandering on every read.
    /// </summary>
    public const int ProbeSpreadHours = 6;

    private static readonly object Gate = new();

    private static ScribeSqliteContext? _db;

    /// <summary>
    /// LG-08 (operator instruction 18.11.2026: "Do it"): a log, so that a silent failure
    /// no longer stays invisible. Until now <see cref="IsClosed"/>, <see cref="Close"/>,
    /// <see cref="Note"/> and <see cref="Clear"/> caught every exception without a word — the title lock
    /// therefore did not hold in four runs, and nobody could see why.
    /// </summary>
    private static ILogger? _log;

    /// <summary>Warning "store not attached" only once per process.</summary>
    private static bool _warnedNoStore;

    /// <summary>
    /// LG-08: attaches the log. Without a log the behaviour stays as before, only silent.
    /// </summary>
    /// <param name="log">The log of the plugin.</param>
    public static void AttachLogger(ILogger? log)
    {
        lock (Gate)
        {
            _log = log;
        }
    }

    /// <summary>
    /// Attaches the store. Called once when the plugin builds its data context; without it the ladder
    /// counts within the run only, exactly as the pauses alone would do.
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
    /// Builds the key of one title.
    /// </summary>
    /// <param name="source">The address that has to create titles: <c>tvsubtitles</c> or <c>moviesubtitles</c>.</param>
    /// <param name="titleId">IMDb id (preferred) or TMDb id of the title.</param>
    /// <returns>The key, e.g. <c>moviesubtitles|tt27165187</c>.</returns>
    public static string KeyOf(string source, string titleId)
        => (source ?? string.Empty).Trim().ToLowerInvariant() + "|" + (titleId ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>
    /// TM-18 (operator question 18.11.2026: "Signs that we close/overblock too much?"): these
    /// reasons are EVIDENCE ("the site carries the title, the identifier is just not readable") and NOT a
    /// no — they must not close a title permanently. Before TM-18 the ladder did exactly that:
    /// 12 titles lay in the lock although the site carries them (measured 18.11.2026: 57 rows
    /// <c>exists-id-not-readable</c>, 29 rows <c>exists-other-year</c>). Such a row is discarded on
    /// reading instead of obeyed — no cleanup run needed.
    /// </summary>
    private static readonly string[] EvidenceReasons =
    {
        "created-id-not-readable",
        "exists-id-not-readable",
        "created-id-unknown",
    };

    /// <summary>
    /// Answers whether a title was closed after the ladder ran out.
    /// </summary>
    /// <param name="source">The address.</param>
    /// <param name="titleId">The title's id.</param>
    /// <param name="reason">Why it was closed.</param>
    /// <returns>True when every pair of this title is closed.</returns>
    public static bool IsClosed(string source, string titleId, out string reason)
    {
        reason = string.Empty;
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(titleId))
        {
            return false;
        }

        string id = KeyOf(source, titleId);
        try
        {
            lock (Gate)
            {
                var row = db.TitleFailureRows.AsNoTracking().FirstOrDefault(r => r.Id == id);
                if (row == null)
                {
                    _log?.LogInformation("[Sub Scribe] title store: {Key} NOT in the store — the ladder runs again (LG-08)", id);
                    return false;
                }

                if (!row.Closed)
                {
                    _log?.LogInformation("[Sub Scribe] title store: {Key} open, attempts {Attempts} ({Reason}) (LG-08)", id, row.Attempts, row.Reason);
                    return false;
                }

                // TM-18: a lock resting on evidence is no lock. It falls away here
                // (also from the store, so that the count does not keep running).
                if (EvidenceReasons.Any(e => string.Equals(e, row.Reason, StringComparison.OrdinalIgnoreCase)))
                {
                    var previous = db.TitleFailureRows.FirstOrDefault(r => r.Id == id);
                    if (previous != null)
                    {
                        db.TitleFailureRows.Remove(previous);
                        db.SaveChanges();
                    }

                    return false;
                }

                // ST-46: the lock is a pause. Once it has expired, the title counts as open and
                // gets exactly one attempt — the ladder asks IsProbe for that.
                if (DateTime.UtcNow >= ReopenAt(row.Written, id, row.Closings, IsNoIdReason(row.Reason)))
                {
                    _log?.LogInformation(
                        "[Sub Scribe] title store: {Key} reopened for a probe after {Days:0} day(s) — one attempt, not four (ST-46)",
                        id, (DateTime.UtcNow - row.Written).TotalDays);
                    reason = row.Reason ?? string.Empty;
                    return false;
                }

                DateTime faellig = ReopenAt(row.Written, id, row.Closings, IsNoIdReason(row.Reason));
                _log?.LogInformation(
                    "[Sub Scribe] title store: {Key} is closed ({Reason}, attempts {Attempts}, closing {Closings}) {Until} — the ladder is skipped (LG-08, ST-46, ST-24)",
                    id, row.Reason, row.Attempts, row.Closings,
                    faellig == DateTime.MaxValue
                        ? "for good"
                        : "until " + faellig.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
                reason = row.Reason ?? string.Empty;
                return true;
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning("[Sub Scribe] title store: reading {Key} failed: {Type}: {Msg} (LG-08)", id, ex.GetType().Name, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Counts one failed attempt.
    /// </summary>
    /// <param name="source">The address.</param>
    /// <param name="titleId">The title's id.</param>
    /// <param name="reason">Why the attempt failed.</param>
    /// <returns>The attempt number, starting at 1.</returns>
    public static int Note(string source, string titleId, string reason)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(titleId))
        {
            return 1;
        }

        string id = KeyOf(source, titleId);
        try
        {
            lock (Gate)
            {
                var row = db.TitleFailureRows.FirstOrDefault(r => r.Id == id);
                if (row == null)
                {
                    row = new TitleFailureEntity { Id = id, Attempts = 0, Closed = false };
                    db.TitleFailureRows.Add(row);
                }

                row.Attempts++;
                row.Reason = Trunc(reason, 200);
                row.Written = DateTime.UtcNow;
                db.SaveChanges();
                _log?.LogInformation("[Sub Scribe] title store: {Key} attempt {Attempts} written ({Reason}) (LG-08)", id, row.Attempts, row.Reason);
                return row.Attempts;
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning("[Sub Scribe] title store: writing {Key} failed: {Type}: {Msg} (LG-08)", id, ex.GetType().Name, ex.Message);
            return 1;
        }
    }

    /// <summary>
    /// Closes every pair of this title — twelve hours plus an offset, then one probe (ST-46).
    /// </summary>
    /// <param name="source">The address.</param>
    /// <param name="titleId">The title's id.</param>
    /// <param name="reason">Why — kept for the log line.</param>
    public static void Close(string source, string titleId, string reason)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(titleId))
        {
            return;
        }

        string id = KeyOf(source, titleId);
        try
        {
            lock (Gate)
            {
                var row = db.TitleFailureRows.FirstOrDefault(r => r.Id == id);
                if (row == null)
                {
                    row = new TitleFailureEntity { Id = id };
                    db.TitleFailureRows.Add(row);
                }

                row.Closed = true;
                row.Attempts = ClosingAttempt;
                row.Closings += 1; // ST-24: every further lock one stage higher
                row.Reason = Trunc(reason, 200);
                row.Written = DateTime.UtcNow;
                db.SaveChanges();
                DateTime faellig = ReopenAt(row.Written, id, row.Closings);
                _log?.LogInformation(
                    "[Sub Scribe] title store: {Key} closed ({Closings}) {Until} ({Reason}) (LG-08, ST-46, ST-24)",
                    id, row.Closings,
                    faellig == DateTime.MaxValue
                        ? "for good — never asked again"
                        : "until " + faellig.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                    reason);
            }
        }
        catch (Exception ex)
        {
            // A lock that cannot be saved costs only one further attempt — but
            // now the log says that it happened (LG-08).
            _log?.LogWarning("[Sub Scribe] title store: closing {Key} failed: {Type}: {Msg} (LG-08)", id, ex.GetType().Name, ex.Message);
        }
    }

    /// <summary>
    /// TM-19: the site accepted the title and named no id — pause it on the no-id ladder
    /// (12, 50, 156 hours) instead of closing it for good. No pair is marked here; the mark waits
    /// until the ladder has run out.
    /// </summary>
    /// <param name="source">The address.</param>
    /// <param name="titleId">The title's id.</param>
    /// <param name="state">The state the source reported.</param>
    public static void CloseWithoutId(string source, string titleId, string state)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(titleId))
        {
            return;
        }

        string id = KeyOf(source, titleId);
        try
        {
            lock (Gate)
            {
                var row = db.TitleFailureRows.FirstOrDefault(r => r.Id == id);
                if (row == null)
                {
                    row = new TitleFailureEntity { Id = id };
                    db.TitleFailureRows.Add(row);
                }

                // Its own stage: a title that failed to be CREATED keeps the 12/50/156 cascade, a title
                // accepted without id keeps this one — the two ladders never mix inside one row.
                row.Closings = IsNoIdReason(row.Reason) ? row.Closings + 1 : 1;
                row.Closed = true;
                row.Attempts = ClosingAttempt;
                row.Reason = Trunc(NoIdReasonPrefix + state, 200);
                row.Written = DateTime.UtcNow;
                db.SaveChanges();
                DateTime faellig = ReopenAt(row.Written, id, row.Closings, noId: true);
                _log?.LogInformation(
                    "[Sub Scribe] title store: {Key} accepted without id ({Closings}) {Until} — the no-id ladder 12, 50, 156 hours (TM-19)",
                    id, row.Closings,
                    faellig == DateTime.MaxValue
                        ? "for good — never uploaded"
                        : "until " + faellig.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning("[Sub Scribe] title store: closing {Key} without id failed: {Type}: {Msg} (TM-19)", id, ex.GetType().Name, ex.Message);
        }
    }

    /// <summary>
    /// TM-19: has the no-id ladder run out (12 + 50 + 156 hours)? Then the pairs count as never uploaded.
    /// </summary>
    /// <param name="source">The address.</param>
    /// <param name="titleId">The title's id.</param>
    /// <returns>True when the ladder is spent.</returns>
    public static bool GivenUpWithoutId(string source, string titleId)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(titleId))
        {
            return false;
        }

        string id = KeyOf(source, titleId);
        try
        {
            lock (Gate)
            {
                var row = db.TitleFailureRows.AsNoTracking().FirstOrDefault(r => r.Id == id);
                if (row is not { Closed: true } || !IsNoIdReason(row.Reason))
                {
                    return false;
                }

                if (row.Closings >= NoIdNeverRung)
                {
                    return true;
                }

                // 12 + 50 + 156 hours WAITED — then the pair counts as never uploaded. There is no fourth
                // attempt: the last pause is the last chance the title gets (TM-19).
                return row.Closings >= NoIdLadder.Length
                    && DateTime.UtcNow >= ReopenAt(row.Written, id, row.Closings, noId: true);
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Forgets the failures of a title — called when an attempt finally succeeded.
    /// </summary>
    /// <param name="source">The address.</param>
    /// <param name="titleId">The title's id.</param>
    public static void Clear(string source, string titleId)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(titleId))
        {
            return;
        }

        string id = KeyOf(source, titleId);
        try
        {
            lock (Gate)
            {
                var row = db.TitleFailureRows.FirstOrDefault(r => r.Id == id);
                if (row != null && (row.Attempts > 0 || row.Closed))
                {
                    db.TitleFailureRows.Remove(row);
                    db.SaveChanges();
                }
            }
        }
        catch (Exception)
        {
            // Hygiene, not a must.
        }
    }

    private static string Trunc(string? text, int max)
        => string.IsNullOrEmpty(text) ? string.Empty : (text.Length <= max ? text : text[..max]);

    /// <summary>
    /// ST-46: the moment at which a lock closed at <paramref name="closedAt"/> gets its probe
    /// — the pause plus an offset from the key.
    /// <para>
    /// WHY THE OFFSET COMES FROM THE KEY: a random value per call would
    /// jump on every read, and a fixed offset would open all titles at the same moment. Computed from the key
    /// it is always the same for one title and spread across the titles.
    /// </para>
    /// </summary>
    /// <param name="closedAt">When it was closed (UTC).</param>
    /// <param name="lockKey">The key of the lock.</param>
    /// <returns>The point in time (UTC) from which the probe runs.</returns>
    public static DateTime ReopenAt(DateTime closedAt, string lockKey)
        => ReopenAt(closedAt, lockKey, 1);

    /// <summary>
    /// ST-24: the same calculation with the stage from the cascade. The fourth lock never opens again,
    /// hence <see cref="DateTime.MaxValue"/>. Operator instruction 31.12.2026.
    /// </summary>
    /// <param name="closedAt">When the title was closed.</param>
    /// <param name="lockKey">The lock key (the spread offset derives from it).</param>
    /// <param name="closings">How often this title has been closed, one-based.</param>
    /// <returns>The moment the probe is due, or <see cref="DateTime.MaxValue"/>.</returns>
    public static DateTime ReopenAt(DateTime closedAt, string lockKey, int closings)
        => ReopenAt(closedAt, lockKey, closings, noId: false);

    /// <summary>
    /// TM-19: the same calculation on the no-id ladder (12, 50, 156 hours). After the third pause the
    /// title is never asked again, and that is the moment the pairs count as never uploaded.
    /// </summary>
    /// <param name="closedAt">When the title was closed (UTC).</param>
    /// <param name="lockKey">The lock key (the spread offset derives from it).</param>
    /// <param name="closings">How often this title has been closed, one-based.</param>
    /// <param name="noId">Take the no-id ladder instead of the 12/50/156 cascade.</param>
    /// <returns>The moment the probe is due, or <see cref="DateTime.MaxValue"/>.</returns>
    public static DateTime ReopenAt(DateTime closedAt, string lockKey, int closings, bool noId)
    {
        int never = noId ? NoIdNeverRung : NeverRung;
        TimeSpan[] ladder = noId ? NoIdLadder : CloseLadder;
        int stufe = Math.Clamp(closings, 1, never);
        if (stufe >= never)
        {
            return DateTime.MaxValue;
        }

        int minuten = ProbeSpreadHours <= 0 ? 0 : (int)(StableHash(lockKey ?? string.Empty) % (uint)(ProbeSpreadHours * 60));
        return closedAt.Add(ladder[stufe - 1]).AddMinutes(minuten);
    }

    /// <summary>
    /// ST-46: true when this title is getting its probe right now — then the ladder runs <b>one</b>
    /// pass instead of the full ladder. Without this answer an expired lock would again run all
    /// passes, and the probe would be no probe.
    /// </summary>
    /// <param name="source">The address.</param>
    /// <param name="titleId">The title's id.</param>
    /// <returns>True when the title is open for exactly one attempt.</returns>
    public static bool IsProbe(string source, string titleId)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(titleId))
        {
            return false;
        }

        string id = KeyOf(source, titleId);
        try
        {
            lock (Gate)
            {
                var row = db.TitleFailureRows.AsNoTracking().FirstOrDefault(r => r.Id == id);
                return row != null && row.Closed && DateTime.UtcNow >= ReopenAt(row.Written, id);
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning("[Sub Scribe] title store: probing {Key} failed: {Type}: {Msg} (ST-46)", id, ex.GetType().Name, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// ST-46: a stable hash over the key. <c>string.GetHashCode</c> is not — it
    /// changes between processes, and the offset should be the same at the next start.
    /// </summary>
    /// <param name="text">The lock key.</param>
    /// <returns>The hash.</returns>
    private static uint StableHash(string text)
    {
        uint h = 2166136261;
        foreach (char c in text)
        {
            h ^= c;
            h *= 16777619;
        }

        return h;
    }

    private static ScribeSqliteContext? Store()
    {
        lock (Gate)
        {
            // ST-17: help itself first (like the TMDb store since QA-09), then warn.
            if (_db == null)
            {
                try
                {
                    _db = Plugin.Instance?.SharedDbContext?.Context;
                }
                catch (Exception)
                {
                    // No plugin context reachable.
                }
            }

            if (_db == null && !_warnedNoStore)
            {
                _warnedNoStore = true;
                _log?.LogWarning(
                    "[Sub Scribe] title store: NOT attached — the ladder can only count within the run, nothing is written (LG-08)");
            }

            return _db;
        }
    }
}

/// <summary>
/// TM-18: how often creating and finding a title failed, and whether the title is paused.
/// </summary>
public class TitleFailureEntity
{
    /// <summary>Primary key: <c>source|titleId</c>.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Failed attempts so far.</summary>
    public int Attempts { get; set; }

    /// <summary>True when every pair of this title is closed.</summary>
    public bool Closed { get; set; }

    /// <summary>ST-24: how often this title has been closed (drives the 12/50/156/never ladder).</summary>
    public int Closings { get; set; }

    /// <summary>The last reason, short enough for one log line.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>When it was last touched (UTC).</summary>
    public DateTime Written { get; set; } = DateTime.UtcNow;
}
