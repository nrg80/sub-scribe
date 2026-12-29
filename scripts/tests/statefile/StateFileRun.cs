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
                Username = "konto@example.invalid",
                PostprocessMaxPages = 20000,
            };

            // 1) Ein Feld, das Jellyfin als xsi:nil geschrieben hat, überlebt den Neustart.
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

            // 1b) Ein Feld, das die Datei GAR NICHT kennt (Datei einer älteren Version), wird an seiner
            //     Deklarationsposition eingefügt und überlebt ebenfalls.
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

            // 2) Das Feld steht an seiner Deklarationsposition — nicht am Dateiende.
            var names = XDocument.Load(path).Root!.Elements().Select(e => e.Name.LocalName).ToList();
            int watermark = names.IndexOf("PostprocessWatermarkUtc");
            // UP-52: der Laufzeitdeckel ist weg — das naechste deklarierte Feld ist der Speicherbericht.
            int runtime = names.IndexOf("MemoryReportEnabled");
            Check(watermark >= 0 && (runtime < 0 || watermark < runtime),
                "UP-18: the new element lands before the members declared after it");

            // 3) Die alte Schreibweise (ans Ende anhängen) wird als Fehler erkannt — der Test kann also
            //    nicht grün werden, wenn die Positionierung wieder verloren geht.
            string appendPath = WriteExistingFile(dir, user);
            var doc = XDocument.Load(appendPath);
            doc.Root!.Add(new XElement("PostprocessWatermarkUtc", stamp.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ")));
            doc.Save(appendPath);
            Check(Load(appendPath).PostprocessWatermarkUtc == null,
                "UP-18: appending at the end of the file is exactly what used to lose the value");

            // 4) Ein bestehendes Feld wird weiter nur im Wert ersetzt; die Datei bleibt sonst gleich.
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

            // 5) Null-Werte werden nicht als leeres Element geschrieben.
            string nullPath = WriteExistingFile(dir, user);
            Plugin.PatchPluginStateFile(nullPath, new Dictionary<string, string?>
            {
                ["PostprocessWatermarkUtc"] = null,
            }, Order);
            Check(Load(nullPath).PostprocessWatermarkUtc == null,
                "UP-18: a null value leaves the field unset instead of writing it");

            // 6) UP-27: der Nachlauf hat keinen festen Anker mehr — ein Termin, letzter Auftrag gewinnt.
            string root = FindPluginRoot();
            string sched = File.ReadAllText(Path.Combine(root, "ScheduledTasks", "ScribeSchedulerCoordinator.cs"));
            string upload = File.ReadAllText(Path.Combine(root, "Pipeline", "UploadPipeline.cs"));
            string cfg = File.ReadAllText(Path.Combine(root, "Configuration", "PluginConfiguration.cs"));
            Check(sched.Contains("_postprocessArmUtc = fireAtUtc;", StringComparison.Ordinal),
                "UP-27: arming replaces the moment instead of comparing against it (last order wins)");
            Check(!sched.Contains("_postprocessDeferredUntil", StringComparison.Ordinal),
                "UP-27: the old lock-busy deferral field is gone — it only delayed a due anchor");
            Check(// CF-23: die Bindung bleibt — die Quelle kommt jetzt ueber ihre Faehigkeit (MainSearchUploadOn).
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
                  && page.Contains("case 'postprocess': return ['postpr.', 'postprocess'];", StringComparison.Ordinal)
                  && page.Contains("Postprocessing due", StringComparison.Ordinal) == false,
                "UP-27/RS-11: das bewaffnete Postprocessing steht als postprocess/postpr. in der Next-activities-Tabelle, nicht mehr als eigene Zeile");
            Check(sched.Contains("_postprocessArmUtc.ToString(\"O\", CultureInfo.InvariantCulture)", StringComparison.Ordinal)
                  && sched.Contains("ParseInstant(fields, \"postprocessDefer\")", StringComparison.Ordinal),
                "UP-27: the armed moment is persisted under the old field name and read back");

            // ---- LG-05: die zwei Download-Zeilen zeigen files/subs --------------------------------
            Console.WriteLine("LG-05: statistics show files/subs");
            string ent982 = File.ReadAllText(Path.Combine(root, "Data", "Entities.cs"));
            Check(ent982.Contains("public long DownloadedSubs { get; set; }", StringComparison.Ordinal)
                  && ent982.Contains("public long SeasonPackSubs { get; set; }", StringComparison.Ordinal),
                "LG-05: die Statistik-Zeile traegt die Sub-Zahl neben der Datei-Zahl");
            string delta982 = File.ReadAllText(Path.Combine(root, "Pipeline", "StatusCounterDelta.cs"));
            Check(delta982.Contains("downloadedSubs:", StringComparison.Ordinal)
                  && delta982.Contains("seasonPackSubs:", StringComparison.Ordinal),
                "LG-05: der Lauf reicht beide Zahlen an die Zeile weiter");
            string ctrl982 = File.ReadAllText(Path.Combine(root, "Api", "ScribeStatusController.cs"));
            Check(ctrl982.Contains("DownloadedSubs =", StringComparison.Ordinal)
                  && ctrl982.Contains("SeasonPackSubs =", StringComparison.Ordinal),
                "LG-05: die API liefert beide Zahlen (auch live waehrend eines Laufs)");
            string page982 = File.ReadAllText(Path.Combine(root, "Configuration", "configPage.html"));
            // LG-06: die vier Volumen-Zeilen sind zu EINER je Richtung geworden — die Pack-Zaehler
            // gehen in dieselbe Zeile ein, statt eine zweite Zeile mit derselben Groesse zu fuellen.
            Check(page982.Contains("'Subtitles downloaded (files/subs)'", StringComparison.Ordinal)
                  && page982.Contains("(s.Downloaded||0)+(s.SeasonPacksDownloaded||0)", StringComparison.Ordinal)
                  && page982.Contains("(s.DownloadedSubs||0)+(s.SeasonPackSubs||0)", StringComparison.Ordinal)
                  && !page982.Contains("'Season packs downloaded (files/subs)'", StringComparison.Ordinal),
                "LG-05/LG-06: die Seite zeigt files/subs, Pack und Einzel in einer Zeile");

            // ---- LG-03: kein Bestand bleibt beim Reset zurueck ------------------------------------
            Console.WriteLine("LG-03: the reset leaves no store behind");
            string reset983 = File.ReadAllText(Path.Combine(root, "Api", "ScribeReset.cs"));
            Check(reset983.Contains("AudioFitCache.Clear(dataDir)", StringComparison.Ordinal),
                "LG-03: der Voll-Reset loescht die Mess-Ablage des Tonabgleichs mit");
            Check(reset983.Contains("ClearPurgedItems(dataDir)", StringComparison.Ordinal)
                  && reset983.Contains("ClearQueueFile(dataDir)", StringComparison.Ordinal),
                "LG-03: purged-items.json und die Warteschlange gehen mit — die eine geloescht, die andere nicht mehr umbenannt");
            string audio983 = File.ReadAllText(Path.Combine(root, "Qa", "AudioFitCache.cs"));
            Check(audio983.Contains("public static bool Clear(string? dataFolder)", StringComparison.Ordinal),
                "LG-03: die Ablage bietet einen eigenen Loeschweg (PruneFile raeumt nur Abgelaufenes)");

            // ---- LG-05: jede Zahl der Statistik erreicht eine BESTEHENDE Datei -----------------
            // Der Defekt vom 12.12.2026: die Spalten standen im Modell, aber nicht in der
            // Nachzieh-Liste. Eine frische Datei hatte sie, die laufende nicht — und jedes SELECT
            // ueber das Modell scheiterte an "no such column", die Statistik blieb leer.
            Console.WriteLine("LG-05: every statistics column reaches an existing file");
            // Eine frische Datei legt EF aus dem Modell an; in eine BESTEHENDE kommt eine neue Spalte
            // ausschliesslich ueber die Nachzieh-Liste. Der Defekt vom 12.12.2026: die Spalten standen
            // im Modell, aber nicht in der Liste — die laufende Datei kannte sie nicht, jedes SELECT
            // scheiterte an "no such column", und die Statistik blieb leer.
            string dbSrc = File.ReadAllText(Path.Combine(root, "Data", "ScribeDbContext.cs"));
            Check(dbSrc.Contains("ADD COLUMN DownloadedSubs INTEGER", StringComparison.Ordinal)
                  && dbSrc.Contains("ADD COLUMN SeasonPackSubs INTEGER", StringComparison.Ordinal),
                "LG-05: beide Sub-Zahlen haben ihren Nachzieh-Befehl fuer bestehende Dateien");
            Check(dbSrc.Contains("PRAGMA table_info(status_stats)", StringComparison.Ordinal),
                "LG-05: der Nachzieh-Lauf fragt die vorhandenen Spalten vorher ab");

            // ---- LG-05: die Upload-Pack-Zeile nennt files/subs -----------------------------------
            Console.WriteLine("LG-05: the upload pack row names files and subs");
            string page985 = File.ReadAllText(Path.Combine(root, "Configuration", "configPage.html"));
            Check(page985.Contains("(s.SeasonPacksUploaded||0)", StringComparison.Ordinal)
                  && page985.Contains("(s.SeasonPackSubsUploaded||0)", StringComparison.Ordinal)
                  && page985.Contains("'Subtitles uploaded (files/subs)'", StringComparison.Ordinal),
                "LG-05/LG-06: die Upload-Zeile traegt Datei- und Sub-Zahl der Behaelter mit");
            string ent985 = File.ReadAllText(Path.Combine(root, "Data", "Entities.cs"));
            Check(ent985.Contains("public long SeasonPackSubsUploaded { get; set; }", StringComparison.Ordinal)
                  && File.ReadAllText(Path.Combine(root, "Data", "ScribeDbContext.cs"))
                      .Contains("ADD COLUMN SeasonPackSubsUploaded INTEGER", StringComparison.Ordinal),
                "LG-05: die Zahl steht im Modell UND im Nachzieh-Befehl fuer bestehende Dateien");

            // ---- LG-03: die Statistik wird frisch gelesen und sofort geschrieben -----------------
            Console.WriteLine("LG-03: the statistics are read fresh and written at once");
            string plg986 = File.ReadAllText(Path.Combine(root, "Plugin.cs"));
            Check(plg986.Contains("db.StatusStats.ReadFresh(\"status\")", StringComparison.Ordinal)
                  && !plg986.Contains("db.StatusStats.FindById(\"status\")", StringComparison.Ordinal),
                "LG-03: Lesen und Schreiben der Statistik gehen an der Zeilenkopie vorbei");
            Check(plg986.Contains("db.FlushPending(); // LG-03", StringComparison.Ordinal)
                  || (plg986.Split("FlushPending();").Length - 1) >= 2,
                "LG-03: Zaehler und Reset schieben ihren Schreibvorgang sofort auf die Platte");
            Check(plg986.Contains("statistics +{Up} up", StringComparison.Ordinal),
                "LG-03: der Lauf nennt Zuwachs und neuen Stand im Protokoll");

            Console.WriteLine($"statefile: {_checks} checks, {(_failed == 0 ? "all green" : _failed + " failed")}.");
            return _failed == 0 ? 0 : 1;
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
