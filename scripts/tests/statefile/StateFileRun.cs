// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// UP-18: a plugin-owned field that is NEW to an existing configuration file has to be inserted at its
// declared position. Jellyfin's XML serializer matches elements in declaration order; an element that
// sits behind a later-declared member is ignored on load, so the value survives until the next restart
// and then reads as unset. Measured 04.11.2026 on prod: the postprocessing watermark was written,
// worked for the rest of the session and was gone after a restart.

using System.Reflection;
using System.Xml.Linq;
using System.Xml.Serialization;
using Jellyfin.Plugin.SubScribe;
using Jellyfin.Plugin.SubScribe.Configuration;

namespace StateFileRun;

internal static class Program
{
    private static int _checks;
    private static int _failed;

    private static void Check(bool ok, string text)
    {
        _checks++;
        if (!ok)
        {
            _failed++;
            Console.WriteLine("  [FAIL] " + text);
        }
    }

    private static string[] Order => typeof(PluginConfiguration)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Select(p => p.Name)
        .ToArray();

    private static PluginConfiguration Load(string path)
    {
        using var stream = File.OpenRead(path);
        return (PluginConfiguration)new XmlSerializer(typeof(PluginConfiguration)).Deserialize(stream)!;
    }

    private static string WriteExistingFile(string dir, PluginConfiguration cfg)
    {
        string path = Path.Combine(dir, "Jellyfin.Plugin.SubdlSync.xml");
        using (var stream = File.Create(path))
        {
            new XmlSerializer(typeof(PluginConfiguration)).Serialize(stream, cfg);
        }

        return path;
    }

    /// <summary>Walks up from the test binary until the plugin project directory is found.</summary>
    private static string FindPluginRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs");
            if (File.Exists(candidate))
            {
                return Path.Combine(dir.FullName, "Jellyfin.Plugin.SubdlSync");
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("plugin root not found");
    }

    private static int Main()
    {
        string dir = Path.Combine(Path.GetTempPath(), "statefile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var user = new PluginConfiguration
            {
                Username = "accountId@example.invalid",
                PostprocessMaxPages = 20000,
            };

            // 1) A field that Jellyfin wrote as xsi:nil survives the restart.
            string path = WriteExistingFile(dir, user);
            var nilElement = XDocument.Load(path).Root!.Elements()
                .FirstOrDefault(e => e.Name.LocalName == "PostprocessWatermarkUtc");
            Check(nilElement != null && nilElement.Attribute(XName.Get("nil", "http://www.w3.org/2001/XMLSchema-instance")) != null,
                "UP-18: a nullable field sits in the file as xsi:nil, not missing");
            var stamp = new DateTime(2026, 11, 4, 12, 58, 7, DateTimeKind.Utc);
            Plugin.PatchPluginStateFile(path, new Dictionary<string, string?>
            {
                ["PostprocessWatermarkUtc"] = stamp.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ"),
            }, Order);
            var reloaded = Load(path);
            Check(reloaded.PostprocessWatermarkUtc?.ToUniversalTime() == stamp,
                "UP-18: a field new to the file is read back after a restart");
            Check(reloaded.Username == user.Username,
                "UP-18: a user field next to it is untouched");
            Check(reloaded.PostprocessMaxPages == 20000,
                "UP-18: a user field after it is untouched");

            // 1b) A field the file does not know at all (file of an older version) is inserted at its
            //     declared position and also survives.
            string absent = WriteExistingFile(dir, user);
            var absentDoc = XDocument.Load(absent);
            absentDoc.Root!.Elements().Where(e => e.Name.LocalName == "PostprocessWatermarkUtc").Remove();
            absentDoc.Save(absent);
            Check(!XDocument.Load(absent).Root!.Elements().Any(e => e.Name.LocalName == "PostprocessWatermarkUtc"),
                "UP-18: the fixture can start without the element at all");
            Plugin.PatchPluginStateFile(absent, new Dictionary<string, string?>
            {
                ["PostprocessWatermarkUtc"] = stamp.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ"),
            }, Order);
            Check(Load(absent).PostprocessWatermarkUtc?.ToUniversalTime() == stamp,
                "UP-18: an element the file does not know yet is inserted at its declared position");

            // 2) The field stands at its declared position — not at the end of the file.
            var names = XDocument.Load(path).Root!.Elements().Select(e => e.Name.LocalName).ToList();
            int watermark = names.IndexOf("PostprocessWatermarkUtc");
            // UP-52: the runtime cap is gone — the next declared field is the memory report.
            int runtime = names.IndexOf("MemoryReportEnabled");
            Check(watermark >= 0 && (runtime < 0 || watermark < runtime),
                "UP-18: the new element lands before the members declared after it");

            // 3) The old spelling (append at the end) is recognized as an error — so the test cannot
            //    turn green if the positioning is lost again.
            string appendPath = WriteExistingFile(dir, user);
            var doc = XDocument.Load(appendPath);
            doc.Root!.Add(new XElement("PostprocessWatermarkUtc", stamp.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ")));
            doc.Save(appendPath);
            Check(Load(appendPath).PostprocessWatermarkUtc == null,
                "UP-18: appending at the end of the file is exactly what used to lose the value");

            // 4) An existing field is still only replaced in value; the file otherwise stays the same.
            string existing = WriteExistingFile(dir, user);
            string before = File.ReadAllText(existing);
            Plugin.PatchPluginStateFile(existing, new Dictionary<string, string?>
            {
                ["Username"] = "zweit@example.invalid",
            }, Order);
            string after = File.ReadAllText(existing);
            Check(Load(existing).Username == "zweit@example.invalid", "UP-18: an existing field is replaced");
            Check(before.Length > 0 && after.Contains("<PostprocessMaxPages>20000</PostprocessMaxPages>", StringComparison.Ordinal),
                "UP-18: the rest of the document survives");

            // 5) Null values are not written as an empty element.
            string nullPath = WriteExistingFile(dir, user);
            Plugin.PatchPluginStateFile(nullPath, new Dictionary<string, string?>
            {
                ["PostprocessWatermarkUtc"] = null,
            }, Order);
            Check(Load(nullPath).PostprocessWatermarkUtc == null,
                "UP-18: a null value leaves the field unset instead of writing it");

            // 6) UP-27: the tail has no fixed anchor any more — one appointment, last order wins.
            string root = FindPluginRoot();
            string sched = File.ReadAllText(Path.Combine(root, "ScheduledTasks", "ScribeSchedulerCoordinator.cs"));
            string upload = File.ReadAllText(Path.Combine(root, "Pipeline", "UploadPipeline.cs"));
            string cfg = File.ReadAllText(Path.Combine(root, "Configuration", "PluginConfiguration.cs"));
            Check(sched.Contains("_postprocessArmUtc = fireAtUtc;", StringComparison.Ordinal),
                "UP-27: arming replaces the moment instead of comparing against it (last order wins)");
            Check(!sched.Contains("_postprocessDeferredUntil", StringComparison.Ordinal),
                "UP-27: the old lock-busy deferral field is gone — it only delayed a due anchor");
            Check(// CF-23: the binding stays — the source now comes via its capability (MainSearchUploadOn).
                sched.Contains("Sources.SourceRegistry.MainSearchUploadOn(config) && _postprocessArmUtc != DateTime.MinValue", StringComparison.Ordinal),
                "UP-27: the fire needs upload enabled and an armed moment, nothing else");
            Check(!sched.Contains("RandomPostprocessTime", StringComparison.Ordinal)
                  && !sched.Contains("UploadPostprocessInterval", StringComparison.Ordinal)
                  && !sched.Contains("PostprocessMinSpacingHours", StringComparison.Ordinal),
                "UP-27: no fixed anchor, no diced day+time, no minimum spacing left in the scheduler");
            Check(upload.Contains("ArmUploadPostprocessing(", StringComparison.Ordinal)
                  && upload.Contains("if (summary.StopRequested)", StringComparison.Ordinal),
                "UP-27: a normal run end arms it, a user stop goes the other way");
            Check(cfg.Contains("public int UploadPostprocessDelayMinutes { get; set; } = 30;", StringComparison.Ordinal),
                "UP-27: the delay is 30 minutes by default");
            Check(sched.Contains("if (delay <= 0)", StringComparison.Ordinal)
                  && sched.Contains("delay is 0 — the postprocessing is inactive", StringComparison.Ordinal),
                "UP-27: delay 0 is inactive — nothing is armed, and an open order is cancelled");
            Check(sched.Contains("if (delay > 1440)", StringComparison.Ordinal),
                "UP-27: the range is capped at 1440 minutes");
            Check(sched.Contains("public void CancelUploadPostprocessing(", StringComparison.Ordinal)
                  && upload.Contains("CancelUploadPostprocessing(\"upload run started\")", StringComparison.Ordinal),
                "UP-27: an open order is cancelled when the upload run starts");
            Check(upload.Contains("CancelUploadPostprocessing(\n                    $\"upload run stopped by the user", StringComparison.Ordinal),
                "UP-27: a user stop CANCELS the scheduled postprocessing run (operator order 02.11.2026)");
            Check(sched.Contains("public DateTime? GetUploadPostprocessDue()", StringComparison.Ordinal),
                "UP-27: the armed moment is readable for the status line");
            string ctrl = File.ReadAllText(Path.Combine(root, "Api", "ScribeStatusController.cs"));
            Check(ctrl.Contains("PostprocessDue = postprocessDue?", StringComparison.Ordinal)
                  && ctrl.Contains("workerFires.Remove(\"SubDLPostprocessTask\")", StringComparison.Ordinal),
                "UP-27: the moment rides on its own field — the worker row is not painted yellow forever");
            string page = File.ReadAllText(Path.Combine(root, "Configuration", "configPage.html"));
            Check(page.Contains("id=\"RecoveryFiresLine\"", StringComparison.Ordinal)
                  && page.Contains("case 'postprocess': return ['Postproc', 'Postproc'];", StringComparison.Ordinal)
                  && page.Contains("Postprocessing due", StringComparison.Ordinal) == false,
                "UP-27/RS-11: the armed postprocessing stands as Postproc in the next-activities table, no longer as its own row");
            Check(sched.Contains("_postprocessArmUtc.ToString(\"O\", CultureInfo.InvariantCulture)", StringComparison.Ordinal)
                  && sched.Contains("ParseInstant(fields, \"postprocessDefer\")", StringComparison.Ordinal),
                "UP-27: the armed moment is persisted under the old field name and read back");

            // ---- LG-05: the two download rows show files/subs --------------------------------
            Console.WriteLine("LG-05: statistics show files/subs");
            string ent982 = File.ReadAllText(Path.Combine(root, "Data", "Entities.cs"));
            Check(ent982.Contains("public long DownloadedSubs { get; set; }", StringComparison.Ordinal)
                  && ent982.Contains("public long SeasonPackSubs { get; set; }", StringComparison.Ordinal),
                "LG-05: the statistics row carries the sub count next to the file-entry count");
            string delta982 = File.ReadAllText(Path.Combine(root, "Pipeline", "StatusCounterDelta.cs"));
            Check(delta982.Contains("downloadedSubs:", StringComparison.Ordinal)
                  && delta982.Contains("seasonPackSubs:", StringComparison.Ordinal),
                "LG-05: the run passes both numbers to the row");
            string ctrl982 = File.ReadAllText(Path.Combine(root, "Api", "ScribeStatusController.cs"));
            Check(ctrl982.Contains("DownloadedSubs =", StringComparison.Ordinal)
                  && ctrl982.Contains("SeasonPackSubs =", StringComparison.Ordinal),
                "LG-05: the API delivers both numbers (also live during a run)");
            string page982 = File.ReadAllText(Path.Combine(root, "Configuration", "configPage.html"));
            // LG-06: the four volume rows have become ONE per direction — the pack counters
            // go into the same row instead of filling a second row of the same size.
            Check(page982.Contains("'Subtitles downloaded (files/subs)'", StringComparison.Ordinal)
                  && page982.Contains("(s.Downloaded||0)+(s.SeasonPacksDownloaded||0)", StringComparison.Ordinal)
                  && page982.Contains("(s.DownloadedSubs||0)+(s.SeasonPackSubs||0)", StringComparison.Ordinal)
                  && !page982.Contains("'Season packs downloaded (files/subs)'", StringComparison.Ordinal),
                "LG-05/LG-06: the page shows files/subs, pack and single in one row");

            // ---- LG-03: no store remains after the reset ------------------------------------
            Console.WriteLine("LG-03: the reset leaves no store behind");
            string reset983 = File.ReadAllText(Path.Combine(root, "Api", "ScribeReset.cs"));
            Check(reset983.Contains("AudioFitCache.Clear(dataDir)", StringComparison.Ordinal),
                "LG-03: the full reset also deletes the audio-fit measurement cache");
            Check(reset983.Contains("ClearPurgedItems(dataDir)", StringComparison.Ordinal)
                  && reset983.Contains("ClearQueueFile(dataDir)", StringComparison.Ordinal),
                "LG-03: purged-items.json and the queue go with it — one deleted, the other no longer renamed");
            string audio983 = File.ReadAllText(Path.Combine(root, "Qa", "AudioFitCache.cs"));
            Check(audio983.Contains("public static bool Clear(string? dataFolder)", StringComparison.Ordinal),
                "LG-03: the cache offers its own deletion path (PruneFile only cleans up expired)");

            // ---- LG-05: every statistics number reaches an EXISTING file -----------------
            // The defect from 12.12.2026: the columns were in the model but not in the
            // migration list. A fresh file had them, the running one did not — and every SELECT
            // over the model failed with "no such column", the statistics stayed empty.
            Console.WriteLine("LG-05: every statistics column reaches an existing file");
            // A fresh file creates EF from the model; into an EXISTING one a new column
            // comes exclusively via the migration list. The defect from 12.12.2026: the columns were
            // in the model but not in the list — the running file did not know them, every SELECT
            // failed with "no such column", and the statistics stayed empty.
            string dbSrc = File.ReadAllText(Path.Combine(root, "Data", "ScribeDbContext.cs"));
            Check(dbSrc.Contains("ADD COLUMN DownloadedSubs INTEGER", StringComparison.Ordinal)
                  && dbSrc.Contains("ADD COLUMN SeasonPackSubs INTEGER", StringComparison.Ordinal),
                "LG-05: both sub counts have their migration command for existing files");
            Check(dbSrc.Contains("PRAGMA table_info(status_stats)", StringComparison.Ordinal),
                "LG-05: the migration run queries the existing columns beforehand");

            // ---- LG-05: the upload pack row names files/subs -----------------------------------
            Console.WriteLine("LG-05: the upload pack row names files and subs");
            string page985 = File.ReadAllText(Path.Combine(root, "Configuration", "configPage.html"));
            Check(page985.Contains("(s.SeasonPacksUploaded||0)", StringComparison.Ordinal)
                  && page985.Contains("(s.SeasonPackSubsUploaded||0)", StringComparison.Ordinal)
                  && page985.Contains("'Subtitles uploaded (files/subs)'", StringComparison.Ordinal),
                "LG-05/LG-06: the upload row carries the file-entry and sub count of the containers");
            string ent985 = File.ReadAllText(Path.Combine(root, "Data", "Entities.cs"));
            Check(ent985.Contains("public long SeasonPackSubsUploaded { get; set; }", StringComparison.Ordinal)
                  && File.ReadAllText(Path.Combine(root, "Data", "ScribeDbContext.cs"))
                      .Contains("ADD COLUMN SeasonPackSubsUploaded INTEGER", StringComparison.Ordinal),
                "LG-05: the number is in the model AND in the migration command for existing files");

            // ---- LG-03: the statistics are read fresh and written at once -----------------
            Console.WriteLine("LG-03: the statistics are read fresh and written at once");
            string plg986 = File.ReadAllText(Path.Combine(root, "Plugin.cs"));
            Check(plg986.Contains("db.StatusStats.ReadFresh(\"status\")", StringComparison.Ordinal)
                  && !plg986.Contains("db.StatusStats.FindById(\"status\")", StringComparison.Ordinal),
                "LG-03: reading and writing the statistics bypass the row copy");
            Check(plg986.Contains("db.FlushPending(); // LG-03", StringComparison.Ordinal)
                  || (plg986.Split("FlushPending();").Length - 1) >= 2,
                "LG-03: counters and reset push their write operation to disk at once");
            Check(plg986.Contains("statistics +{Up} up", StringComparison.Ordinal),
                "LG-03: the run names increase and new value in the log");

            Console.WriteLine($"statefile: {_checks} checks, {(_failed == 0 ? "all green" : _failed + " failed")}.");
            return _failed == 0 ? 0 : 1;
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
