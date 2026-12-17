using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M370: archives kept on disk between runs, keyed by <see cref="ArchiveKey"/>.
/// <para>
/// F-M665: dieser Cache gehoert keiner Quelle. Jede Engine legt ihre Archive hier ab; welche Quelle
/// eine Datei geliefert hat, steht im Schluesselraum (<see cref="ArchiveKey.ForTvstSeason"/> fuer die
/// Staffel-ZIP), nicht im Verzeichnis. Frist und Groessengrenze gelten deshalb fuer alles, was in der
/// Ablage liegt — sie sind Eigenschaften des Caches, nicht einer Quelle.
/// </para>
/// <para>
/// The run cache (F-M369) only helps inside one run — but a season pack serves one episode per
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
    /// <summary>Ceiling per archive: bodies above this are not written (F-M386: own constant,
    /// it used to be borrowed from the removed run cache).</summary>
    private const int MaxEntryBytes = 16 * 1024 * 1024;

    private readonly object _sync = new();
    private string? _directory;
    private int _ttlDays;
    private long _maxBytes;

    /// <summary>
    /// F-M767 (Bediener 26.11.2026: „Dann bitte ein umfangreiches debug logging fuer alle
    /// cache Operationen einfuehren"): die Ablage sagt JETZT jede Operation. Bis 12.3.8.66 sagte sie
    /// nichts — der SubDL-Client hatte zwei Zeilen auf einem Kanal, den Jellyfin nicht schreibt, und
    /// der tvst-Client gar keine. Eine Zeile je Treffer, Fehltreffer (mit Grund), Ablage (mit Grund),
    /// Aufraeumen und Purge, alle mit Schluessel und Bytes.
    /// <para>
    /// Der Logger kommt vom Lauf (<see cref="Attach"/>), nicht aus dem Konstruktor: die Instanz lebt
    /// im API-Client, der keinen Logger kennt. Ohne Logger schweigt die Ablage wie vorher.
    /// </para>
    /// </summary>
    private Microsoft.Extensions.Logging.ILogger? _logger;

    /// <summary>
    /// Der Meldegrad, den die Zeilen brauchen. Vorgabe ist <see cref="Configuration.LogLevelMode.Debug"/>
    /// — die Stufe, die der Betreiber genau dafür einschaltet; der Lauf reicht seinen eigenen Grad durch.
    /// </summary>
    private Configuration.LogLevelMode _mode;

    /// <summary>Initializes a new instance of the <see cref="ArchiveDiskCache"/> class.</summary>
    /// <param name="logger">Optional logger; may also be attached later via <see cref="Attach"/>.</param>
    /// <param name="mode">Log level the cache reports at; default is the plugin's Debug mode.</param>
    public ArchiveDiskCache(Microsoft.Extensions.Logging.ILogger? logger = null, Configuration.LogLevelMode mode = Configuration.LogLevelMode.Debug)
    {
        _logger = logger;
        _mode = mode;
    }

    /// <summary>
    /// F-M427 (operator order 03.11.2026: "Cache bei db reset bitte mit purgen"): removes every archive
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
            Pipeline.LogUtil.Detail(mode, logger, "[Sub Scribe-Cache] purge — no folder \"{Dir}\", nothing to remove (F-M767)", dir);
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
            mode, logger, "[Sub Scribe-Cache] purge — {Removed} archive(s) removed from \"{Dir}\" (F-M767)", removed, dir);
        return removed;
    }

    /// <summary>
    /// F-M767: gibt der Ablage den Logger des Laufs. Der Lauf ruft das, sobald er seinen Cache benutzt
    /// — danach ist jede Operation im Log (Detail-Ebene, also bei Protokollierung „Debug").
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
        // F-M1091: der Index lebt neben dem Store und wird mit der Ablage konfiguriert.
        Registry.CacheIndex.Configure(dataFolder);

        lock (_sync)
        {
            _ttlDays = days < 0 ? 0 : days;
            _maxBytes = megabytes <= 0 ? 0 : (long)megabytes * 1024L * 1024L;

            if (string.IsNullOrWhiteSpace(dataFolder) || _ttlDays == 0 || _maxBytes == 0)
            {
                _directory = null;
                Log("off — {Days} day(s), {Mb} MB: nothing is read or written (F-M370)", _ttlDays, _maxBytes / (1024L * 1024L));
                return;
            }

            string dir = Path.Combine(dataFolder, "archive-cache");
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                _directory = dir;
                Log("configured — folder \"{Dir}\", {Days} day(s), {Mb} MB (F-M767)", dir, _ttlDays, _maxBytes / (1024L * 1024L));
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
            Log("counters reset — hits, misses, stores and removals start at zero for this run (F-M767)");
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
            Log("lookup \"{Key}\" — the cache is off, nothing is read (F-M767)", key ?? "(no key)");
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
                    IndexSafe(() => Registry.CacheIndex.Forget(KindOf(key), key)); // F-M1091
                    Misses++;
                    Log("miss \"{Key}\" — no archive on disk (F-M767)", key);
                    return false;
                }

                if (IsExpired(info))
                {
                    double tage = (DateTime.UtcNow - info.LastWriteTimeUtc).TotalDays;
                    Delete(path, "expired");
                    Misses++;
                    Log("miss \"{Key}\" — expired ({Age:0.0} day(s) > {Ttl} day(s)), removed (F-M767)", key, tage, _ttlDays);
                    return false;
                }

                IndexSafe(() => Registry.CacheIndex.Touch(KindOf(key), key)); // F-M1091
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
                // F-M849 (Betreiberfrage 01.12.2026: „Die packs gecacht worden?"): ein Treffer ist ein
                // Ereignis, das man im normalen Lauf sehen muss — vorher stand er nur auf `Detail`, und
                // damit liess sich „wurde der Behälter abgelegt?" an einem Prod-Lauf nicht beantworten.
                // Fehlschlaege bleiben auf `Detail`: sie sind der Normalfall, nicht die Ausnahme.
                // F-M990 (Betreiber-Anweisung 12.12.2026: „Lese- und Schreibzugriffe, Löschzugriffe für
                // alle Cache-Operationen — aber Level debug nur"): der Treffer gehört auf `Detail`.
                // Eine Zeile je Zugriff, nicht je Lauf — bei 968 Treffern am Tag ist das Protokoll sonst
                // unlesbar, und die Zahl steht ohnehin in der Laufsumme (F-M965).
                Pipeline.LogUtil.Detail(_mode, _logger, "[Sub Scribe-Cache] read hit \"{Key}\" (F-M990)", key);
                Log(
                    "hit \"{Key}\" — {Bytes} B, written {Age:0.0} h ago, {Count} archive(s) / {Total} B held (F-M767)",
                    key, bytes.Length, (DateTime.UtcNow - info.LastWriteTimeUtc).TotalHours, Count(), SizeBytes());
                return bytes.Length > 0;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Misses++;
                Log("miss \"{Key}\" — unreadable: {Error} (F-M767)", key, ex.Message);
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
        // F-M849: die Ablage ist ein Ereignis, kein Rauschen — eine Zeile je abgelegtem Behälter.
        Pipeline.LogUtil.Detail(_mode, _logger, "[Sub Scribe-Cache] write \"{Key}\" ({Bytes} B) (F-M990)",
            key ?? "(no key)", bytes?.Length ?? 0);
        if (!Enabled || string.IsNullOrEmpty(key) || bytes == null || bytes.Length == 0)
        {
            Log("not stored \"{Key}\" — {Why} (F-M767)", key ?? "(no key)",
                !Enabled ? "the cache is off"
                : string.IsNullOrEmpty(key) ? "no key"
                : bytes == null ? "no body"
                : "empty body");
            return;
        }

        if (bytes.Length > MaxEntryBytes)
        {
            Log("not stored \"{Key}\" — {Bytes} B is above the per-archive ceiling of {Max} B (F-M767)", key, bytes.Length, MaxEntryBytes);
            return;
        }

        // Packs only, for the same reason the client refuses plain bodies: a page segment is
        // shared by every file of that page, so a single file stored under it would be served to
        // the wrong caller. A ZIP carries the whole page (see ArchiveKey and F-M370).
        if (bytes.Length <= 4 || bytes[0] != 'P' || bytes[1] != 'K')
        {
            // Packs only: a single body under a page segment would be served to the wrong caller.
            Log("not stored \"{Key}\" — {Bytes} B is not a ZIP, only containers are kept (F-M767)", key, bytes.Length);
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
                IndexSafe(() => Registry.CacheIndex.Record(KindOf(key), key, path, bytes.Length, language)); // F-M1091/F-M1092
                Stores++;
                Log(
                    "stored \"{Key}\" — {Bytes} B; {Count} archive(s) / {Total} B on disk (F-M767)",
                    key, bytes.Length, Count(), SizeBytes());
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Log("NOT stored \"{Key}\" — write failed: {Error} (F-M767)", key, ex.Message);
            }
        }
    }

    /// <summary>
    /// F-M980 (Betreiber-Anweisung 12.12.2026: „wir cachen alles. Zips, season packs, single subs,
    /// was nicht gezippt ist wird gezippt. Alles was wir runterladen"): stores ANY downloaded body.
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
                "not stored \"{Key}\" — {Why} (F-M980)",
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
            Log("not stored \"{Key}\" — {Bytes} B is above the per-archive ceiling of {Max} B (F-M980)", key, body.Length, MaxEntryBytes);
            return false;
        }

        Put(key, body);
        return true;
    }

    /// <summary>
    /// F-M980: reads a body written by <see cref="PutBody"/>. A container that holds exactly ONE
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
    /// F-M980: how many subtitles a downloaded body carries. A plain file carries exactly one; a ZIP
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

    /// <summary>F-M980: whether a body starts with the ZIP signature.</summary>
    /// <param name="body">Candidate body.</param>
    /// <returns>True for a ZIP (including an empty one).</returns>
    public static bool LooksLikeZip(byte[]? body)
        => body is { Length: > 4 } && body[0] == 'P' && body[1] == 'K';

    /// <summary>F-M980: wraps a plain body into a one-entry ZIP.</summary>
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

    /// <summary>F-M980: returns the only subtitle entry of a container, or null when it holds none or several.</summary>
    /// <param name="body">A body that may be a ZIP.</param>
    /// <returns>The single entry's bytes, or null.</returns>
    private static byte[]? UnwrapSingle(byte[] body)
    {
        if (!LooksLikeZip(body))
        {
            return null;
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
                    return null; // several subtitles — the caller wants the container
                }

                only = e;
            }

            if (only == null)
            {
                return null;
            }

            using var es = only.Open();
            using var ms = new MemoryStream();
            es.CopyTo(ms);
            return ms.ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>F-M980: subtitle file extensions the counter recognises.</summary>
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
    /// <returns>Anzahl der entfernten Archive (abgelaufen plus verdrängt).</returns>
    public int Trim()
    {
        if (!Enabled || _directory == null)
        {
            Log("trim skipped — the cache is off (F-M767)");
            return 0;
        }

        lock (_sync)
        {
            try
            {
                var files = new List<FileInfo>();
                int abgelaufen = 0;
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
                        abgelaufen++;
                        continue;
                    }

                    files.Add(info);
                }

                long total = files.Sum(f => f.Length);
                if (total <= _maxBytes)
                {
                    Log(
                        "trim — {Expired} expired, nothing evicted; {Count} archive(s) / {Total} B held, ceiling {Max} B (F-M767)",
                        abgelaufen, files.Count, total, _maxBytes);
                    return abgelaufen;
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
                    "trim — {Expired} expired, {Evicted} evicted for the size ceiling; {Total} B held, ceiling {Max} B (F-M767)",
                    abgelaufen, verdrangt, total, _maxBytes);
                return abgelaufen + verdrangt;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Log("trim failed — {Error} (F-M767)", ex.Message);
            }

            return 0;
        }
    }

    /// <summary>Total bytes currently held on disk, for the diagnostics endpoint.</summary>
    /// <returns>Size in bytes; 0 when disabled or unreadable.</returns>
    public long SizeBytes()
    {
        if (_directory == null)
        {
            return 0;
        }

        // F-M1091: der Index kennt die Summe — der Durchlauf ist nur noch der Rueckfall.
        long summe = 0;
        if (IndexSafe(() => Registry.CacheIndex.TryTotals(null, out _, out summe)) && summe > 0)
        {
            return summe;
        }

        try
        {
            return System.IO.Directory.EnumerateFiles(_directory, "*.zip")
                .Select(p => new FileInfo(p))
                .Where(f => f.Exists)
                .Sum(f => f.Length);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>Number of archives currently on disk.</summary>
    /// <returns>File count.</returns>
    public int Count()
    {
        if (_directory == null)
        {
            return 0;
        }

        // F-M1091: Anzahl aus dem Index, Durchlauf nur als Rueckfall.
        int anzahl = 0;
        if (IndexSafe(() => Registry.CacheIndex.TryTotals(null, out anzahl, out _)) && anzahl > 0)
        {
            return anzahl;
        }

        try
        {
            return System.IO.Directory.EnumerateFiles(_directory, "*.zip").Count();
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>
    /// F-M981 (Betreiberfrage 12.12.2026: „Der : im cachedateinamen Plattformunabhängig?"): the key is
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
    /// <summary>
    /// F-M1091: der Index ist Auskunft, keine Bedingung — ein Index, dessen Abhaengigkeit in diesem
    /// Prozess fehlt (Testlaeufe laden das Plugin ohne <c>Microsoft.Data.Sqlite</c>), darf keinen
    /// Zugriff verhindern und keinen Prozess beenden.
    /// </summary>
    private static bool IndexSafe(Func<bool> aktion)
    {
        try
        {
            return aktion();
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void IndexSafe(Action aktion)
    {
        try
        {
            aktion();
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// F-M1091: die Art eines Eintrags. Die entpackten Spuren teilen sich die Ablage mit den Archiven,
    /// tragen aber ein eigenes Praefix — so bleiben Extraktion und Subtitle-Ablage im Index getrennt.
    /// </summary>
    private static string KindOf(string key)
        => key.StartsWith("track-", StringComparison.Ordinal) ? "extract" : "archive";

    private string PathFor(string key)
    {
        string safe = SanitizeKey(key);
        if (!string.Equals(safe, key, StringComparison.Ordinal))
        {
            safe = safe + "-" + ShortHash(key);
        }

        return Path.Combine(_directory!, safe + ".zip");
    }

    /// <summary>F-M981: replaces everything a file system may refuse with an underscore.</summary>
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

    /// <summary>F-M981: eight hex characters of the key, used to keep a sanitised name unique.</summary>
    /// <param name="key">Logical cache key.</param>
    /// <returns>The short hash.</returns>
    private static string ShortHash(string key)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }

    /// <summary>
    /// F-M942: Ablageort des Merkers „diese Staffel traegt fuer diese Sprache keine ZIP". Endung
    /// <c>.miss</c>, damit die Aufraeum- und Zaehlwege des Caches (<c>*.zip</c>) ihn nicht als Behälter
    /// sehen — er ist keiner, und er soll Hit/Miss/Store nicht verfaelschen.
    /// </summary>
    /// <param name="key">Merker-Schluessel.</param>
    /// <returns>Full path of the marker file.</returns>
    private string MissPathFor(string key)
    {
        // F-M981: derselbe bereinigte Dateiname wie beim Archiv — ein Merker, den das Dateisystem
        // ablehnt, waere ein Merker, den es nicht gibt.
        string safe = SanitizeKey(key);
        if (!string.Equals(safe, key, StringComparison.Ordinal))
        {
            safe = safe + "-" + ShortHash(key);
        }

        return Path.Combine(_directory!, safe + ".miss");
    }

    /// <summary>
    /// F-M942: liest den Merker, wenn er noch gilt. Ein abgelaufener oder unlesbarer Merker wird
    /// entfernt und gilt als nicht vorhanden — daraus folgt ein neuer Versuch, kein Fehlschlag.
    /// </summary>
    /// <param name="key">Merker-Schluessel.</param>
    /// <param name="untilUtc">Bis wann der Fehlschlag gemerkt ist.</param>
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
                    Delete(path, "unreadable miss mark (F-M942)");
                    return false;
                }

                if (bis <= DateTime.UtcNow)
                {
                    Delete(path, "expired miss mark (F-M942)");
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
    /// F-M942: merkt, dass eine Quelle fuer diesen Gegenstand nichts hat — bis zu dem Zeitpunkt, den
    /// der Aufrufer nennt. Geschrieben wird eine Zeile ISO-Zeit; Frist und Groesse des Caches spielen
    /// keine Rolle, der Merker ist ein Vermerk und kein Behälter.
    /// </summary>
    /// <param name="key">Merker-Schluessel.</param>
    /// <param name="untilUtc">Bis wann er gilt.</param>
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
                bool neu = !File.Exists(path);
                File.WriteAllText(path, untilUtc.ToString("O", CultureInfo.InvariantCulture));
                // Kein Hit/Miss/Store-Zaehler: der Merker ist kein Behälter (F-M942).
                Pipeline.LogUtil.Normal(_logger,
                    neu ? "[Sub Scribe-Cache] miss marked \"{Key}\" until {Until} (F-M942)"
                        : "[Sub Scribe-Cache] miss extended to {Until} (F-M942)",
                    key, untilUtc);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
        }
    }

    /// <summary>
    /// F-M942: nimmt den Merker weg — sobald doch eine ZIP kommt, gilt die Quelle wieder als
    /// Auskunftgeberin und der nächste Versuch wird nicht durch einen alten Vermerk abgewuergt.
    /// </summary>
    /// <param name="key">Merker-Schluessel.</param>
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
                Delete(path, "a ZIP arrived (F-M942)");
            }
        }
    }

    private bool IsExpired(FileInfo info) =>
        _ttlDays > 0 && info.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-_ttlDays);

    /// <summary>
    /// Removes one entry by key — for an entry that is there but unusable (F-M787: a damaged entry is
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
            IndexSafe(() => Registry.CacheIndex.ForgetPath(path)); // F-M1091
            Removed++;
            Log("removed \"{File}\" — {Reason} (F-M767)", Path.GetFileName(path), reason);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Log("could not remove \"{File}\" — {Reason}: {Error} (F-M767)", Path.GetFileName(path), reason, ex.Message);
        }
    }
}
