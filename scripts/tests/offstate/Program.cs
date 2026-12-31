
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Api.Endpoints;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Registry;
using Jellyfin.Plugin.SubScribe.Sources;
using Jellyfin.Plugin.SubScribe.Sources.Os;
using Jellyfin.Plugin.SubScribe.Sources.Subf2m;
using Jellyfin.Plugin.SubScribe.Sources.Subsource;
using Jellyfin.Plugin.SubScribe.Sources.Wyzie;
using Jellyfin.Plugin.SubScribe.Sources.Yts;
using Jellyfin.Plugin.SubScribe.Sources.Addic7ed;

// T158 / LG-17 (operator order 19.10.2026): a worker that cannot start reads "off".
// The conditions are the code's own hard refusals, so they are driven through the REAL gate.
string root = ScribeRepoPaths.Root;
int f = 0;

// The fourth source keeps its two direction switches in its OWN file (ST-28), not in the
// plugin configuration. For the checks here "all off" therefore means: ITS switch is off —
// to achieve this, SourceSwitches points to a temporary directory with an os.json that disables both directions.
// Without this line the download direction would stay on, because the fourth source starts with default ON
// and thus overrides the statement "switch off = worker off."
string schalterDir = Path.Combine(Path.GetTempPath(), "offstate-os-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(schalterDir);
SourceSettingsFile.Save(schalterDir, OsEngine.SourceKey, OsEngine.Declared, new Dictionary<string, string>
{
    [SourceSwitches.DownloadField] = "false",
    [SourceSwitches.UploadField] = "false",
});

// Same for the fifth source: it also keeps its direction switches in its own file and
// starts with default ON — without this entry "all off" would be a half statement.
SourceSettingsFile.Save(schalterDir, SubsourceEngine.SourceKey, SubsourceEngine.Declared, new Dictionary<string, string>
{
    [SourceSwitches.DownloadField] = "false",
    [SourceSwitches.UploadField] = "false",
});

// And for the sixth source: subf2m.co starts like the others with default ON (download on,
// packs on) — without its own entry "all off" would also be a half statement here.
SourceSettingsFile.Save(schalterDir, Subf2mEngine.SourceKey, Subf2mEngine.Declared, new Dictionary<string, string>
{
    [SourceSwitches.DownloadField] = "false",
    [SourceSwitches.UploadField] = "false",
});

// And for the seventh source: wyzie.io starts with default ON (download on, four free libraries
// on) — without its own entry "all off" would also be a half statement here.
SourceSettingsFile.Save(schalterDir, WyzieEngine.SourceKey, WyzieEngine.Declared, new Dictionary<string, string>
{
    [SourceSwitches.DownloadField] = "false",
    [SourceSwitches.UploadField] = "false",
});

// And for the eighth source: yts-subs.com starts with default ON (download only) — without its own
// entry "all off" would also be a half statement here.
SourceSettingsFile.Save(schalterDir, YtsEngine.SourceKey, YtsEngine.Declared, new Dictionary<string, string>
{
    [SourceSwitches.DownloadField] = "false",
    [SourceSwitches.UploadField] = "false",
});

// And for the ninth source: addic7ed.com starts with default ON (download only) — without its own
// entry "all off" would also be a half statement here (SR-29).
SourceSettingsFile.Save(schalterDir, Addic7edEngine.SourceKey, Addic7edEngine.Declared, new Dictionary<string, string>
{
    [SourceSwitches.DownloadField] = "false",
    [SourceSwitches.UploadField] = "false",
});
SourceSwitches.DataFolder = () => schalterDir;

const string DL = WorkerRunRegistry.DownloadWorkerKey;   // SubdlSyncDownloadTask
const string UL = WorkerRunRegistry.UploadWorkerKey;     // SubdlSyncUploadTask
const string PP = WorkerOffState.PostprocessWorkerKey;   // SubDLPostprocessTask
const string LI = WorkerRunRegistry.LibraryIdsWorkerKey;   // ScribeLibraryIdsWorker (TM-27)
const string SD = WorkerRunRegistry.SeederKey;           // SubDLSeeder (TM-28)

static PluginConfiguration Ready()
{
    var c = new PluginConfiguration();
    c.Username = "u"; c.Password = "p"; c.ApiKey = "k"; c.TmdbApiKey = "t";
    c.DownloadEnabled = true;
    c.UploadEnabled = true;
    c.SelectedLibraries = new System.Collections.Generic.List<string> { "Movies" };
    c.DownloadLanguages = "EN, DE";
    return c;
}

// --- the happy case paints nothing grey -------------------------------------
var ok = Ready();
Check("ready download is NOT off", !WorkerOffState.Applies(DL, ok));
Check("ready upload is NOT off", !WorkerOffState.Applies(UL, ok));
Check("ready postprocessing is NOT off", !WorkerOffState.Applies(PP, ok));

// TM-27: the library id correction worker is opt-in and default off.
Check("library ids off by default", WorkerOffState.Applies(LI, ok));
Check("library ids on when the toggle is enabled", !WorkerOffState.Applies(LI, Mutate(c => c.CorrectLibraryIdsEnabled = true)));

// TM-28: the seeder is off only when both directions are off AND the id correction worker is off.
Check("seeder off when both directions and id correction are off", WorkerOffState.Applies(SD, Mutate(c => { c.DownloadEnabled = false; c.TvSubtitlesDownloadEnabled = false; c.MovieSubtitlesDownloadEnabled = false; c.UploadEnabled = false; c.CorrectLibraryIdsEnabled = false; })));
Check("seeder stays on while id correction is enabled even if both directions are off", !WorkerOffState.Applies(SD, Mutate(c => { c.DownloadEnabled = false; c.TvSubtitlesDownloadEnabled = false; c.MovieSubtitlesDownloadEnabled = false; c.UploadEnabled = false; c.CorrectLibraryIdsEnabled = true; })));
Check("seeder stays on as soon as one direction is on", !WorkerOffState.Applies(SD, Mutate(c => { c.DownloadEnabled = true; c.UploadEnabled = false; c.CorrectLibraryIdsEnabled = false; })));

// TM-28: AnyCycleEnabled is the single gate for starting a cycle.
Check("a cycle has a reason when ids are on and both directions are off", Mutate(c => { c.DownloadEnabled = false; c.TvSubtitlesDownloadEnabled = false; c.MovieSubtitlesDownloadEnabled = false; c.UploadEnabled = false; c.CorrectLibraryIdsEnabled = true; }).AnyCycleEnabled);
Check("a cycle has no reason when everything including ids is off", !Mutate(c => { c.DownloadEnabled = false; c.TvSubtitlesDownloadEnabled = false; c.MovieSubtitlesDownloadEnabled = false; c.UploadEnabled = false; c.CorrectLibraryIdsEnabled = false; }).AnyCycleEnabled);

// --- download: four independent hard stops ----------------------------------
// TM-14: "all off" also requires the third source's switch — it is on in the unset case.
Check("download off when the toggle is off", Off(DL, c =>
{
    c.DownloadEnabled = false;
    c.TvSubtitlesDownloadEnabled = false;
    c.MovieSubtitlesDownloadEnabled = false;
}));
Check("download off when no library is selected", Off(DL, c => c.SelectedLibraries.Clear()));
Check("download off when the language list is empty", Off(DL, c => c.DownloadLanguages = "  , ,"));
Check("download off when the MANDATORY credential is missing — and NOT for a missing SubDL key, because tvsubtitles still runs (TM-01)",
    Off(DL, c => c.TmdbApiKey = "") && !Off(DL, c => c.ApiKey = " "));

// --- upload: three hard stops, and NO language condition --------------------
Check("upload off when the toggle is off", Off(UL, c => c.UploadEnabled = false));
Check("upload off when no library is selected", Off(UL, c => c.SelectedLibraries.Clear()));
Check("upload off when a credential is missing", Off(UL, c => c.TmdbApiKey = ""));
Check("upload IGNORES the download language list — it has none", !WorkerOffState.Applies(UL, Mutate(c => c.DownloadLanguages = "")));

// --- postprocessing: bound to upload, not to libraries ----------------------
Check("postprocessing off when upload is off", Off(PP, c => c.UploadEnabled = false));
// UP-27: there is no cadence left — the worker is off exactly when the upload direction is off.
Check("postprocessing is never off while upload runs", !Off(PP, _ => { }));
Check("postprocessing stays ON when no library is selected — it reads /user/mySubtitles",
    !WorkerOffState.Applies(PP, Mutate(c => c.SelectedLibraries.Clear())));

// --- CF-13: the switches are separate per provider and direction -----------------
// The legacy value only answers while the provider switch is unset (null). Exactly this
// order makes the change without migration correct: a file from before the split
// continues to mean what it meant.
Check("SubDL-Download follows the provider switch when it is set",
    !Mutate(c => { c.DownloadEnabled = true; c.SubdlDownloadEnabled = false; }).IsDownloadEnabled(SubtitleProvider.Subdl));
Check("SubDL-Download stays on even when the legacy value is off — the new switch wins",
    Mutate(c => { c.DownloadEnabled = false; c.SubdlDownloadEnabled = true; }).IsDownloadEnabled(SubtitleProvider.Subdl));
Check("the legacy value answers while the provider switch is unset",
    !Mutate(c => { c.DownloadEnabled = false; c.SubdlDownloadEnabled = null; }).IsDownloadEnabled(SubtitleProvider.Subdl)
    && Mutate(c => { c.DownloadEnabled = true; c.SubdlDownloadEnabled = null; }).IsDownloadEnabled(SubtitleProvider.Subdl));
Check("SubDL-Upload follows the provider switch when it is set",
    !Mutate(c => { c.UploadEnabled = true; c.SubdlUploadEnabled = false; }).IsUploadEnabled(SubtitleProvider.Subdl));
Check("the legacy upload value answers while the provider switch is unset",
    !Mutate(c => { c.UploadEnabled = false; c.SubdlUploadEnabled = null; }).IsUploadEnabled(SubtitleProvider.Subdl));
// CF-13: tvsubtitles.net has switches but no provider — both directions are off,
// no matter what the configuration says, and the reason is named instead of silent.
// TM-11: the second source is wired in — its switch now applies, per direction.
Check("the tvsubtitles switch toggles both directions singleResult",
    Mutate(c => { c.TvSubtitlesDownloadEnabled = true; c.TvSubtitlesUploadEnabled = false; }).IsDownloadEnabled(SubtitleProvider.TvSubtitles)
    && !Mutate(c => { c.TvSubtitlesDownloadEnabled = true; c.TvSubtitlesUploadEnabled = false; }).IsUploadEnabled(SubtitleProvider.TvSubtitles)
    && Mutate(c => { c.TvSubtitlesDownloadEnabled = false; c.TvSubtitlesUploadEnabled = true; }).IsUploadEnabled(SubtitleProvider.TvSubtitles)
    && !Mutate(c => { c.TvSubtitlesDownloadEnabled = false; c.TvSubtitlesUploadEnabled = true; }).IsDownloadEnabled(SubtitleProvider.TvSubtitles));
Check("tvsubtitles names its limits, SubDL has none to name",
    PluginConfiguration.MissingProviderReason(SubtitleProvider.TvSubtitles) is { Length: > 20 }
    && PluginConfiguration.MissingProviderReason(SubtitleProvider.Subdl) is null);
Check("both sources are providers (TM-11: tvsubtitles is wired in)",
    PluginConfiguration.HasProvider(SubtitleProvider.TvSubtitles)
    && PluginConfiguration.HasProvider(SubtitleProvider.Subdl));
// CF-13 (user decision 15.11.2026: "enable tvst download as download default, upload
// default disabled"): the two tvst directions fall OPPOSITELY in the null case.
// Download is default ON, upload stays default OFF, and an explicitly set false must
// still mean OFF — the default only answers while nothing has been written.
Check("without a set switch the tvst-DOWNLOAD is on, even when the legacy value is off",
    Mutate(c => { c.DownloadEnabled = false; c.UploadEnabled = false; }).IsDownloadEnabled(SubtitleProvider.TvSubtitles),
    "CF-13: null → Download AN");
Check("an explicitly switched-off tvst download stays off",
    !Mutate(c => { c.DownloadEnabled = true; c.UploadEnabled = true; c.TvSubtitlesDownloadEnabled = false; }).IsDownloadEnabled(SubtitleProvider.TvSubtitles),
    "CF-13: false → Download OFF, the default does not override a decision");
Check("without a set switch the tvst-UPLOAD stays off, even when the legacy value is on",
    !Mutate(c => { c.DownloadEnabled = true; c.UploadEnabled = true; }).IsUploadEnabled(SubtitleProvider.TvSubtitles),
    "CF-13: null → Upload AUS (unveraendert)");

// TM-14 (user order 15.11.2026: "Third source. Only series go to tv show and movies to
// moviesubtitles."): the third source has its own switches, and they fall like tvst —
// Download ON in the unset case, Upload OFF. A stored false stays OFF; the legacy switch
// (DownloadEnabled/UploadEnabled) belongs to SubDL and does NOT answer here.
Check("without a set switch the moviesubtitles-DOWNLOAD is on, the upload is off",
    Mutate(c => { c.DownloadEnabled = true; c.UploadEnabled = true; }).IsDownloadEnabled(SubtitleProvider.MovieSubtitles)
    && !Mutate(c => { c.DownloadEnabled = true; c.UploadEnabled = true; }).IsUploadEnabled(SubtitleProvider.MovieSubtitles),
    "TM-14: null → Download ON, Upload OFF");
Check("an explicitly switched-off moviesubtitles download stays off",
    !Mutate(c => { c.DownloadEnabled = true; c.MovieSubtitlesDownloadEnabled = false; }).IsDownloadEnabled(SubtitleProvider.MovieSubtitles)
    && Mutate(c => { c.DownloadEnabled = false; c.MovieSubtitlesDownloadEnabled = true; }).IsDownloadEnabled(SubtitleProvider.MovieSubtitles),
    "TM-14: false → OFF, true beats the legacy switch");
Check("the legacy switch alone does NOT turn moviesubtitles off",
    Mutate(c => { c.DownloadEnabled = false; c.UploadEnabled = false; }).IsDownloadEnabled(SubtitleProvider.MovieSubtitles)
    && Mutate(c => { c.UploadEnabled = true; c.MovieSubtitlesUploadEnabled = true; }).IsUploadEnabled(SubtitleProvider.MovieSubtitles),
    "TM-14: the legacy value belongs to SubDL");
// TM-14 (stage 2b): the third source's upload path EXISTS now (endpoint wired), but it
// is locked: the switch falls off in the unset case, and a stored true is the only
// way to arm it — until the site's language mapping is occupied, it stays off.
Check("the third SourceInfo has an upload path, but its switch is off without a decision",
    PluginConfiguration.HasProvider(SubtitleProvider.MovieSubtitles)
    && SubtitleEndpointCatalog.HasUploadPath(SubtitleProvider.MovieSubtitles)
    && !Mutate(c => { c.UploadEnabled = true; c.DownloadEnabled = true; }).IsUploadEnabled(SubtitleProvider.MovieSubtitles)
    && Mutate(c => { c.MovieSubtitlesUploadEnabled = true; }).IsUploadEnabled(SubtitleProvider.MovieSubtitles),
    "TM-14: the path is built, the switch stays off until the language mapping is occupied");

// TM-14 (Operator-Klarstellung 15.11.2026: „Seperate into subdl and tvst. Tvst is splitted into tvst
// and moviesub itself"): the order sorts TWO sources — SubDL and the tvst family — and the
// family resolves to its address by media type. Therefore the setting has two values, and in
// EVERY media type exactly two sources stand in the question order.
Check("the order has two values and sorts the family, not its addresses",
    Enum.GetValues<PluginConfiguration.DownloadSourceOrder>().Length == 2
    && SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: true)
        .SequenceEqual(new[] { SubtitleProvider.TvSubtitles, SubtitleProvider.Subdl })
    && SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: false)
        .SequenceEqual(new[] { SubtitleProvider.MovieSubtitles, SubtitleProvider.Subdl }),
    "TM-14: tvst first = the media-type address first, then SubDL");

Check("the family is ONE SourceInfo with two addresses, and the media type chooses the address",
    SourceOrder.FamilyPage(isSeries: true) == SubtitleProvider.TvSubtitles
    && SourceOrder.FamilyPage(isSeries: false) == SubtitleProvider.MovieSubtitles
    && SourceOrder.InFamily(SubtitleProvider.TvSubtitles)
    && SourceOrder.InFamily(SubtitleProvider.MovieSubtitles)
    && !SourceOrder.InFamily(SubtitleProvider.Subdl)
    && SourceOrder.FamilyFirst(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst)
    && !SourceOrder.FamilyFirst(PluginConfiguration.DownloadSourceOrder.SubdlFirst),
    "TM-14: two addresses, one SourceInfo");

// --- the lamps are NOT repainted (operator: note it, do not grey the row) ---
var gate = Mutate(c => c.UploadEnabled = false);
Check("the lamp override is gone from the registry", typeof(WorkerRunRegistry.Outcome).GetField("Off") == null);
Check("no PaintsOff decision remains", typeof(WorkerOffState).GetMethod("PaintsOff") == null);

// --- a runnable direction whose refetch rhythm is Manual ---------------------
Check("download is not manual on the default rhythm", !WorkerOffState.IsManualOnly(DL, Mutate(c => { })));
Check("download manual when the refetch rhythm is Manual",
    WorkerOffState.IsManualOnly(DL, Mutate(c => c.RefetchInterval = UpdateInterval.Manual))
    && WorkerOffState.IsManualOnly(UL, Mutate(c => c.RefetchInterval = UpdateInterval.Manual)));
Check("download manual on the legacy UpdateInterval.Never",
    WorkerOffState.IsManualOnly(DL, Mutate(c => c.RefetchInterval = UpdateInterval.Never)));
Check("OnArrival is NOT manual - arrivals start the pipeline",
    !WorkerOffState.IsManualOnly(DL, Mutate(c => c.RefetchInterval = UpdateInterval.OnArrival))
    && !WorkerOffState.IsManualOnly(UL, Mutate(c => c.RefetchInterval = UpdateInterval.OnArrival)));
Check("a scheduled rhythm is NOT manual",
    !WorkerOffState.IsManualOnly(DL, Mutate(c => c.RefetchInterval = UpdateInterval.Daily))
    && !WorkerOffState.IsManualOnly(UL, Mutate(c => c.RefetchInterval = UpdateInterval.Monthly)));
Check("manual needs a runnable direction - upload off is off, not manual",
    WorkerOffState.Applies(UL, Mutate(c => { c.UploadEnabled = false; c.RefetchInterval = UpdateInterval.Manual; })));
Check("download manual and off are mutually exclusive by construction",
    WorkerOffState.Applies(DL, Mutate(c => { c.DownloadEnabled = false; c.TvSubtitlesDownloadEnabled = false; c.MovieSubtitlesDownloadEnabled = false; c.RefetchInterval = UpdateInterval.Manual; }))
    && WorkerOffState.IsManualOnly(DL, Mutate(c => { c.DownloadEnabled = false; c.TvSubtitlesDownloadEnabled = false; c.MovieSubtitlesDownloadEnabled = false; c.RefetchInterval = UpdateInterval.Manual; })));
// CF-13: the legacy switch alone no longer turns the direction off — the tvst download is
// on in the null case. This exact sequence is recorded here so it does not appear as a regression.
Check("Download legacy off + tvst unset = direction stays on (CF-13)",
    !WorkerOffState.Applies(DL, Mutate(c => c.DownloadEnabled = false)),
    "the tvst download default carries the direction");

// The fourth source holds the direction the same way: its switch lives in its own file, and as long
// as it is OFF it does not keep the download direction alive — when ON, it does (source default).
string osAn = Path.Combine(Path.GetTempPath(), "offstate-os-an-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(osAn);
SourceSettingsFile.Save(osAn, OsEngine.SourceKey, OsEngine.Declared, new Dictionary<string, string>
{
    [SourceSwitches.DownloadField] = "true",
});
SourceSwitches.DataFolder = () => osAn;
bool richtungMitVierter = Mutate(c =>
{
    c.DownloadEnabled = false;
    c.TvSubtitlesDownloadEnabled = false;
    c.MovieSubtitlesDownloadEnabled = false;
}).AnyDownloadEnabled;
SourceSwitches.DataFolder = () => schalterDir;
Check(
    "the fourth SourceInfo decides the direction with it: its switch on keeps it alive, its switch off lets it rest",
    richtungMitVierter && !Mutate(c =>
    {
        c.DownloadEnabled = false;
        c.TvSubtitlesDownloadEnabled = false;
        c.MovieSubtitlesDownloadEnabled = false;
    }).AnyDownloadEnabled,
    "os an → Richtung an=" + richtungMitVierter);

// --- the maintenance workers say MANUAL, not off -----------------------------
const string DB = WorkerOffState.DatabaseWorkerKey;
const string OS = WorkerOffState.OshashWorkerKey;

Check("database refresh is not manual by default", !WorkerOffState.IsManualOnly(DB, Mutate(c => { })));
Check("database refresh manual on PruneMode.Manual", WorkerOffState.IsManualOnly(DB, Mutate(c => c.PruneMode = PruneMode.Manual)));
Check("database refresh manual on the legacy PruneMode.Never", WorkerOffState.IsManualOnly(DB, Mutate(c => c.PruneMode = PruneMode.Never)));
Check("database refresh NOT manual on Weekly/Monthly/Yearly",
    !WorkerOffState.IsManualOnly(DB, Mutate(c => c.PruneMode = PruneMode.Weekly))
    && !WorkerOffState.IsManualOnly(DB, Mutate(c => c.PruneMode = PruneMode.Monthly))
    && !WorkerOffState.IsManualOnly(DB, Mutate(c => c.PruneMode = PruneMode.Yearly)));
Check("oshash refresh manual on OshashRefreshMode.Manual", WorkerOffState.IsManualOnly(OS, Mutate(c => c.OshashRefresh = OshashRefreshMode.Manual)));
Check("oshash refresh manual on the legacy OshashRefreshMode.Never", WorkerOffState.IsManualOnly(OS, Mutate(c => c.OshashRefresh = OshashRefreshMode.Never)));
Check("oshash refresh NOT manual on Monthly", !WorkerOffState.IsManualOnly(OS, Mutate(c => c.OshashRefresh = OshashRefreshMode.Monthly)));
// UP-27: no cadence means nothing to call "manual" either — the order comes from the upload run.
Check("postprocessing is never reported as manual", !WorkerOffState.IsManualOnly(PP, Mutate(_ => { })));
Check("postprocessing is never reported off while upload is on", !WorkerOffState.Applies(PP, Mutate(_ => { })));
Check("a manual worker is NEVER reported as off (manual runs still work)",
    !WorkerOffState.Applies(DB, Mutate(c => c.PruneMode = PruneMode.Manual))
    && !WorkerOffState.Applies(OS, Mutate(c => c.OshashRefresh = OshashRefreshMode.Manual)));
Check("postprocessing is off in the gate when upload is off (UP-27: the switch is all that is left)",
    WorkerOffState.Applies(PP, Mutate(c => c.UploadEnabled = false)));

// --- the language parse matches the download pipeline's ---------------------
var parsed = WorkerOffState.ParseTargetLanguages(" en, de ,EN,,");
Check("the language parse trims, upper-cases and dedupes", parsed.Count == 2 && parsed.Contains("EN") && parsed.Contains("DE"),
    string.Join("/", parsed));
Check("a blank language value yields no languages", WorkerOffState.ParseTargetLanguages(" \t ").Count == 0);
Check("a null language value yields no languages", WorkerOffState.ParseTargetLanguages(null).Count == 0);

// --- a null configuration never paints a lamp -------------------------------
Check("no configuration: no statement, no off", !WorkerOffState.Applies(DL, null) && !WorkerOffState.Applies(PP, null));

// --- the other workers keep their palette ----------------------------------
foreach (var other in new[] { "ScribeAutoSyncTask", "ScribeDatabaseRefreshTask", "ScribeOshashRefreshTask" })
{
    Check($"'{other}' is not covered by the off rule", !WorkerOffState.Applies(other, Mutate(c => { c.DownloadEnabled = false; c.UploadEnabled = false; c.SelectedLibraries.Clear(); })));
}

// --- wiring on the source ---------------------------------------------------
string ctl = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"));
Check("the worker endpoint no longer carries an off block of its own", !ctl.Contains("Off = new"));
Check("the endpoint does NOT repaint an outcome", !ctl.Contains("Outcome = off ?"));
Check("the endpoint does NOT hide a pending fire", !ctl.Contains("Deferred = !off"));
Check("the endpoint keeps the stored detail", !ctl.Contains("Detail = off ?"));

string page = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
Check("the off note rides on the DEFERRAL line, not on a line of its own",
    page.Contains("var deferLine = document.querySelector('#ScribeLocalDeferLine')")
    && page.Contains("offNotes.forEach(function (t) { localLines.push(t); })")
    && !page.Contains("ScribeOffLine"));
Check("the page reads the off facts from the same payload as the deferral", page.Contains("(loc && loc.notes)"));

string quota = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeQuotaService.cs"));
Check("the quota answer carries the notes in its local block",
    quota.Contains("var offEntries = StatusNotes();") && quota.Contains("notes = offEntries"));
Check("the notes list is built from the shared gates",
    quota.Contains("WorkerOffState.Applies") && quota.Contains("WorkerOffState.IsManualOnly") && quota.Contains("StatusNotes()"));
Check("postprocessing has ONE wording - manual, never off", quota.Contains("!config.IsUploadEnabled(SubtitleProvider.Subdl) || manual(postKey, config)"));
Check("the wording is the operator's seven phrases", quota.Contains("\"download off\"") && quota.Contains("\"upload off\"") && quota.Contains("\"download manual\"") && quota.Contains("\"upload manual\"")
    && !quota.Contains("\"upload postprocessing off\"")
    && quota.Contains("\"upload postprocessing manual\"") && quota.Contains("\"database refresh manual\"") && quota.Contains("\"oshash refresh manual\""));
Check("the notes survive the early return when no fire is pending",
    System.Text.RegularExpressions.Regex.Matches(quota, "notes = offEntries").Count >= 2);
Check("off outranks manual per direction (else-if, not two words)",
    System.Text.RegularExpressions.Regex.Matches(quota, "else if \\(manual\\(").Count >= 2);
Check("the off notes are appended AFTER the deferral notes", page.IndexOf("localLines.push(t)") > page.IndexOf("var localLines = deferred.map"));
Check("no off-case was added to the outcome words", !page.Contains("case 'off': return"));

// --- RS-08 / RS-08_T: defer only with a pending recovery fire ----------------
string dispatcher = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeEventDispatcher.cs"));
var quotaBranchStart = dispatcher.IndexOf("if (quotaStopped \u0026\u0026 !stopByMarker)");
var deferredPos = dispatcher.IndexOf("Outcome.Deferred", quotaBranchStart);
var firePos = dispatcher.IndexOf("GetPendingFireUtc", quotaBranchStart);
var hourPos = dispatcher.IndexOf("GetPendingHourFireUtc", quotaBranchStart);
Check("RS-08_T: quota branch reads both pending fires before deciding Deferred",
    quotaBranchStart >= 0 && deferredPos >= 0 && firePos >= 0 && hourPos >= 0
    && firePos < deferredPos && hourPos < deferredPos,
    $"start={quotaBranchStart}, deferred={deferredPos}, fire={firePos}, hour={hourPos}");
Check("RS-08_T: ok branch with 'no recovery fire pending, not rescheduled' exists for both directions",
    dispatcher.Contains("upload quota/rate limit — no recovery fire pending, not rescheduled")
    && dispatcher.Contains("download quota/rate limit — no recovery fire pending, not rescheduled"));
Check("RS-08_T: user-stop branch keeps Outcome.Cancelled with the original detail",
    dispatcher.Contains("Outcome.Cancelled")
    && dispatcher.Contains("user stop — quota/rate limit had stopped the run before"));

// --- UP-24 (operator order 04.11.2026): "deferred does not override fail" --------------------
// An open fire on a broken worker must not be read as a mere deferral.
Check("the deferral note carries a BROKEN worker's outcome, not just 'deferred'",
    quota.Contains("Outcome.Failed") && quota.Contains("\"last run failed\""));
Check("the broken worker's own cause travels with it",
    quota.Contains("string.IsNullOrWhiteSpace(row!.Detail) ? string.Empty : \": \" + row.Detail.Trim()"));
// UP-29 (operator finding 15.11.2026): the reason belongs to the PENDING attempt, not to the row.
// A fresh deferral must not wear the previous run's cause — live 15.11.2026: the scan deferral was
// printed as "download quota/rate limit — rescheduled — next attempt 4:24 AM". The row's detail stays
// the fallback for a fire that carries no token (an older state file, or a foreign failure).
Check("a deferred row names the reason of the PENDING attempt and falls back to the row's detail",
    quota.Contains("reason = fireReason ?? row!.Detail ?? string.Empty;"));
Check("a pending attempt without a row still says why it waits",
    quota.Contains("else if (hasFire)") && quota.Contains("reason = fireReason ?? string.Empty;"));
Check("a failure keeps its note WITHOUT a pending fire (no early return)",
    !quota.Contains("if (fires.Count == 0)")
    && quota.Contains("if (!hasFire && !isFailed)"));
Check("a healthy worker with no fire says nothing",
    quota.Contains("if (!hasFire && !isFailed)") && quota.Contains("due = hasFire"));
// The rule hangs on the worker, not on a direction: Download, Seeder, Auto-Sync and the three
// Wartungs-Worker laufen durch dieselbe Schleife.
var noteStart = quota.IndexOf("private static object LocalRateLimitState()");
var noteEnd = noteStart < 0 ? -1 : quota.IndexOf("private static", noteStart + 10);
var noteBody = noteEnd > noteStart ? quota.Substring(noteStart, noteEnd - noteStart) : string.Empty;
Check("the failure note runs over EVERY worker — no upload-only special case",
    noteBody.Contains("WorkerRunRegistry.KnownWorkers")
    && !noteBody.Contains("UploadWorkerKey") && !noteBody.Contains("DownloadWorkerKey"));
Check("the note still appends the due moment after the reason",
    page.Contains("' — next attempt ' + when")
    && page.Contains("'; ' + (d.due2Kind || 'daily') + ' fire ' + when2"));
Check("a pending fire turns the LAMP to defer for every outcome",
    page.Contains("if (w.Deferred && wo !== 'run')"));
Check("a failed row is no longer exempt from the deferral lamp",
    !page.Contains("wo !== 'failed' && wo !== 'run'"));

// --- UP-32 (operator order 05.11.2026): "for upload postprocessing in the worker status please
// use schedule instead of defer. The first run is scheduled" -------------------------
// The page uses the word "deferred" for an empty reason. For postprocessing this is
// wrong: every completed upload run terminates the job exactly once, and this first run is
// scheduled — nothing was deferred. The pair is checked: the word is there, AND it hangs on the
// postprocessing worker, not on all.
// DL-23 (operator 11.11.2026, "wieso wird postprocessing jetzt 2x gemeldet?"): UP-32 gave the
// postprocessing the word `schedule` on THIS line — but the armed order has its own line on the page
// ("Postprocessing due <when>"), so the same moment stood twice. The word is gone; the worker is
// skipped here entirely unless its run failed, which is the one thing only this line can say.
Check("the postprocessing no longer rides on the deferral line",
    quota.Contains("&& !isFailed)") && quota.Contains("continue;"),
    "the armed order is shown once — by its own line (UP-27)");
Check("the skip is gated on the postprocessing worker and on a healthy run",
    quota.Contains("Jellyfin.Plugin.SubScribe.Registry.WorkerOffState.PostprocessWorkerKey, StringComparison.Ordinal)\n                    && !isFailed"),
    "a FAILED postprocessing run still speaks here (UP-24)");
Check("the duplicate word is gone",
    !quota.Contains("reason = \"schedule\";"),
    "one fact, one line");

Console.WriteLine();
Console.WriteLine(f == 0 ? ">>> OFFSTATE OK" : $">>> OFFSTATE {f} FAILURE(S)");
return f == 0 ? 0 : 1;

bool Off(string key, Action<PluginConfiguration> mutate) => WorkerOffState.Applies(key, Mutate(mutate));
static PluginConfiguration Mutate(Action<PluginConfiguration> mutate)
{
    var c = new PluginConfiguration();
    c.Username = "u"; c.Password = "p"; c.ApiKey = "k"; c.TmdbApiKey = "t";
    c.DownloadEnabled = true; c.UploadEnabled = true;
    c.SelectedLibraries = new System.Collections.Generic.List<string> { "Movies" };
    c.DownloadLanguages = "EN, DE";
    mutate(c);
    return c;
}

void Check(string label, bool ok2, string detail = "")
{
    Console.WriteLine((ok2 ? "  [PASS] " : "  [FAIL] ") + label + (ok2 ? "" : " — " + detail));
    if (!ok2) f++;
}
