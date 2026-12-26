using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Data;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// F-M604 (operator instruction 18.11.2026: "Stored version with signature. On a new signature, try
/// a new pack formation." and the question before it: "what if the pack members have changed?
/// … a checksum over the file sizes and file storage dates … or are there simpler/more efficient
/// ways? Storage date of the last pack member e.g.?"): the verdict "for this season no pack can be
/// formed" lives in the store — with a **signature** of the members, so that it only holds as long as
/// the situation is the same.
/// <para>
/// Why a signature and not a checksum over the data: the question "have the pack members
/// changed" is answered by size and storage date of the file (a <c>stat</c>, no reading). When an
/// episode is re-ripped, the size or the timestamp changes; when an episode is added, the
/// list changes. Both are in the signature, both cost no read. The OSHash in the store would be the
/// exact identity, but it requires reading the file — too expensive for a "did anything change".
/// </para>
/// <para>
/// What enters the signature: the episode numbers present (the season grows) and, per episode file,
/// episode number, size and storage date (UTC ticks). What does NOT enter: tracks, hashes, subtitles —
/// those change with a new file, and then the signature changes too.
/// </para>
/// <para>
/// Verdicts: <c>no-pack</c> (nothing to form, reason stored) and <c>pack</c> (a pack was possible;
/// the row only records that this signature was already checked). Only <c>no-pack</c> skips
/// the work — with <c>pack</c> the planning continues normally, because the pack itself may still be missing.
/// </para>
/// </summary>
public static class PackSeasonStore
{
    /// <summary>Season-level verdict (no language): the release groups do not cover the season.</summary>
    public const string SeasonTag = "";

    /// <summary>
    /// F-M1180 (26.12.2026): version of the SEASON verdicts. A season verdict ("this season is no pack
    /// at all") rests on the season's file signature alone and closed the whole season before any
    /// language was looked at. When the RULES change it says nothing about the new rules: measured in
    /// the production run of 26.12.2026, 530 pairs stood closed by such a verdict written under the old
    /// rule (one quality and one frame rate across the season, F-M442 old), and no container was built.
    /// With this version in the key every old season verdict is re-judged ONCE. Nothing is deleted.
    /// </summary>
    public const string SeasonSignatureVersion = "|plan=2";

    /// <summary>
    /// F-M1180: the signature a season verdict is written and read with — the season's file signature
    /// plus the version of the rule that judged it.
    /// </summary>
    /// <param name="seasonSignature">The signature of the season (air count, size and date per file).</param>
    /// <returns>The signature including the rule version.</returns>
    public static string SeasonVerdictSignature(string seasonSignature)
        => (seasonSignature ?? string.Empty) + SeasonSignatureVersion;

    /// <summary>No pack can be formed for this season and signature.</summary>
    public const string NoPack = "no-pack";

    /// <summary>A pack was possible for this season and signature.</summary>
    public const string PackPossible = "pack";

    /// <summary>
    /// F-M657: namespace of the FILLING. The collector writes its verdict ("no pack, because episode N cannot
    /// join") under this suffix, because it only knows the season signature; the plan previously
    /// asked exclusively its own namespace and never saw the verdict. Both sides now
    /// ask via <see cref="StillImpossibleAny"/>.
    /// </summary>
    public const string FillTagSuffix = "|fill";

    /// <summary>
    /// F-M658: version of the fill verdicts. A verdict that rests on a wrongly formed track position
    /// ("extraction failed" because ffmpeg delivered 234) must not persist once the
    /// error is fixed — the files have not changed, so the signature would be the same.
    /// With this version in the key, old verdicts are re-checked once.
    /// </summary>
    /// <para>
    /// F-M1179 (26.12.2026): the pack rules themselves changed — one release group decides the season
    /// (F-M442, variant A) and the pre-inquiry before the extraction is withdrawn (F-M600). A verdict
    /// written under the old rules ("episode N cannot join") says nothing about the new ones, yet it
    /// closed the pair for ever: measured in the production run of 26.12.2026, 1,020 of the planned
    /// pairs stood closed by such a stored verdict and no container was built at all.
    /// With the version in the key, every old verdict is re-judged ONCE; the members and the markers
    /// stay, nothing is deleted.
    /// </para>
    /// </summary>
    public const string FillSignatureVersion = "|fill=3";

    private static readonly object Gate = new();

    private static ScribeSqliteContext? _db;

    /// <summary>F-M1023: the log output for the read-back line; set while appending.</summary>
    public static Microsoft.Extensions.Logging.ILogger? Logger { get; set; }

    /// <summary>
    /// Attaches the store. Called once when the plugin builds its data context; without it the pack
    /// planning judges every season on every run, exactly as before.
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
    /// Builds the key of one verdict.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="langTag">Language tag, or <see cref="SeasonTag"/> for a season-level verdict.</param>
    /// <returns>The key, e.g. <c>tt1234567|3|de</c>.</returns>
    public static string KeyOf(string imdbId, int season, string langTag)
        => imdbId.Trim().ToLowerInvariant() + "|" + season.ToString(CultureInfo.InvariantCulture)
           + "|" + KanonischerTag(langTag);

    /// <summary>
    /// F-M1058: the language part of a key is canonical and upper case.
    /// <para>
    /// Before that <see cref="KeyOf"/> only lowered the spelling: "GER non-HI" became "ger non-hi", the
    /// language migration at start raised it to "DEU non-HI" — and the next run lowered it again. Now
    /// the write already forms the one code, so the migration never finds anything to do.
    /// </para>
    /// </summary>
    /// <param name="langTag">The tag, e.g. "GER non-HI" or "de".</param>
    /// <returns>The tag with a canonical language code in upper case.</returns>
    private static string KanonischerTag(string? langTag)
    {
        string tag = (langTag ?? string.Empty).Trim();
        if (tag.Length == 0)
        {
            return string.Empty;
        }

        int leer = tag.IndexOf(' ', StringComparison.Ordinal);
        string sprache = leer < 0 ? tag : tag[..leer];
        string rest = leer < 0 ? string.Empty : tag[leer..];
        string? iso = Language.LanguageMapper.Canonical(sprache);
        return (iso ?? sprache).ToUpperInvariant() + rest;
    }

    /// <summary>
    /// Builds the signature of the pack members.
    /// </summary>
    /// <param name="aired">The episode numbers that aired.</param>
    /// <param name="files">The episode files on disk: episode number, size in bytes, storage date.</param>
    /// <returns>A compact, stable signature — same members, same string.</returns>
    public static string SignatureOf(IEnumerable<int> aired, IEnumerable<(int Episode, long Size, DateTime Written)> files)
    {
        string gelaufen = string.Join(
            ",",
            (aired ?? Array.Empty<int>()).Distinct().OrderBy(n => n).Select(n => n.ToString(CultureInfo.InvariantCulture)));

        string mitglieder = string.Join(
            ";",
            (files ?? Array.Empty<(int Episode, long Size, DateTime Written)>())
                .GroupBy(f => f.Episode)
                .Select(g => g.OrderByDescending(f => f.Written).First())
                .OrderBy(f => f.Episode)
                .Select(f => string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}:{1}:{2}",
                    f.Episode,
                    f.Size,
                    f.Written.ToUniversalTime().Ticks)));

        return "aired=" + gelaufen + "|files=" + mitglieder;
    }

    /// <summary>
    /// Reads the stored verdict of one key.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="langTag">Language tag, or <see cref="SeasonTag"/>.</param>
    /// <param name="signature">The signature the verdict was made for.</param>
    /// <param name="verdict">The verdict itself.</param>
    /// <param name="reason">Why the verdict was reached.</param>
    /// <returns>True when a verdict exists.</returns>
    public static bool TryGet(
        string imdbId, int season, string langTag, out string signature, out string verdict, out string reason)
    {
        signature = string.Empty;
        verdict = string.Empty;
        reason = string.Empty;
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(imdbId) || season < 1)
        {
            return false;
        }

        string id = KeyOf(imdbId, season, langTag);
        try
        {
            lock (Gate)
            {
                var row = db.PackSeasonRows.AsNoTracking().FirstOrDefault(r => r.Id == id);
                if (row == null)
                {
                    return false;
                }

                signature = row.Signature ?? string.Empty;
                verdict = row.Verdict ?? string.Empty;
                reason = row.Reason ?? string.Empty;
                return true;
            }
        }
        catch (Exception)
        {
            // A store that does not answer must not stop the planning — then it is simply checked.
            return false;
        }
    }

    /// <summary>
    /// Answers the one question the planning asks: "may this season (or this pair) be skipped
    /// because nothing has changed since the last verdict?"
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="langTag">Language tag, or <see cref="SeasonTag"/>.</param>
    /// <param name="currentSignature">The signature of the members right now.</param>
    /// <param name="reason">Why it was judged impossible back then.</param>
    /// <returns>True when the stored verdict still applies.</returns>
    public static bool StillImpossible(string imdbId, int season, string langTag, string currentSignature, out string reason)
    {
        reason = string.Empty;
        if (!TryGet(imdbId, season, langTag, out string signature, out string verdict, out string gespeichert))
        {
            return false;
        }

        // F-M1175: verdicts of the OLD file question are not binding any more. They were written from a
        // live stream list that answers "nothing" right after a file arrives, and they refused whole
        // seasons for good (measured 25.12.2026: 70 of 71 variants for tt32375763 while the files carry
        // 36 languages). The census replaces that question, so these rows count as not present — even
        // before the janitor has removed them.
        if (IstDateifrageUrteil(gespeichert))
        {
            return false;
        }

        if (!string.Equals(verdict, NoPack, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(signature, currentSignature, StringComparison.Ordinal))
        {
            // F-M1026: THE line that has been missing for weeks. The verdict is there, but its signature no
            // longer matches — here both versions stand side by side so that the difference can be
            // named instead of guessed.
            Pipeline.LogUtil.Detail(
                Logger,
                "[Sub Scribe] verdict lookup \"{Key}\": row found, signature differs — stored \"{Stored}\" / now \"{Now}\" (F-M1026)",
                KeyOf(imdbId, season, langTag), signature, currentSignature);
            return false;
        }

        reason = gespeichert;
        return true;
    }

    /// <summary>
    /// F-M657: asks BOTH namespaces — the plan's (language tag, signature with store count) and
    /// the filling's (language tag + <see cref="FillTagSuffix"/>, pure season signature). A verdict that
    /// arose during collection previously applied only to the collector; the plan checked the same pair
    /// against the files again in the next run.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="langTag">Language tag of the pair.</param>
    /// <param name="seasonSignature">Signature of the season's files right now.</param>
    /// <param name="storedTracks">How many episodes the store knows with this language.</param>
    /// <param name="reason">Why it was judged impossible back then.</param>
    /// <param name="fromFill">True when the verdict came from the filling step.</param>
    /// <returns>True when a stored verdict still applies.</returns>
    public static bool StillImpossibleAny(
        string imdbId, int season, string langTag, string seasonSignature, int storedTracks,
        out string reason, out bool fromFill)
    {
        fromFill = false;
        string planSignatur = seasonSignature + "|store="
            + storedTracks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (StillImpossible(imdbId, season, langTag, planSignatur, out reason))
        {
            return true;
        }

        if (StillImpossible(imdbId, season, langTag + FillTagSuffix, seasonSignature + FillSignatureVersion, out reason))
        {
            fromFill = true;
            return true;
        }

        return false;
    }

    /// <summary>
    /// F-M972 (operator approval 11.12.2026: "Ok"): why a stored verdict no longer applies.
    /// <para>
    /// Measured on the upload run of 11.12.2026: 502 verdicts written, 8 reused, 614
    /// fill attempts in 403 s. So the verdicts were all there — only their signature no longer matched.
    /// Without this line it cannot be said whether the episode list grows, the files move or
    /// only part of the season is in the run. Therefore: a short fingerprint per verdict plus the part
    /// that differs.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="langTag">Language tag of the pair.</param>
    /// <param name="seasonSignature">Signature of the season's files right now.</param>
    /// <param name="storedTracks">How many episodes the store knows with this language.</param>
    /// <returns>One line naming the drift, or null when no verdict is stored at all.</returns>
    public static string? DiagnoseAny(
        string imdbId, int season, string langTag, string seasonSignature, int storedTracks)
    {
        string planSignatur = seasonSignature + "|store="
            + storedTracks.ToString(CultureInfo.InvariantCulture);
        string? plan = Diagnose(imdbId, season, langTag, planSignatur);
        string? fill = Diagnose(imdbId, season, langTag + FillTagSuffix, seasonSignature + FillSignatureVersion);
        if (plan == null && fill == null)
        {
            return null;
        }

        return string.Join("; ", new[] { plan, fill }.Where(x => x != null));
    }

    /// <summary>
    /// F-M972: the fingerprint of a signature — eight characters, enough to compare, too little to
    /// fill a log line.
    /// </summary>
    /// <param name="signature">The signature.</param>
    /// <returns>Eight lower-case hex characters.</returns>
    public static string Fingerprint(string signature)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(signature ?? string.Empty));
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }

    /// <summary>
    /// F-M972: compares a stored verdict with today's signature and names the difference.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="langTag">Language tag, with or without the fill suffix.</param>
    /// <param name="currentSignature">The signature right now.</param>
    /// <returns>One clause, or null when nothing is stored under this key.</returns>
    private static string? Diagnose(string imdbId, int season, string langTag, string currentSignature)
    {
        if (!TryGet(imdbId, season, langTag, out string stored, out string verdict, out _))
        {
            return null;
        }

        if (string.Equals(stored, currentSignature, StringComparison.Ordinal))
        {
            return $"{langTag}: stored {Fingerprint(stored)} matches but verdict \"{verdict}\" was not applied";
        }

        string teil = DescribeDifference(stored, currentSignature);
        return $"{langTag}: stored {Fingerprint(stored)} vs now {Fingerprint(currentSignature)}, {teil}";
    }

    /// <summary>
    /// F-M972: which part of the signature differs — the episode list or the files.
    /// </summary>
    private static string DescribeDifference(string stored, string current)
    {
        string[] a = stored.Split("|files=", 2, StringSplitOptions.None);
        string[] b = current.Split("|files=", 2, StringSplitOptions.None);
        bool aired = a.Length == 2 && b.Length == 2
            && !string.Equals(a[0], b[0], StringComparison.Ordinal);
        bool files = a.Length == 2 && b.Length == 2
            && !string.Equals(a[1], b[1], StringComparison.Ordinal);
        return (aired, files) switch
        {
            (true, true) => "aired list and files differ",
            (true, false) => "aired list differs",
            (false, true) => "files differ",
            _ => "signature differs",
        };
    }

    /// <summary>
    /// Stores a verdict together with the signature it belongs to.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="langTag">Language tag, or <see cref="SeasonTag"/>.</param>
    /// <param name="signature">The signature of the members.</param>
    /// <param name="verdict"><see cref="NoPack"/> or <see cref="PackPossible"/>.</param>
    /// <param name="reason">Why — written into the log line when a season is skipped.</param>
    public static void Put(string imdbId, int season, string langTag, string signature, string verdict, string reason)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(imdbId) || season < 1 || string.IsNullOrEmpty(signature))
        {
            return;
        }

        string id = KeyOf(imdbId, season, langTag);
        try
        {
            lock (Gate)
            {
                var row = db.PackSeasonRows.FirstOrDefault(r => r.Id == id);
                if (row == null)
                {
                    db.PackSeasonRows.Add(new PackSeasonEntity
                    {
                        Id = id,
                        Signature = signature,
                        Verdict = verdict ?? string.Empty,
                        Reason = Trunc(reason, 300),
                        Written = DateTime.UtcNow,
                    });
                }
                else
                {
                    row.Signature = signature;
                    row.Verdict = verdict ?? string.Empty;
                    row.Reason = Trunc(reason, 300);
                    row.Written = DateTime.UtcNow;
                }

                db.SaveChanges();

                // F-M1023: the verdict is read back. To this day not a single line in the log said
                // whether a "no pack" arrived at all — and without this line a state store cannot be
                // distinguished from a silent failure.
                var zurueck = db.PackSeasonRows.AsNoTracking().FirstOrDefault(r => r.Id == id);
                bool angekommen = zurueck != null
                    && string.Equals(zurueck.Signature, signature, StringComparison.Ordinal)
                    && string.Equals(zurueck.Verdict, verdict ?? string.Empty, StringComparison.Ordinal);
                Pipeline.LogUtil.Detail(
                    Logger,
                    "[Sub Scribe] verdict {Id}: {Ergebnis} ({Sig})",
                    id,
                    angekommen ? "stored" : "NOT stored — the read-back found another value",
                    signature);
            }
        }
        catch (Exception ex)
        {
            // A verdict that cannot be stored costs only the next run — never the run.
            Pipeline.LogUtil.Detail(Logger, "[Sub Scribe] verdict {Id}: write failed — {Msg}", id, ex.Message);
        }
    }

    /// <summary>
    /// F-M660 (operator 20.11.2026: "Please lift the track lock via the GUI" and then "Yes, but
    /// selectable in the drop down menu"): withdraws ALL season verdicts of a series/season — the
    /// plan namespace (<see cref="SeasonTag"/>) and every fill namespace (<c>tag|fill</c>).
    /// <para>
    /// The file reset (F-M620/F-M644) clears stamps, track verdicts and the refusal in the
    /// <c>packs</c> row; but the verdicts of the pack phase live HERE, keyed by the signature of
    /// the files. As long as the files are unchanged, the signature still matches — despite a
    /// lifted track lock the season would stay locked (measured on 20.11.2026 on
    /// Sample Show S02: track free, plan skipped). That is why this route exists, and it is
    /// selectable in the dropdown of the settings page.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <returns>Number of verdicts removed.</returns>
    /// <summary>
    /// F-M1175: takes back the verdicts of the OLD file question — the rows that say „neither the
    /// store nor the files carry this language". They were written when the pack phase asked Jellyfin
    /// for a stream list that was still empty, and they refused whole seasons for good (measured
    /// 25.12.2026: 70 of 71 variants for tt32375763). The census replaces that question with a written
    /// finding, so the old rows are cleared the first time the census is built for a season.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <returns>Number of verdicts removed.</returns>
    public static int ForgetFileLanguageVerdicts(string imdbId, int season)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(imdbId))
        {
            return 0;
        }

        string anfang = (imdbId ?? string.Empty).Trim().ToLowerInvariant() + "|" + season.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|";
        try
        {
            lock (Gate)
            {
                var rows = db.PackSeasonRows
                    .Where(r => r.Id.StartsWith(anfang)
                                && (r.Reason.Contains("neither the store nor the files")
                                    || r.Reason.Contains("the files do not carry this language")
                                    || r.Reason.Contains("no embedded text track")
                                    || r.Reason.Contains("cannot join (no embedded text track")))
                    .ToList();
                if (rows.Count == 0)
                {
                    return 0;
                }

                db.PackSeasonRows.RemoveRange(rows);
                db.SaveChanges();
                return rows.Count;
            }
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>
    /// F-M1175: is this stored reason one of the old file question? Two wordings exist — the plan's and
    /// the collector's — and both were written from a live stream list that answers "nothing" right
    /// after a file arrives.
    /// </summary>
    /// <param name="reason">The stored reason.</param>
    /// <returns>True for a verdict of the file question.</returns>
    private static bool IstDateifrageUrteil(string? reason)
    {
        if (string.IsNullOrEmpty(reason))
        {
            return false;
        }

        return reason.Contains("neither the store nor the files", StringComparison.OrdinalIgnoreCase)
               || reason.Contains("the files do not carry this language", StringComparison.OrdinalIgnoreCase)
               || reason.Contains("no embedded text track", StringComparison.OrdinalIgnoreCase)
               || reason.Contains("cannot join (no embedded text track", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// F-M739: forgets ALL stored season verdicts. Needed when a series was judged under a wrong
    /// id and the operator wants it judged again — the old rows are no longer reachable via
    /// their key, but they take up space and make the table
    /// unreadable.
    /// </summary>
    /// <returns>Number of forgotten verdicts.</returns>
    public static int ClearAll()
    {
        ScribeSqliteContext? db = Store();
        if (db == null)
        {
            return 0;
        }

        try
        {
            lock (Gate)
            {
                var rows = db.PackSeasonRows.ToList();
                if (rows.Count == 0)
                {
                    return 0;
                }

                db.PackSeasonRows.RemoveRange(rows);
                db.SaveChanges();
                return rows.Count;
            }
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public static int ClearSeason(string imdbId, int season)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(imdbId) || season < 1)
        {
            return 0;
        }

        string prefix = imdbId.Trim().ToLowerInvariant() + "|"
                        + season.ToString(CultureInfo.InvariantCulture) + "|";
        try
        {
            lock (Gate)
            {
                // Filter in memory: the table holds a few hundred rows, and a LIKE over the
                // composed key would be the poorer way to express it.
                var rows = db.PackSeasonRows.ToList()
                    .Where(r => r.Id.StartsWith(prefix, StringComparison.Ordinal))
                    .ToList();
                if (rows.Count == 0)
                {
                    return 0;
                }

                db.PackSeasonRows.RemoveRange(rows);
                db.SaveChanges();
                return rows.Count;
            }
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static string Trunc(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Length <= max ? text : text[..max];
    }

    /// <summary>
    /// F-M617: fetches a missing context ITSELF instead of silently working in memory — the same
    /// self-help the TMDb store has had since F-M545. Attaching via
    /// <c>Plugin.AttachStores</c> remains the regular route; this here is the net below it.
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
                    // No plugin context reachable: then memory it is.
                }
            }

            return _db;
        }
    }
}

/// <summary>
/// F-M604: one stored pack verdict — season (or one language of it), the signature it was made for, and
/// why. The signature is what keeps an old verdict from suppressing a new attempt.
/// </summary>
public class PackSeasonEntity
{
    /// <summary>Primary key: <c>imdbId|season|langTag</c> (empty language = season-level verdict).</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>The signature of the members this verdict was made for.</summary>
    public string Signature { get; set; } = string.Empty;

    /// <summary><c>no-pack</c> or <c>pack</c>.</summary>
    public string Verdict { get; set; } = string.Empty;

    /// <summary>The reason, short enough for one log line.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>When the verdict was written (UTC).</summary>
    public DateTime Written { get; set; } = DateTime.UtcNow;
}
