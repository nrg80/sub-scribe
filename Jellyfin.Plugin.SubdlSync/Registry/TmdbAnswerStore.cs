using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using Jellyfin.Plugin.SubScribe.Data;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// The resolver's answers — the name stayed, the place is a different one.
/// <para>
/// F-M542 (operator order 16.11.2026: "Ok. Into the store with it"): the TMDb answers live in the store
/// instead of only in memory. Measured on 16.11.2026: 555 TMDb requests in one day, 272 of them distinct —
/// the repetitions did not come from one run but from the day's 31 plugin starts.
/// <see cref="Api.TmdbImdbResolver"/> kept its answers in a static dictionary; every restart
/// threw them away and the same titles, ids and series were asked of TMDb again.
/// </para>
/// <para>
/// F-M772 (since 12.3.8.72): the place is the dedicated TMDb shelf, no longer a table in the
/// plugin database. This class is therefore only the translation between the resolver's question
/// and a fact of the shelf: the key is the question, the kind of fact follows from its
/// appearance (F-M775), and the deadline comes with the shelf.
/// </para>
/// <para>
/// F-M781 (since 12.3.8.74): the old <c>tmdb_answers</c> table no longer exists. What still stands
/// in it when attaching is lifted into the shelf and the table is dropped afterwards; it is no longer
/// created. Until then it was created on every start although nobody wrote into it any more — an empty
/// table that only held space in the file.
/// </para>
/// </summary>
public static class TmdbAnswerStore
{
    /// <summary>Name of the table that is being retired.</summary>
    private const string OldTable = "tmdb_answers";

    private static readonly object Gate = new();

    private static ScribeSqliteContext? _db;

    private static bool _oldTableGone;

    /// <summary>
    /// Attaches the store. Called once when the plugin builds its data context; without it the resolver
    /// keeps working exactly as before, memory only.
    /// </summary>
    /// <param name="db">The plugin's data context — needed only to retire the old table.</param>
    public static void Attach(ScribeSqliteContext? db)
    {
        lock (Gate)
        {
            _db = db;
        }

        RetireOldTable();
    }

    /// <summary>
    /// Reads an answer — memory first, then the shelf. An expired fact is removed by the shelf and answers
    /// <c>false</c>, so a stale answer never counts as one.
    /// </summary>
    /// <param name="key">The resolver's question and its series flag.</param>
    /// <param name="value">The answer, or null for "asked and found nothing".</param>
    /// <returns>True when a fresh answer exists.</returns>
    public static bool TryGet((string, bool) key, out string? value)
    {
        // F-M775: the kind of fact follows from the appearance of the question, not from the caller. An identifier
        // documented by TMDb lives 365 days, one guessed from title and year 30, a miss one day.
        return Api.ApiSearchCache.TryGetFact(Api.ApiSearchCache.KindOfQuestion(key.Item1), KeyOf(key), out value);
    }

    /// <summary>
    /// Writes an answer. There is exactly one place an answer lands: the shelf.
    /// </summary>
    /// <param name="key">The resolver's question and its series flag.</param>
    /// <param name="value">The answer, or null for "found nothing".</param>
    public static void Put((string, bool) key, string? value)
    {
        // F-M780: until 12.3.8.72 every answer was written TWICE — into the shelf and into the table
        // tmdb_answers, which held the same information under different deadlines. The plugin database thus
        // kept growing although nobody read from it any more.
        Api.ApiSearchCache.PutFact(Api.ApiSearchCache.KindOfQuestion(key.Item1), KeyOf(key), value);
    }

    /// <summary>
    /// F-M772: tidies the shelf — expired rows and both ceilings. The name is the old one; the
    /// work is done by the shelf.
    /// </summary>
    public static void Prune() => Api.ApiSearchCache.Trim();

    /// <summary>
    /// F-M781: removes the old answer table once and for all — no takeover.
    /// <para>
    /// Concept decision (operator order 27.11.2026: "I do not want a takeover for the cache. Just
    /// remove it once."): what still sits in <c>tmdb_answers</c> is thrown away, not lifted into the
    /// shelf. The rows are answers written under lifetimes that no longer exist, and a takeover would carry
    /// that doubt into the new shelf. The cost is visible and small: the first run after this asks TMDb
    /// again for whatever it needs, and the shelf fills itself from those answers.
    /// </para>
    /// </summary>
    private static void RetireOldTable()
    {
        ScribeSqliteContext? db = Store();
        if (db == null || _oldTableGone)
        {
            return;
        }

        try
        {
            var conn = db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
            {
                conn.Open();
            }

            using (var drop = conn.CreateCommand())
            {
                drop.CommandText = $"DROP TABLE IF EXISTS {OldTable};";
                drop.ExecuteNonQuery();
            }

            _oldTableGone = true;
            Api.ApiSearchCache.NoteRetiredTable();
        }
        catch (Exception ex)
        {
            // An error must not prevent the start — then the table stands until next time.
            System.Diagnostics.Debug.WriteLine($"[Sub Scribe] dropping {OldTable} failed: {ex.GetType().Name}: {ex.Message} (F-M781)");
        }
    }

    /// <summary>
    /// F-M545: the attached context, caught up if needed. On 16.11.2026 the attachment was missing in the
    /// normal start path (only <c>RecreateDbContext</c> attached) — the store was empty the whole time
    /// while 42 of 42 TMDb questions of one cycle were repetitions.
    /// </summary>
    /// <returns>The context, or null when there is none.</returns>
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
                    // no plugin context reachable: then it stays in memory
                }
            }

            return _db;
        }
    }

    /// <summary>
    /// The store key: the resolver's question plus whether the answer was asked for a series. Kept as a
    /// readable string so the shelf can be inspected in a plain SQLite viewer.
    /// </summary>
    /// <param name="key">Question key of the resolver.</param>
    /// <returns>Subject inside the shelf.</returns>
    private static string KeyOf((string, bool) key) => string.Concat(key.Item1, key.Item2 ? "|S" : "|M");
}
