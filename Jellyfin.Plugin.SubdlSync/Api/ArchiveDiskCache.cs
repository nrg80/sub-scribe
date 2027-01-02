using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// ST-04: archives kept on disk between runs, keyed by <see cref="ArchiveKey"/>.
/// <para>
/// SR-10: this cache belongs to no source. Every engine stores its archives here; which source
/// delivered a file is recorded in the key space (<see cref="ArchiveKey.ForTvstSeason"/> for the
/// season ZIP), not in the directory. Deadline and size limit therefore apply to everything that
/// lies in the store — they are properties of the cache, not of a source.
/// </para>
/// <para>
/// The run cache (ST-04) only helps inside one run — but a season pack serves one episode per
/// run, and with the free daily limit at 50 downloads a season needs several days. Measured on
/// 01.11.2026: 51 archive fetches for 45 files, 26 of them on three packs; the run stopped at
/// 98 of 1300 queued items because the quota was gone, so the next run asks for the same packs
/// again. Every avoided fetch on disk is one more file per day.
/// </para>
/// <para>
/// Two switches, both in the Download tab: <c>days</c> (0 = off) and <c>megabytes</c>
/// (0 = off). Either at 0 disables the whole thing. The ceiling is enforced oldest-first, and
/// only <c>.zip</c> bodies under <see cref="MaxEntryBytes"/> are stored,
/// so a runaway upstream cannot fill the volume.
/// </para>
/// </summary>
public sealed class ArchiveDiskCache
{
    /// <summary>Ceiling per archive: bodies above this are not written (ST-04: own constant,
    /// it used to be borrowed from the removed run cache).</summary>
    private const int MaxEntryBytes = 16 * 1024 * 1024;

    private readonly object _sync = new();

    /// <summary>
    /// UP-48: the inventory is memoised per store directory and shared by every instance — two
    /// pipelines writing the same store must not each count their own truth.
    /// </summary>
    private static readonly object InventoryLock = new();

    private static readonly Dictionary<string, (int Count, long Bytes, DateTime At)> Inventory =
        new(StringComparer.Ordinal);

    private static readonly TimeSpan InventoryTtl = TimeSpan.FromSeconds(5);
    private string? _directory;
    private int _ttlDays;
    private long _maxBytes;

    /// <summary>
    /// CF-22 (operator 26.11.2026: "Then please introduce extensive debug logging for all
    /// cache operations"): the store NOW reports every operation. Until 12.3.8.66 it said
    /// nothing — the SubDL client had two lines on a channel Jellyfin does not write, and
    /// the tvst client none at all. One line per hit, miss (with reason), store (with reason),
    /// clean-up and purge, all with key and bytes.
    /// <para>
    /// The logger comes from the run (<see cref="Attach"/>), not from the constructor: the instance lives
    /// in the API client, which knows no logger. Without a logger the store stays silent as before.
    /// </para>
    /// </summary>
    private Microsoft.Extensions.Logging.ILogger? _logger;

    /// <summary>
    /// The report level the lines need. The default is <see cref="Configuration.LogLevelMode.Debug"/>
    /// — the level the operator enables precisely for this; the run passes its own level through.
    /// </summary>
    private Configuration.LogLevelMode _mode;

    /// <summary>Initializes a new instance of the <see cref="ArchiveDiskCache"/> class.</summary>
    /// <param name="mode">Log level the cache reports at; default is the plugin's Debug mode.</param>
    public ArchiveDiskCache(Microsoft.Extensions.Logging.ILogger? logger = null, Configuration.LogLevelMode mode = Configuration.LogLevelMode.Debug)
    {
        _logger = logger;
        _mode = mode;
    }

    /// <summary>
    /// UP-26 (operator order 03.11.2026: "please purge the cache on db reset"): removes every archive
    /// this cache wrote, and nothing else.
    /// <para>
    /// Static and folder-based on purpose: a reset must be able to purge without a live instance, and the
    /// directory is the plugin's own (`&lt;data folder&gt;/archive-cache`), so no path is passed in from a
    /// caller that might get it wrong. Leftovers under <c>.tmp</c> go with it — an interrupted store
    /// leaves one behind.
    /// </para>
    /// </summary>
    /// <param name="dataFolder">The plugin's data folder.</param>
    /// <param name="dataFolder">The plugin's data folder.</param>
    /// <param name="logger">Optional logger — the purge is the one operation without an instance.</param>
    /// <param name="mode">Log level the purge reports at; default is the plugin's Debug mode.</param>
    /// <returns>Number of archives removed.</returns>
    public static int PurgeDirectory(
        string dataFolder, Microsoft.Extensions.Logging.ILogger? logger = null, Configuration.LogLevelMode mode = Configuration.LogLevelMode.Debug)
    {
        string dir = Path.Combine(dataFolder, "archive-cache");
        if (!System.IO.Directory.Exists(dir))
        {
            Pipeline.LogUtil.Detail(mode, logger, "[Sub Scribe-Cache] purge — no folder \"{Dir}\", nothing to remove (CF-22)", dir);
            return 0;
        }

        int removed = 0;
        foreach (string path in System.IO.Directory.EnumerateFiles(dir, "*.zip"))
        {
            try
            {
                File.Delete(path);
                removed++;
            }
            catch (IOException)
            {
                // Leave it: the count in the log says what really went.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        foreach (string path in System.IO.Directory.EnumerateFiles(dir, "*.tmp"))
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        Pipeline.LogUtil.Detail(
            mode, logger, "[Sub Scribe-Cache] purge — {Removed} archive(s) removed from \"{Dir}\" (CF-22)", removed, dir);
        return removed;
    }

    /// <summary>
    /// CF-22: gives the store the logger of the run. The run calls that as soon as it uses its cache
    /// — from then on every operation is in the log (detail level, i.e. at logging "Debug").
    /// </summary>
    /// <param name="logger">The run's logger.</param>
    /// <param name="mode">The run's log mode — the cache speaks at Detail (mode „Debug").</param>
    public void Attach(Microsoft.Extensions.Logging.ILogger? logger, Configuration.LogLevelMode mode = Configuration.LogLevelMode.Debug)
    {
        _logger = logger;
        _mode = mode;
    }

    private void Log(string message, params object?[] args)
        => Pipeline.LogUtil.Detail(_mode, _logger, "[Sub Scribe-Cache] " + message, args);

    /// <summary>Gets the number of lookups answered from disk since <see cref="Reset"/>.</summary>
    public int Hits { get; private set; }

    /// <summary>Gets the number of lookups that found nothing usable.</summary>
    public int Misses { get; private set; }

    /// <summary>Gets the number of archives written to disk.</summary>
    public int Stores { get; private set; }

    /// <summary>Gets the number of files deleted by expiry or by the size ceiling.</summary>
    public int Removed { get; private set; }

    /// <summary>Gets the last error the cache swallowed, for the diagnostics endpoint.</summary>
    public string? LastError { get; private set; }

    /// <summary>Gets a value indicating whether the cache currently reads and writes.</summary>
    public bool Enabled => _directory != null && _ttlDays > 0 && _maxBytes > 0;

    /// <summary>Gets the directory the cache lives in (null when never configured).</summary>
    public string? DirectoryPath => _directory;

    /// <summary>
    /// Points the cache at a directory and applies the two switches. Safe to call on every run.
    /// </summary>
    /// <param name="dataFolder">The plugin's data folder; the cache uses <c>archive-cache</c> inside it.</param>
    /// <param name="days">Retention in days; 0 disables the cache.</param>
    /// <param name="megabytes">Size ceiling in MB; 0 disables the cache.</param>
    public void Configure(string? dataFolder, int days, int megabytes)
    {
        lock (_sync)
        {
            _ttlDays = days < 0 ? 0 : days;
            _maxBytes = megabytes <= 0 ? 0 : (long)megabytes * 1024L * 1024L;

            if (string.IsNullOrWhiteSpace(dataFolder) || _ttlDays == 0 || _maxBytes == 0)
            {
                _directory = null;
                Log("off — {Days} day(s), {Mb} MB: nothing is read or written (ST-04)", _ttlDays, _maxBytes / (1024L * 1024L));
                return;
            }

            string dir = Path.Combine(dataFolder, "archive-cache");
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                _directory = dir;
                Log("configured — folder \"{Dir}\", {Days} day(s), {Mb} MB (CF-22)", dir, _ttlDays, _maxBytes / (1024L * 1024L));
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _directory = null;
                Log("NOT configured — \"{Dir}\": {Error}", dir, ex.Message);
            }
        }
    }

    /// <summary>Clears the counters (not the files) at the start of a run.</summary>
    public void Reset()
    {
        lock (_sync)
        {
            Hits = 0;
            Misses = 0;
            Stores = 0;
            Removed = 0;
            Log("counters reset — hits, misses, stores and removals start at zero for this run (CF-22)");
        }
    }

    /// <summary>
    /// Looks an archive up by key.
    /// </summary>
    /// <param name="key">Archive key from <see cref="ArchiveKey.FromUrl"/>.</param>
    /// <param name="bytes">The archive body when found.</param>
    /// <returns>Whether a live, non-expired archive was found.</returns>
    public bool TryGet(string? key, out byte[]? bytes)
    {
        bytes = null;
        if (!Enabled || string.IsNullOrEmpty(key))
        {
            Log("lookup \"{Key}\" — the cache is off, nothing is read (CF-22)", key ?? "(no key)");
            return false;
        }

        lock (_sync)
        {
            try
            {
                string path = PathFor(key);
                var info = new FileInfo(path);
                if (!info.Exists || info.Length == 0)
                {
                    Misses++;
                    Log("miss \"{Key}\" — no archive on disk (CF-22)", key);
                    return false;
                }

                if (IsExpired(info))
                {
                    double days = (DateTime.UtcNow - info.LastWriteTimeUtc).TotalDays;
                    Delete(path, "expired");
                    Misses++;
                    Log("miss \"{Key}\" — expired ({Age:0.0} day(s) > {Ttl} day(s)), removed (CF-22)", key, days, _ttlDays);
                    return false;
                }

                bytes = File.ReadAllBytes(path);

                // Touch: retention counts from the last USE, so a pack that keeps serving
                // episodes does not expire in the middle of a season.
                try
                {
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                }
                catch (Exception)
                {
                    // A read-only volume must not turn a hit into a miss.
                }

                Hits++;
// LG-09, SR-34, TM-21
                Pipeline.LogUtil.Detail(_mode, _logger, "[Sub Scribe-Cache] read hit \"{Key}\" (LG-09)", key);
                Log(
                    "hit \"{Key}\" — {Bytes} B, written {Age:0.0} h ago, {Count} archive(s) / {Total} B held (CF-22)",
                    key, bytes.Length, (DateTime.UtcNow - info.LastWriteTimeUtc).TotalHours, Count(), SizeBytes());
                return bytes.Length > 0;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Misses++;
                Log("miss \"{Key}\" — unreadable: {Error} (CF-22)", key, ex.Message);
                return false;
            }
        }
    }

    /// <summary>
    /// Stores an archive. Bodies that are not ZIPs, or that exceed the per-archive ceiling, are
    /// not written — a cache must not become a dump.
    /// </summary>
    /// <param name="key">Archive key.</param>
    /// <param name="bytes">Archive body.</param>
    public void Put(string? key, byte[]? bytes, string? language = null)
    {
        // SR-34: storing is an event, not noise — one line per stored container.
        Pipeline.LogUtil.Detail(_mode, _logger, "[Sub Scribe-Cache] write \"{Key}\" ({Bytes} B) (LG-09)",
            key ?? "(no key)", bytes?.Length ?? 0);
        if (!Enabled || string.IsNullOrEmpty(key) || bytes == null || bytes.Length == 0)
        {
            Log("not stored \"{Key}\" — {Why} (CF-22)", key ?? "(no key)",
                !Enabled ? "the cache is off"
                : string.IsNullOrEmpty(key) ? "no key"
                : bytes == null ? "no body"
                : "empty body");
            return;
        }

        if (bytes.Length > MaxEntryBytes)
        {
            Log("not stored \"{Key}\" — {Bytes} B is above the per-archive ceiling of {Max} B (CF-22)", key, bytes.Length, MaxEntryBytes);
            return;
        }

        // Packs only, for the same reason the client refuses plain bodies: a page segment is
        // shared by every file of that page, so a single file stored under it would be served to
        // the wrong caller. A ZIP carries the whole page (see ArchiveKey and ST-04).
        if (bytes.Length <= 4 || bytes[0] != 'P' || bytes[1] != 'K')
        {
            // Packs only: a single body under a page segment would be served to the wrong caller.
            Log("not stored \"{Key}\" — {Bytes} B is not a ZIP, only containers are kept (CF-22)", key, bytes.Length);
            return;
        }

        lock (_sync)
        {
            try
            {
                string path = PathFor(key);
                string temp = path + ".tmp";
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, path, overwrite: true);
                ForgetInventory(_directory); // UP-48
                Stores++;
                Log(
                    "stored \"{Key}\" — {Bytes} B; {Count} archive(s) / {Total} B on disk (CF-22)",
                    key, bytes.Length, Count(), SizeBytes());
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Log("NOT stored \"{Key}\" — write failed: {Error} (CF-22)", key, ex.Message);
            }
        }
    }

    /// <summary>
    /// SR-34 (operator instruction 12.12.2026: "we cache everything. Zips, season packs, single subs,
    /// whatever is not zipped gets zipped. Everything we download"): stores ANY downloaded body.
    /// <para>
    /// A body that is not a ZIP is wrapped into a one-entry ZIP before it is written. That keeps the
    /// directory a container store (the trim/expiry passes only look at <c>*.zip</c>) and makes a
    /// single subtitle cacheable at all. The KEY must name the file itself, never a shared page —
    /// otherwise two different subtitles would share one entry.
    /// </para>
    /// </summary>
    /// <param name="key">Key that names this one file.</param>
    /// <param name="bytes">The body exactly as the source sent it.</param>
    /// <param name="entryName">Name to give the wrapped entry (a plain SRT has no name of its own).</param>
    /// <returns>Whether the body was written.</returns>
    public bool PutBody(string? key, byte[]? bytes, string? entryName = null, string? language = null)
    {
        if (!Enabled || string.IsNullOrEmpty(key) || bytes == null || bytes.Length == 0)
        {
            Log(
                "not stored \"{Key}\" — {Why} (SR-34)",
                key ?? "(no key)",
                !Enabled ? "the cache is off"
                : string.IsNullOrEmpty(key) ? "no key"
                : bytes == null ? "no body"
                : "empty body");
            return false;
        }

        byte[] body = LooksLikeZip(bytes) ? bytes : WrapSingle(entryName, bytes);
        if (body.Length > MaxEntryBytes)
        {
            Log("not stored \"{Key}\" — {Bytes} B is above the per-archive ceiling of {Max} B (SR-34)", key, body.Length, MaxEntryBytes);
            return false;
        }

        Put(key, body);
        return true;
    }

    /// <summary>
    /// SR-34: reads a body written by <see cref="PutBody"/>. A container that holds exactly ONE
    /// subtitle is unwrapped again, so the caller gets back what the source had sent; a container
    /// with several entries is handed over as a container, which is what the caller saw anyway.
    /// </summary>
    /// <param name="key">Key that names the file.</param>
    /// <param name="bytes">The body (unwrapped when the store held a single file).</param>
    /// <param name="subtitleCount">How many subtitles the stored body carries (1 for a plain file).</param>
    /// <returns>Whether a live entry was found.</returns>
    public bool TryGetBody(string? key, out byte[]? bytes, out int subtitleCount)
    {
        bytes = null;
        subtitleCount = 0;
        if (!TryGet(key, out byte[]? stored) || stored is not { Length: > 0 })
        {
            return false;
        }

        subtitleCount = CountSubtitleEntries(stored);
        bytes = UnwrapSingle(stored) ?? stored;
        return bytes.Length > 0;
    }

    /// <summary>
    /// SR-34: reads a body written by <see cref="PutBody"/> and also returns the stored entry name.
    /// A container that holds exactly ONE subtitle is unwrapped again and its entry name is handed back;
    /// otherwise the name is <c>null</c> and the body is returned as stored.
    /// </summary>
    /// <param name="key">Key that names the file.</param>
    /// <param name="bytes">The body (unwrapped when the store held a single file).</param>
    /// <param name="entryName">The entry name when the store held exactly one subtitle file; otherwise <c>null</c>.</param>
    /// <param name="subtitleCount">How many subtitles the stored body carries (1 for a plain file).</param>
    /// <returns>Whether a live entry was found.</returns>
    public bool TryGetBody(string? key, out byte[]? bytes, out string? entryName, out int subtitleCount)
    {
        bytes = null;
        entryName = null;
        subtitleCount = 0;
        if (!TryGet(key, out byte[]? stored) || stored is not { Length: > 0 })
        {
            return false;
        }

        subtitleCount = CountSubtitleEntries(stored);
        (bytes, entryName) = UnwrapSingleWithName(stored);
        if (bytes == null)
        {
            bytes = stored;
        }

        return bytes.Length > 0;
    }

    /// <summary>
    /// SR-34: how many subtitles a downloaded body carries. A plain file carries exactly one; a ZIP
    /// carries one per subtitle entry. Used for the statistics, which show FILES/SUBS — a single
    /// download can be one file with three subtitles in it, so the two numbers may differ.
    /// </summary>
    /// <param name="body">The body as fetched or as read from the store.</param>
    /// <returns>The number of subtitles in the body (0 for an empty body).</returns>
    public static int CountSubtitleEntries(byte[]? body)
    {
        if (body == null || body.Length == 0)
        {
            return 0;
        }

        if (!LooksLikeZip(body))
        {
            return 1;
        }

        try
        {
            using var zip = new System.IO.Compression.ZipArchive(
                new MemoryStream(body), System.IO.Compression.ZipArchiveMode.Read);
            int n = 0;
            foreach (var e in zip.Entries)
            {
                if (IsSubtitleName(e.Name))
                {
                    n++;
                }
            }

            return n > 0 ? n : 1;
        }
        catch (Exception)
        {
            // An unreadable container must not make the run refuse a body it already paid for.
            return 1;
        }
    }

    /// <summary>SR-34: whether a body starts with the ZIP signature.</summary>
    /// <param name="body">Candidate body.</param>
    /// <returns>True for a ZIP (including an empty one).</returns>
    public static bool LooksLikeZip(byte[]? body)
        => body is { Length: > 4 } && body[0] == 'P' && body[1] == 'K';

    /// <summary>SR-34: wraps a plain body into a one-entry ZIP.</summary>
    /// <param name="entryName">Entry name; a default is used when empty.</param>
    /// <param name="bytes">The plain body.</param>
    /// <returns>The container bytes.</returns>
    public static byte[] WrapSingle(string? entryName, byte[] bytes)
    {
        string name = string.IsNullOrWhiteSpace(entryName) ? "subtitle.srt" : Path.GetFileName(entryName.Trim());
        if (name.Length == 0)
        {
            name = "subtitle.srt";
        }

        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry(name, System.IO.Compression.CompressionLevel.Optimal);
            using var es = entry.Open();
            es.Write(bytes, 0, bytes.Length);
        }

        return ms.ToArray();
    }

    /// <summary>SR-34: returns the only subtitle entry of a container and its name.</summary>
    /// <param name="body">A body that may be a ZIP.</param>
    /// <returns>The single entry's bytes and name, or <c>(null, null)</c> when it holds none or several.</returns>
    private static (byte[]? Bytes, string? Name) UnwrapSingleWithName(byte[] body)
    {
        if (!LooksLikeZip(body))
        {
            return (null, null);
        }

        try
        {
            using var zip = new System.IO.Compression.ZipArchive(
                new MemoryStream(body), System.IO.Compression.ZipArchiveMode.Read);
            System.IO.Compression.ZipArchiveEntry? only = null;
            foreach (var e in zip.Entries)
            {
                if (!IsSubtitleName(e.Name))
                {
                    continue;
                }

                if (only != null)
                {
                    return (null, null); // several subtitles — the caller wants the container
                }

                only = e;
            }

            if (only == null)
            {
                return (null, null);
            }

            using var es = only.Open();
            using var ms = new MemoryStream();
            es.CopyTo(ms);
            return (ms.ToArray(), only.Name);
        }
        catch (Exception)
        {
            return (null, null);
        }
    }

    /// <summary>SR-34: returns the only subtitle entry of a container, or null when it holds none or several.</summary>
    /// <param name="body">A body that may be a ZIP.</param>
    /// <returns>The single entry's bytes, or null.</returns>
    private static byte[]? UnwrapSingle(byte[] body) => UnwrapSingleWithName(body).Bytes;

    /// <summary>SR-34: subtitle file extensions the counter recognises.</summary>
    /// <param name="name">Entry name.</param>
    /// <returns>True for a subtitle file.</returns>
    private static bool IsSubtitleName(string name)
        => name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase)
           || name.EndsWith(".ass", StringComparison.OrdinalIgnoreCase)
           || name.EndsWith(".ssa", StringComparison.OrdinalIgnoreCase)
           || name.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase)
           || name.EndsWith(".sub", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Drops expired archives and then the oldest ones until the ceiling is met. Called at run
    /// start, so a run never begins on a full volume.
    /// </summary>
    /// <returns>Number of removed archives (expired plus displaced).</returns>
    public int Trim()
    {
        if (!Enabled || _directory == null)
        {
            Log("trim skipped — the cache is off (CF-22)");
            return 0;
        }

        lock (_sync)
        {
            try
            {
                var files = new List<FileInfo>();
                int expired = 0;
                foreach (string path in System.IO.Directory.EnumerateFiles(_directory, "*.zip"))
                {
                    var info = new FileInfo(path);
                    if (!info.Exists)
                    {
                        continue;
                    }

                    if (IsExpired(info))
                    {
                        Delete(path, "expired");
                        expired++;
                        continue;
                    }

                    files.Add(info);
                }

                long total = files.Sum(f => f.Length);
                if (total <= _maxBytes)
                {
                    Log(
                        "trim — {Expired} expired, nothing evicted; {Count} archive(s) / {Total} B held, ceiling {Max} B (CF-22)",
                        expired, files.Count, total, _maxBytes);
                    return expired;
                }

                int verdrangt = 0;
                foreach (var info in files.OrderBy(f => f.LastWriteTimeUtc))
                {
                    if (total <= _maxBytes)
                    {
                        break;
                    }

                    total -= info.Length;
                    Delete(info.FullName, "size ceiling");
                    verdrangt++;
                }

                Log(
                    "trim — {Expired} expired, {Evicted} evicted for the size ceiling; {Total} B held, ceiling {Max} B (CF-22)",
                    expired, verdrangt, total, _maxBytes);
                return expired + verdrangt;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Log("trim failed — {Error} (CF-22)", ex.Message);
            }

            return 0;
        }
    }

    /// <summary>Total bytes currently held on disk, for the diagnostics endpoint.</summary>
    /// <returns>Size in bytes; 0 when disabled or unreadable.</returns>
    public long SizeBytes()
    {
        return _directory == null ? 0 : InventoryOf(_directory).Bytes;
    }

    /// <summary>Number of archives currently on disk.</summary>
    /// <returns>File count.</returns>
    public int Count()
    {
        return _directory == null ? 0 : InventoryOf(_directory).Count;
    }

    /// <summary>
    /// UP-48 (operator note 20.12.2026: "That had some RAM reason"): the inventory is kept in memory,
    /// not in a second table and not re-scanned on every access. A walk over 4,800 entries costs
    /// 21.5 ms and creates one entry per file — the log line after EVERY hit and EVERY store triggered
    /// two such walks.
    /// <para>
    /// The value is determined once on first access, held for five seconds, and dropped on every
    /// write and deletion. That way the disk remains the source of truth without a run pounding the
    /// directory tree.
    /// </para>
    /// </summary>
    /// <param name="directory">Store directory.</param>
    /// <returns>Count and byte sum of the entries held there.</returns>
    private static (int Count, long Bytes) InventoryOf(string directory)
    {
        lock (InventoryLock)
        {
            if (Inventory.TryGetValue(directory, out var known)
                && DateTime.UtcNow - known.At < InventoryTtl)
            {
                return (known.Count, known.Bytes);
            }

            int count = 0;
            long runningSum = 0;
            try
            {
                foreach (var file in new System.IO.DirectoryInfo(directory).EnumerateFiles("*.zip"))
                {
                    if (!file.Exists)
                    {
                        continue;
                    }

                    count++;
                    runningSum += file.Length;
                }
            }
            catch (Exception)
            {
                return (0, 0);
            }

// UP-48
            if (Inventory.Count >= 8)
            {
                Inventory.Clear();
            }

            Inventory[directory] = (count, runningSum, DateTime.UtcNow);
            return (count, runningSum);
        }
    }

    /// <summary>
    /// UP-48: a write or a delete makes the remembered inventory stale — it is dropped, not patched,
    /// so a concurrent writer cannot leave a half-counted state behind.
    /// </summary>
    /// <param name="directory">Store directory.</param>
    private static void ForgetInventory(string directory)
    {
        lock (InventoryLock)
        {
            Inventory.Remove(directory);
        }
    }

    /// <summary>
    /// SR-35 (operator question 12.12.2026: "Is the : in the cache file name platform independent?"): the key is
    /// turned into a file name that survives every file system this plugin can live on.
    /// <para>
    /// NOT portable, and therefore replaced: a colon (Windows drive separator / alternate data
    /// stream, refused by many SMB shares), and the characters Windows reserves — <c>\ / : * ? " &lt; &gt; |</c>.
    /// Letters, digits, <c>-</c>, <c>_</c> and <c>.</c> stay as they are, so every key written today
    /// keeps its name. When anything was replaced, a short hash of the ORIGINAL key is appended: two
    /// different keys must never end up in the same file.
    /// </para>
    /// </summary>
    /// <param name="key">Logical cache key.</param>
    /// <returns>File name including the <c>.zip</c> suffix.</returns>

    private string PathFor(string key)
    {
        string safe = SanitizeKey(key);
        if (!string.Equals(safe, key, StringComparison.Ordinal))
        {
            safe = safe + "-" + ShortHash(key);
        }

        return Path.Combine(_directory!, safe + ".zip");
    }

    /// <summary>SR-35: replaces everything a file system may refuse with an underscore.</summary>
    /// <param name="key">Logical cache key.</param>
    /// <returns>The key reduced to portable characters.</returns>
    private static string SanitizeKey(string key)
    {
        var sb = new System.Text.StringBuilder(key.Length);
        foreach (char c in key)
        {
            bool ok = char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.';
            sb.Append(ok ? c : '_');
        }

        return sb.ToString();
    }

    /// <summary>SR-35: eight hex characters of the key, used to keep a sanitised name unique.</summary>
    /// <param name="key">Logical cache key.</param>
    /// <returns>The short hash.</returns>
    private static string ShortHash(string key)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }

    /// <summary>
    /// RS-18: location of the marker "this season carries no ZIP for this language". Suffix
    /// <c>.miss</c>, so that the clean-up and counting paths of the cache (<c>*.zip</c>) do not see it as a container
    /// — it is none, and it must not skew hit/miss/store.
    /// </summary>
    /// <param name="key">Marker key.</param>
    /// <returns>Full path of the marker file.</returns>
    private string MissPathFor(string key)
    {
        // SR-35: the same sanitised file name as for the archive — a marker that the file system
        // rejects would be a marker that does not exist.
        string safe = SanitizeKey(key);
        if (!string.Equals(safe, key, StringComparison.Ordinal))
        {
            safe = safe + "-" + ShortHash(key);
        }

        return Path.Combine(_directory!, safe + ".miss");
    }

    /// <summary>
    /// RS-18: reads the marker if it is still valid. An expired or unreadable marker is
    /// removed and counts as absent — which follows from a new attempt, not a failure.
    /// </summary>
    /// <param name="key">Marker key.</param>
    /// <param name="untilUtc">Until when the failure is remembered.</param>
    /// <returns>True when a live marker was found.</returns>
    public bool TryGetSeasonMiss(string? key, out DateTime untilUtc)
    {
        untilUtc = default;
        if (_directory == null || string.IsNullOrEmpty(key))
        {
            return false;
        }

        lock (_sync)
        {
            try
            {
                string path = MissPathFor(key);
                if (!File.Exists(path))
                {
                    return false;
                }

                string text = File.ReadAllText(path).Trim();
                if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime bis))
                {
                    Delete(path, "unreadable miss mark (RS-18)");
                    return false;
                }

                if (bis <= DateTime.UtcNow)
                {
                    Delete(path, "expired miss mark (RS-18)");
                    return false;
                }

                untilUtc = bis;
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return false;
            }
        }
    }

    /// <summary>
    /// RS-18: remembers that a source has nothing for this item — until the point in time the
    /// caller names. What is written is a line of ISO time; deadline and size of the cache play
    /// no role, the marker is a note and not a container.
    /// </summary>
    /// <param name="key">Marker key.</param>
    /// <param name="untilUtc">Until when it is valid.</param>
    public void RememberSeasonMiss(string? key, DateTime untilUtc)
    {
        if (_directory == null || string.IsNullOrEmpty(key) || untilUtc <= DateTime.UtcNow)
        {
            return;
        }

        lock (_sync)
        {
            try
            {
                string path = MissPathFor(key);
                bool fresh = !File.Exists(path);
                File.WriteAllText(path, untilUtc.ToString("O", CultureInfo.InvariantCulture));
                // No hit/miss/store counter: the marker is not a container (RS-18).
                Pipeline.LogUtil.Normal(_logger,
                    fresh ? "[Sub Scribe-Cache] miss marked \"{Key}\" until {Until} (RS-18)"
                        : "[Sub Scribe-Cache] miss extended to {Until} (RS-18)",
                    key, untilUtc);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
        }
    }

    /// <summary>
    /// RS-18: removes the marker — as soon as a ZIP arrives after all, the source counts as an
    /// informant again and the next attempt is not throttled by an old note.
    /// </summary>
    /// <param name="key">Marker key.</param>
    public void ForgetSeasonMiss(string? key)
    {
        if (_directory == null || string.IsNullOrEmpty(key))
        {
            return;
        }

        lock (_sync)
        {
            string path = MissPathFor(key);
            if (File.Exists(path))
            {
                Delete(path, "a ZIP arrived (RS-18)");
            }
        }
    }

    private bool IsExpired(FileInfo info) =>
        _ttlDays > 0 && info.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-_ttlDays);

    /// <summary>
    /// Removes one entry by key — for an entry that is there but unusable (CF-22: a damaged entry is
    /// removed, not repaired).
    /// </summary>
    /// <param name="key">The entry's key.</param>
    /// <param name="reason">Why it goes, for the log line.</param>
    public void Remove(string? key, string reason)
    {
        if (!Enabled || string.IsNullOrEmpty(key))
        {
            return;
        }

        lock (_sync)
        {
            Delete(PathFor(key), reason);
        }
    }

    private void Delete(string path, string reason)
    {
        try
        {
            File.Delete(path);
            ForgetInventory(_directory); // UP-48
            Removed++;
            Log("removed \"{File}\" — {Reason} (CF-22)", Path.GetFileName(path), reason);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Log("could not remove \"{File}\" — {Reason}: {Error} (CF-22)", Path.GetFileName(path), reason, ex.Message);
        }
    }
}
