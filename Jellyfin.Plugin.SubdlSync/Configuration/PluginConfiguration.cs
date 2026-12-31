// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using MediaBrowser.Model.Plugins;
using Jellyfin.Plugin.SubScribe.Sources;

namespace Jellyfin.Plugin.SubScribe.Configuration;

/// <summary>
/// Update interval for the scheduled upload task (UP-24).
/// </summary>
public enum UpdateInterval
{
    /// <summary>
    /// Legacy member, kept at its original position so a configuration file written before
    /// 10.10.2026 still LOADS. Same meaning as <see cref="Manual"/> — no automatic run, dashboard
    /// trigger only — and read as Manual in memory once (Plugin.DiceSchedulerConfig). The page never
    /// offers it.
    /// <para>Never renumber this member — it is 0 in every file written so far.</para>
    /// </summary>
    Never,

    /// <summary>Manual trigger only (dashboard). The value the page offers for "no automatic run".</summary>
    Manual,

    /// <summary>Once a day.</summary>
    Daily,

    /// <summary>Twice a day (every 12 hours).</summary>
    TwiceDaily,

    /// <summary>Once a week.</summary>
    Weekly,

    /// <summary>Twice a week (every 3.5 days).</summary>
    TwiceWeekly,

    /// <summary>Once a month.</summary>
    Monthly,

    /// <summary>On arrival: when a new file is added to a selected library (RT-02).</summary>
    OnArrival
}

/// <summary>
/// (10.09.2026, user decision): OSHash cache revalidation cadence.
/// </summary>
public enum OshashRefreshMode
{
    /// <summary>
    /// Legacy member, kept at its original position so a configuration file written before
    /// 10.10.2026 still LOADS and still means what it meant. Dropping it would make the deserialiser
    /// throw on the name, and a silent fallback to Monthly would start rehashing a library whose
    /// owner had switched that off. Read as <see cref="Manual"/> and rewritten in memory once
    /// (Plugin.DiceSchedulerConfig); the page never offers it.
    /// <para>
    /// Never renumber this member: it is 0 in every file written so far, and a member that moves
    /// would turn a stored 0 into a different cadence.
    /// </para>
    /// </summary>
    Never,

    /// <summary>Force one full recompute per cached file per week.</summary>
    Weekly,

    /// <summary>Force one full recompute per cached file per month (default).</summary>
    Monthly,

    /// <summary>Force one full recompute per cached file per year.</summary>
    Yearly,

    /// <summary>
    /// No scheduled revalidation — trust the cached fingerprint (size+mtime) and recompute only on
    /// a mismatch, plus whatever the manual button starts. This is the value the page offers.
    /// Appended at the END so no existing member changes its number.
    /// </summary>
    Manual
}
/// <summary>
/// (14.09.2026, user decision): database-refresh cadence. The refresh fires on
/// its own diced weekly anchor; Weekly/Monthly/Yearly pick how often that anchor
/// actually fires (every nth week), Manual disables it entirely.
/// </summary>
/// UP-30: the disabling member is `Manual` — the value the page offers, next to the manual run
/// button. `Never` is the same setting under its pre-10.10.2026 name and stays readable.
public enum PruneMode
{
    /// <summary>
    /// Legacy member, kept at its original position so a configuration file written before
    /// 10.10.2026 still LOADS and still means what it meant: no scheduled fires, manual dashboard
    /// runs only. Dropping it would make the deserialiser throw on the name, and a silent fallback to
    /// Weekly would put a manual-only refresh back on a schedule. Read as <see cref="Manual"/> and
    /// rewritten in memory once (Plugin.DiceSchedulerConfig); the page never offers it.
    /// <para>Never renumber this member — it is 0 in every file written so far.</para>
    /// </summary>
    Never,

    /// <summary>Fire on every weekly anchor.</summary>
    Weekly,

    /// <summary>Fire on every 4th weekly anchor (≈ monthly).</summary>
    Monthly,

    /// <summary>Fire on every 52nd weekly anchor (≈ yearly).</summary>
    Yearly,

    /// <summary>
    /// No scheduled fires — manual runs from the dashboard only. This is the value the page offers,
    /// and it means exactly what the legacy <see cref="Never"/> meant. Appended at the END so no
    /// existing member changes its number.
    /// </summary>
    Manual
}


/// <summary>
/// Log verbosity (LG-01).
/// </summary>
/// LG-01: the plugin's own log mode, independent of the server's level.
public enum LogLevelMode
{
    /// <summary>Summary per run + errors.</summary>
    Normal,

    /// <summary>Per item: QA results, language detection, duplicate check.</summary>
    Verbose,

    /// <summary>API bodies (truncated), ffmpeg args, timings.</summary>
    Debug
}

/// <summary>
/// CF-13 (operator order 15.11.2026): the subtitle source a switch talks about. The plugin serves
/// exactly one source today (SubDL); tvsubtitles.net is named here because its switches exist and
/// must state that no provider is wired in — a switch that silently does nothing is worse than none
/// (same reasoning as LG-16).
/// </summary>
public enum SubtitleProvider
{
    /// <summary>SubDL.com — the source with an id index, the one its own search asks.</summary>
    Subdl,

    /// <summary>tvsubtitles.net — series only, no id index (resolved by name).</summary>
    TvSubtitles,

    /// <summary>
    /// TM-14 (user request 15.11.2026: "Third source. Only the series part to tv show and movies to
    /// moviesubtitels."): moviesubtitles.org — films only, no id index, HTML pages.
    /// <para>
    /// The value stands at the END, so that no existing member changes its number (Subdl stays 0,
    /// TvSubtitles 1) — the same rule as with <see cref="UpdateInterval"/> and <see cref="PruneMode"/>.
    /// </para>
    /// <para>
    /// The media type decides which of the two sites is asked at all: a series goes to
    /// tvsubtitles.net, a film to moviesubtitles.org, mutually exclusive
    /// (<c>Api.Endpoints.SourceOrder.AppliesTo</c>). SubDL does not distinguish and stays for both.
    /// </para>
    /// </summary>
    MovieSubtitles,

    /// <summary>
    /// The fourth source: opensubtitles.com via its REST interface. It carries films AND series,
    /// is found via ids (IMDb, TMDb, file hash) or a name, and carries a
    /// daily quota of fetches.
    /// <para>
    /// The value stands at the END of the list, so that the existing numbers stay unchanged (Subdl 0,
    /// TvSubtitles 1, MovieSubtitles 2) — the same rule as with
    /// <see cref="MovieSubtitles"/> and with <see cref="UpdateInterval"/>.
    /// </para>
    /// <para>
    /// It is a source of its own next to SubDL and the tvst family, not an address of the family: it
    /// does NOT distinguish the media type (<c>Api.Endpoints.SourceOrder.AppliesTo</c> answers
    /// true for both), it knows no season container, and its access (consumer key, account,
    /// password) sits in its own file <c>sources/os.json</c>.
    /// </para>
    /// </summary>
    OpenSubtitles,

    /// <summary>
    /// The fifth source: subsource.net via <c>api.subsource.net</c>. It carries films AND series,
    /// is found via an IMDb id or a name, carries season containers — and has neither
    /// an upload nor a report route, so it is pure downloading.
    /// <para>
    /// The value stands at the END of the list, so that the existing numbers stay unchanged (Subdl 0,
    /// TvSubtitles 1, MovieSubtitles 2, OpenSubtitles 3) — the same rule as with
    /// <see cref="MovieSubtitles"/> and with <see cref="UpdateInterval"/>. The value is at the same time its
    /// source key, so that the registry is asked by the same name.
    /// </para>
    /// </summary>
    Subsource,

    /// <summary>
    /// The sixth source: subf2m.co. It carries films AND series, is found via an IMDb id or
    /// a name, carries season archives — and has neither an upload nor a report route:
    /// pure downloading, without access, without an interface (HTML).
    /// <para>
    /// The value stands at the END of the list, so that the existing numbers stay unchanged (Subdl 0,
    /// TvSubtitles 1, MovieSubtitles 2, OpenSubtitles 3, Subsource 4) — the same rule as with
    /// <see cref="MovieSubtitles"/> and with <see cref="UpdateInterval"/>. The value is at the same time its
    /// source key, so that the registry is asked by the same name.
    /// </para>
    /// </summary>
    Subf2m,

    /// <summary>
    /// The seventh source: wyzie.io. One interface in front of thirteen subtitle libraries that are
    /// addressed by NATO codenames (charlie, oscar, …). It carries films AND series, is searched by
    /// IMDb id, delivers ONE file per row (no containers) — and has neither an upload nor a report
    /// route.
    /// <para>
    /// The value stands at the END of the list, so that the existing numbers stay unchanged (Subdl 0,
    /// TvSubtitles 1, MovieSubtitles 2, OpenSubtitles 3, Subsource 4, Subf2m 5) — the same rule as with
    /// <see cref="MovieSubtitles"/> and with <see cref="UpdateInterval"/>. The value is at the same time its
    /// source key, so that the registry is asked by the same name.
    /// </para>
    /// </summary>
    Wyzie,

    /// <summary>
    /// The eighth source: yts-subs.com, the subtitle archive of the YIFY/YTS film releases. Films
    /// only, addressed by IMDb id, one subtitle file per row.
    /// <para>
    /// The value stands at the END of the list so that the existing numbers stay unchanged, and it is
    /// at the same time the source key.
    /// </para>
    /// </summary>
    Yts,

    /// <summary>
    /// SR-29: the ninth source — addic7ed.com. Series AND films, searched by NAME only (no IMDb and
    /// no TMDb route), languages as numeric ids, one file per row, no upload and no container.
    /// <para>
    /// The value stands at the END of the list so that the existing numbers stay unchanged (Subdl 0,
    /// TvSubtitles 1, MovieSubtitles 2, OpenSubtitles 3, Subsource 4, Subf2m 5, Wyzie 6, Yts 7) — the
    /// same rule as with <see cref="MovieSubtitles"/> and with <see cref="UpdateInterval"/>. The value
    /// is at the same time the source key, so that the registry is asked by the same name.
    /// </para>
    /// </summary>
    Addic7ed,
}

/// <summary>
/// Plugin configuration for Sub Scribe (CF-01 – UP-25, LG-01-c, TM-05-UP-16, CF-02/M35).
/// </summary>

public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PluginConfiguration"/> class.
    /// </summary>
    public PluginConfiguration()
    {
        // CF-01: default = NO library selected (explicit opt-in)
        SelectedLibraries = new List<string>();
        // RS-01 (03.10.2026, user decision): the transfer RATE per hour, clamped 100-500. It paces
        // the interval between two real transfers (3600/rate, ±30 %, RS-03) — it is NOT a ceiling.
        // The plugin kept a per-run hourly call bucket here until 03.10.2026 and could stop a run on
        // it; SubDL publishes DAILY counters only, so that budget was our own invention and stopped
        // runs the server would have allowed. Removed.
        // (17.09.2026): default raised 100 -> 400, range 100-500 (user decision, Matrix DM)
        // Operator order 18.11.2026: range 50-500, default 450 — SubDL allows 500 uploads or
        // downloads per hour, so the ceiling of the range IS the server's own limit and the
        // default sits just below it (RS-01).
        UploadsPerHour = 450;
        // UP-25: default DryRun OFF — user explicitly wants uploads to run live when enabled.
        DryRun = false;
        // LG-01
        LogMode = LogLevelMode.Normal;
        // CF-02/M35: lists stay EMPTY in the constructor — XmlSerializer APPENDS to
        // constructor-populated lists, doubling entries on every save cycle.
        // Defaults come from the Effective* properties below.
        SkipDirPatterns = new List<string>();
        SkipFilePatterns = new List<string>();
    }

    // CF-02/M35 defaults — comprehensive in-progress markers for BitTorrent clients,
    // browser and download managers (case-insensitive substring match):
    // BitTorrent: .!qB (qBittorrent), .!ut (µTorrent), .bc! (BitComet), .!bt (mainline BitTorrent),
    //             .bt! (BitSpirit), .az! (Vuze/Azureus), .part (generic), .partial, .downloading
    // Browsers:   .crdownload (Chrome), .opdownload (Opera)
    // DDL mgrs:   .ob! (Orbit), .fb!/.jc! (FlashGet), .td (Thunder/Xunlei), .dtapart (DownThemAll), .tmp
    // Junk:       sample/trailer releases
    private static readonly List<string> DefaultSkipDirPatterns = new() { "incomplete", "downloading", ".tmp" };
    private static readonly List<string> DefaultSkipFilePatterns = new()
    {
        "sample", "trailer", "incomplete",
        ".!qb", ".!ut", ".bc!", ".!bt", ".az!", ".bt!", ".part", ".partial", ".downloading",
        ".crdownload", ".opdownload",
        ".ob!", ".fb!", ".jc!", ".td", ".dtapart", ".tmp"
    };

    /// <summary>Gets the effective dir patterns: configured list, or defaults when empty. Computed — not persisted.</summary>
    [System.Xml.Serialization.XmlIgnore]
    public List<string> EffectiveSkipDirPatterns => SkipDirPatterns is { Count: > 0 } ? SkipDirPatterns : DefaultSkipDirPatterns;

    /// <summary>Gets the effective file patterns: configured list, or defaults when empty. Computed — not persisted.</summary>
    [System.Xml.Serialization.XmlIgnore]
    public List<string> EffectiveSkipFilePatterns => SkipFilePatterns is { Count: > 0 } ? SkipFilePatterns : DefaultSkipFilePatterns;

    /// <summary>Gets or sets selected library names (CF-01). Empty = none.</summary>
    public List<string> SelectedLibraries { get; set; }

    /// <summary>Gets or sets the SubDL username (TM-03).</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Gets or sets the SubDL password (TM-03). Stored in config (JF-internal).</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>Gets or sets the SubDL API key (TM-03, preferred if set).</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>SR-05: legacy SubDL API key fallback for inventories without a source card.</summary>
    public bool HasSubdlApiKey() => !string.IsNullOrWhiteSpace(ApiKey);

    /// <summary>SR-05: legacy SubDL login fallback for inventories without a source card.</summary>
    public bool HasSubdlLogin() => !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(Password);

    /// <summary>
    /// Gets or sets the transfer rate per hour (RS-01). It sets the pacing interval between two
    /// real transfers (3600/rate, ±30 %) and is the base for the bare-call interval when no
    /// explicit pause is configured. It is a RATE, not a ceiling: nothing counts calls against it
    /// and nothing can be refused for exceeding it.
    /// </summary>
    public int UploadsPerHour { get; set; }

    /// <summary>
    /// (user decision 15.09.2026; range/default confirmed 03.10.2026, cap 2 s by RS-01): explicit pause
    /// between two API calls in seconds (0.1–2, default 0.5). Overrides the derived
    /// 3600/cap spacing when smaller. SubDL allows 600 req/min = 0.1 s spacing, so the
    /// floor is the server's own fastest allowed rate and the range never permits an
    /// unpaused burst.
    /// </summary>
    public double MinCallPauseSec { get; set; } = 0.5;

    /// <summary>
    /// (16.09.2026, user request): follow-up rounds 2..n after round 1,
    /// switchable per direction in the expert area (General tab). TRUE (default)
    /// = after round 1, keep alternating seeded runs while fresh arrivals exist.
    /// FALSE = exactly one round per cycle (single upload / single download run).
    /// </summary>
    public bool FollowUpRoundsUpload { get; set; } = true;
    public bool FollowUpRoundsDownload { get; set; } = true;

    /// <summary>
    /// TM-06/LG-12: the ID quality gate has no switch. It validates and corrects
    /// Jellyfin's IMDb/TMDb ids against TMDb before an upload and before a search,
    /// and it is what makes the TMDb key load-bearing — so it cannot be turned off
    /// without turning off the correctness it provides. A switch existed here and
    /// was read by no code path (removed 01.10.2026): a control that does nothing
    /// is worse than none, because it claims a choice that does not exist.
    /// </summary>
    /// <summary>
    /// Gets or sets a value indicating whether the UPLOAD pipeline also runs on
    /// new media arrivals (user decision 09.09.2026, symmetric to DownloadOnArrival).
    /// Independent of the scheduled rhythm below. DEFAULT ON (user decision 09.09.2026).
    /// </summary>
    public bool UploadOnArrival { get; set; } = true;


    /// <summary>
    /// Gets or sets a value indicating whether the DOWNLOAD pipeline also runs on
    /// new media arrivals (user decision 09.09.2026) — independent of the upload
    /// direction's OnArrival mode; combines with DownloadRefetchInterval (the
    /// per-item refetch gap still applies, new arrivals always pass immediately).
    /// DEFAULT ON (user decision 09.09.2026).
    /// </summary>
    public bool DownloadOnArrival { get; set; } = true;

    /// <summary>
    /// (user decision 10.09.2026): how often the cached OSHash (oshash-cache.json in
    /// the plugin data dir) is distrusted and the media hash recomputed from the file, even when size+mtime match.
    /// Default: Monthly. Never = trust the fingerprint until it mismatches;
    /// Always = pre-UP-04 behaviour (hash every run).
    /// </summary>
    public OshashRefreshMode OshashRefresh { get; set; } = OshashRefreshMode.Monthly;

    // ─── UP-01 (user decision 08.09.2026): per-installation random schedule anchors ───
    // Diced ONCE by Plugin.DiceSchedulerConfig() when empty; never re-rolled by config
    // edits. Format: "HH:mm" (daily), "D HH:mm" with D=1..7 Mon..Sun (weekly),
    // day number 1..28 + "HH:mm" (monthly).
    // NOTE: an additional per-fire jitter (Random.Shared.Next(0, 31) minutes on top of the
    // diced anchor) was described here but is NOT implemented — no call site adds it. The
    // anti-herd function comes from the diced anchor itself plus the recovery offsets
    // (RS-12, RS-10). Do not assume an anchor jitter exists.

    /// <summary>Diced daily fire time, "HH:mm". Empty = not diced yet.</summary>
    public string RandomDailyTime { get; set; } = string.Empty;

    /// <summary>Diced weekly fire time, "D HH:mm" (D=1..7 Mon..Sun). Empty = not diced yet.</summary>
    public string RandomWeeklyTime { get; set; } = string.Empty;

    // ─── (user decision 14.09.2026): database-refresh cadence in the Expert tab —
    // Never disables the anchor fire entirely; Weekly/Monthly/Yearly pick how
    // often the weekly anchor actually fires (every nth week).

    /// <summary>Database refresh cadence: Never/Weekly/Monthly/Yearly.</summary>
    public PruneMode PruneMode { get; set; } = PruneMode.Weekly;

    // ─── (user decision 14.09.2026): separate dice for database refresh + oshash —
    // sharing RandomWeeklyTime made the weekly anchor a designed breaking point
    // (refresh, rehash and refetch fires all at once, one lock). Each maintenance
    // job gets its own diced weekly anchor, same dice-once-never-reroll rules.

    /// <summary>Diced database-refresh anchor, "D HH:mm" (D=1..7 Mon..Sun). Empty = not diced yet.</summary>
    public string RandomPruneTime { get; set; } = string.Empty;

    /// <summary>Diced OSHash-refresh anchor, "D HH:mm" (D=1..7 Mon..Sun). Empty = not diced yet.</summary>
    public string RandomOshashTime { get; set; } = string.Empty;

    /// <summary>Diced monthly day-of-month, 1..28. 0 = not diced yet.</summary>
    public int RandomMonthlyDay { get; set; }

    /// <summary>Diced monthly fire time, "HH:mm". Empty = not diced yet.</summary>
    public string RandomMonthlyTime { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether uploads are suppressed (UP-25).</summary>
    public bool DryRun { get; set; }

    /// <summary>Gets or sets the log verbosity (LG-01).</summary>
    public LogLevelMode LogMode { get; set; }

    #region Upload settings (CF-01 – UP-25, LG-01, CF-02/M35)

    /// <summary>Gets or sets directory patterns to skip (CF-02).</summary>
    public List<string> SkipDirPatterns { get; set; }

    /// <summary>Gets or sets filename substring patterns to skip (CF-02).</summary>
    public List<string> SkipFilePatterns { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the upload pipeline is enabled.
    /// Master switch for ALL upload runs (scheduled, manual trigger, on-arrival). Default: off (opt-in).
    /// <para>
    /// CF-13 (operator order 15.11.2026): this is the LEGACY value. The switches are split per provider
    /// (<see cref="SubdlUploadEnabled"/>, <see cref="TvSubtitlesUploadEnabled"/>); the two are nullable so
    /// "the operator never touched the split" stays distinguishable from "the operator said off". While a
    /// per-provider value is null, this one answers — a configuration file written before the split keeps
    /// meaning exactly what it meant. <see cref="IsUploadEnabled"/> is the only reader.
    /// </para>
    /// </summary>
    public bool UploadEnabled { get; set; }

    /// <summary>
    /// Gets or sets the SubDL upload switch. Null = not decided yet, the legacy
    /// <see cref="UploadEnabled"/> answers instead (CF-13).
    /// </summary>
    public bool? SubdlUploadEnabled { get; set; }

    /// <summary>
    /// Gets or sets the tvsubtitles.net upload switch. Null = not decided yet, and an undecided tvst
    /// UPLOAD is OFF (CF-13: download defaults on, upload defaults off — an explicitly stored true
    /// still uploads). The legacy <see cref="UploadEnabled"/> does NOT answer here (CF-13).
    /// </summary>
    public bool? TvSubtitlesUploadEnabled { get; set; }



    #endregion

    #region Download pipeline ([D], DL-29–M47)

    /// <summary>
    /// Gets or sets a value indicating whether the download pipeline is enabled (DL-29).
    /// Default true so the plugin works out of the box; users may disable it.
    /// <para>
    /// CF-13: the LEGACY value, exactly like <see cref="UploadEnabled"/> — the per-provider switches
    /// (<see cref="SubdlDownloadEnabled"/>, <see cref="TvSubtitlesDownloadEnabled"/>) answer first, and
    /// this one answers while they are null. <see cref="IsDownloadEnabled"/> is the only reader.
    /// </para>
    /// </summary>
    public bool DownloadEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets the SubDL download switch. Null = not decided yet, the legacy
    /// <see cref="DownloadEnabled"/> answers instead (CF-13).
    /// </summary>
    public bool? SubdlDownloadEnabled { get; set; }

    /// <summary>
    /// Gets or sets the tvsubtitles.net download switch. Null = not decided yet, and an undecided
    /// tvst DOWNLOAD is ON (CF-13, operator decision 15.11.2026: "tvst download als download default
    /// "activate tvst download as download default, upload default deactivated"). The two tvst directions therefore default in
    /// opposite directions: download on, upload off (<see cref="TvSubtitlesUploadEnabled"/> stays
    /// <c>?? false</c>). An explicitly stored false still means OFF — the default only answers while
    /// the value was never written. The legacy <see cref="DownloadEnabled"/> does NOT answer here: it
    /// belongs to SubDL (CF-13).
    /// </summary>
    public bool? TvSubtitlesDownloadEnabled { get; set; }

    /// <summary>
    /// Gets or sets the moviesubtitles.org download switch (TM-14). Null = not decided yet, and an
    /// undecided msub DOWNLOAD is ON — the same defaulting the second source got (CF-13: download on,
    /// upload off). An explicitly stored false still means OFF; the default only answers while the
    /// value was never written.
    /// </summary>
    public bool? MovieSubtitlesDownloadEnabled { get; set; }

    /// <summary>
    /// Gets or sets the moviesubtitles.org upload switch (TM-14). Null = not decided yet, and an
    /// undecided msub UPLOAD is OFF — an upload leaves the process, so it is opt-in like every other
    /// upload path in this plugin.
    /// <para>
    /// TM-14 (stage 2b): the upload endpoint exists, the chain asks it when this switch is on
    /// and the media type is a film. IT STAYS OFF NEVERTHELESS: the site's language mapping is not
    /// evidenced against the real site, and the operator has said what applies then ("Rather than uploading wrong
    /// languages, we upload nothing."). Release only after an evidenced language mapping.
    /// </para>
    /// </summary>
    public bool? MovieSubtitlesUploadEnabled { get; set; }

    /// <summary>
    /// Gets or sets which download source is asked first (TM-14). Operator decision 15.11.2026:
    /// "Tvst comes first" — tvsubtitles.net is asked first, SubDL is the fallback for a language the site
    /// does not have.
    /// </summary>
    public DownloadSourceOrder DownloadOrder { get; set; } = DownloadSourceOrder.TvSubtitlesFirst;

    /// <summary>
    /// ST-31 (operator announcement 22.11.2026: "And order must now be on the general gui. And work
    /// for any number of sources."): the order of the sources as a list of source keys,
    /// separated by comma — in the order in which they are asked. The old setting
    /// (<see cref="DownloadOrder"/>) knows exactly two values and cannot express a third source;
    /// it stays as a fallback and as a default (the follow-up writes it into the list once).
    /// Empty means: <see cref="DownloadOrder"/> still applies.
    /// </summary>
    public string SourceOrderList { get; set; } = string.Empty;

    /// <summary>Gets or sets the target languages, e.g. "EN, FR, ES" (DL-27). Empty = download disabled. (user decision 08.09.2026, Arabic added 30.09.2026): default AR, EN, ES, FR, HI, ZH (alphabetical) — DE/RU/PT were removed deliberately (DE is uploaded by hand, RU/PT have thin coverage).</summary>
    public string DownloadLanguages { get; set; } = "AR, EN, ES, FR, HI, ZH";

    /// <summary>Gets or sets a value indicating whether missing subs are downloaded even if embedded streams exist (DL-29). Default true: a subtitle is fetched even when an embedded stream exists.</summary>
    public bool DownloadOnlyMissing { get; set; } = true;

    /// <summary>
    /// Gets or sets the share of the runtime that the window grows by (DL-03 stage 2), in percent. The only setting of this
    /// check: the floors are fixed (7 min for a film, 4 min for an episode), 0 leaves the floor alone. Default 12.
    /// </summary>
    public int DownloadRuntimeToleranceSharePercent { get; set; } = Qa.RuntimeWindow.DefaultSharePercent;

    /// <summary>
    /// Gets or sets the banner patterns that are removed from a fetched subtitle before the gates
    /// judge it (SR-25). One regular expression per line, matched against the cue text without
    /// markup; a matching cue is dropped whole. Loaded once when the plugin starts — an edit takes
    /// effect after a restart, not mid-run. Empty means "remove nothing"; the value a fresh install
    /// carries is <see cref="Qa.QaGates.DefaultBannerHosts"/>.
    /// </summary>
    public string DownloadBannerPatterns { get; set; } = string.Join("\n", Qa.QaGates.DefaultBannerHosts);

    /// <summary>Gets or sets a value indicating whether the hearing-impaired (SDH) variant is additionally downloaded when available (DL-27). Default off: regular subs only.</summary>
    public bool DownloadHearingImpaired { get; set; }

    /// <summary>
    /// Legacy field (). The recovery-fire toggle has been retired (RS-11 Nachtrag 5);
    /// a cap of 0 now means "no fires of this pot". The property stays in the class so old
    /// configuration files deserialize without error. Use <see cref="MigrateRecoveryFireSwitches"/>
    /// to translate a stored-off switch into zero caps once.
    /// </summary>
    [Obsolete("Replaced by DownloadMaxDailyFires/DownloadMaxHourlyFires == 0 (RS-11).")]
    public bool DownloadRecoveryFireEnabled { get; set; } = true;

    /// <summary>
    /// Legacy field (). Kept for deserialization only; the meaning now lives in the caps.
    /// </summary>
    [Obsolete("Replaced by UploadMaxDailyFires/UploadMaxHourlyFires == 0 (RS-11).")]
    public bool UploadRecoveryFireEnabled { get; set; } = true;

    /// <summary>
    /// RS-11: one-time migration from the retired  toggle to the cap model. If the old
    /// switch was turned off, both caps for that direction are set to 0 and the legacy flag is set
    /// to true so the migration does not run again.
    /// </summary>
    public void MigrateRecoveryFireSwitches()
    {
        if (!DownloadRecoveryFireEnabled)
        {
            DownloadMaxDailyFires = 0;
            DownloadMaxHourlyFires = 0;
            DownloadRecoveryFireEnabled = true;
        }

        if (!UploadRecoveryFireEnabled)
        {
            UploadMaxDailyFires = 0;
            UploadMaxHourlyFires = 0;
            UploadRecoveryFireEnabled = true;
        }
    }

    /// <summary>
    /// RS-11: maximum number of daily recovery fires a direction may run before the next
    /// regular run (on arrival, manual, refetch) resets the counter. Range 0..30, 0 = none.
    /// Default 6.
    /// </summary>
    public int DownloadMaxDailyFires { get; set; } = 6;

    /// <summary>RS-11: maximum number of hourly recovery fires for downloads. Range 0..30. Default 6.</summary>
    public int DownloadMaxHourlyFires { get; set; } = 6;

    /// <summary>RS-11: maximum number of daily recovery fires for uploads. Range 0..30. Default 6.</summary>
    public int UploadMaxDailyFires { get; set; } = 6;

    /// <summary>RS-11: maximum number of hourly recovery fires for uploads. Range 0..30. Default 6.</summary>
    public int UploadMaxHourlyFires { get; set; } = 6;

    /// <summary>Gets or sets the FPS tolerance in percent for the pre-download FPS check (DL-03 stage 1). 0 = disabled.</summary>
    public int DownloadFpsTolerancePercent { get; set; } = 1;

    /// <summary>Gets or sets the score weight for a release-group match (DL-03 expert mode). Default 1000.</summary>
    public int DownloadScoreWeightGroup { get; set; } = 1000;

    /// <summary>Gets or sets the score weight per overlapping release token (DL-03 expert mode). Default 10.</summary>
    public int DownloadScoreWeightToken { get; set; } = 10;

    /// <summary>Gets or sets the score weight per download count, capped tie-breaker (DL-03 expert mode). Default 1. It still steers the ranking: the v2 answer carries a download count per subtitle, and the pipeline adds it as a tie-breaker.</summary>
    public int DownloadScoreWeightDownload { get; set; } = 1;

    public UpdateInterval DownloadRefetchInterval { get; set; } = UpdateInterval.Weekly;

    /// <summary>
    /// Gets or sets THE unified refetch interval (RT-05, user decision 12.09.2026):
    /// one rhythm for both directions — per-item refetch gap AND the scheduled
    /// cycle tick. GUI: General section. Migration: defaults to Weekly.
    /// </summary>
    /// UP-30: every scheduled job is driven by its OWN setting; this one governs ONLY the pipeline
    /// cycles.
    public UpdateInterval RefetchInterval { get; set; } = UpdateInterval.Weekly;

    /// <summary>
    /// DL-21 (operator order 08.10.2026): how many candidates may be FETCHED hoping for a correction
    /// the alignment can prove against the audio — the correction hunt's budget (DL-21).
    /// <para>
    /// It used to be a give-up counter: N saveless runs of a (item, language) pair closed the pair
    /// without any SubDL search or fetch until a save succeeded. That is gone. The operator's rule is
    /// that this limit bounds the FIT, not the other gates — a gate rejection (language, structure,
    /// min-cues, runtime) is a verdict on the candidate, not a budget, and the walk simply moves on.
    /// What still bounds a hopeless file is the download budget per run (DL-01) plus the
    /// burned-release memory (ST-12), neither of which hides a live file.
    /// </para>
    /// <para>
    /// <c>0</c> means no cap on the correction hunt. Default: 3.
    /// </para>
    /// </summary>
    public int DownloadQaRetryLimit { get; set; } = 3;
    /// <summary>
    /// (user decision 11.09.2026): download QA gate — minimum cue count (≥30,
    /// same UP-12 threshold as upload). Catches valid-but-stub SRTs (parseable but
    /// A handful of cues on a 2 h film). Rejects are memorized.
    /// Default: true.
    /// </summary>
    public bool QaDownloadMinCues { get; set; } = true;

    /// <summary>
    /// (user decision 11.09.2026): download QA gate — language verification
    /// (same UP-11 logic as upload: CLD2 content detection vs stream tag,
    /// family exceptions MS/EU/GL/CA/DA/NO). Fail-open when CLD2 has no verdict.
    /// Default: true.
    /// </summary>
    public bool QaDownloadVerifyLanguage { get; set; } = true;

    /// <summary>
    /// DL-18 (development): download auto-sync — shift a fetched subtitle by the
    /// single constant offset measured against the audio, before it is saved.
    /// <para>
    /// A downloaded subtitle is frequently whole seconds off: the release's own
    /// timing does not match this rip. The offset is measurable to about 0.2 s
    /// (planted shifts of −3 / +2 / +4 / +8 / +12 s came back as −3.20 / +1.80 /
    /// +3.80 / +7.80 / +11.80 s), and a large constant shift is NOT mistaken for
    /// drift, which is what makes a correction possible at all.
    /// </para>
    /// <para>
    /// The corrected file is written as usual AND the untouched original is kept
    /// beside it as the one-entry archive <c>&lt;name&gt;.&lt;lang&gt;.srt.unsynced.zip</c>
    /// (DL-20). Registered is the
    /// hash of the CORRECTED file, so the duplicate guard sees exactly what lies on
    /// disk. A file whose offset MOVES is repaired by the staircase of DL-18, not by
    /// a single offset — no average over a drift is ever applied.
    /// </para>
    /// <para>
    /// DL-18 (development): a DRIFTING file is no longer refused. The segments the gate found are
    /// the repair — each cue is shifted by the offset of its own segment, a staircase — which took
    /// the worst-cue residual over 36 drifting episodes from a 10.74 s median to 4.51 s, 33 of 36
    /// better. Two of the 36 come out worse and no reference-free signal separates them, so a
    /// same-language reference (DL-19) is preferred when one exists and the untouched original is
    /// kept either way.
    /// </para>
    /// <para>
    /// On by default. The cost is one full audio decode per saved file — measured at
    /// 11 s wall / 21 s CPU for a 49 min HEVC episode on the Pi 5 — and the run shares
    /// one decode between the drift gate and this switch when both are on. A staircase adds no
    /// second decode; it is the same verdict applied per segment.
    /// </para>
    /// Default: true.
    /// </summary>
    /// <summary>
    /// DL-05: whether subtitles uploaded by the machine-translation account (SUBDL AI) may
    /// downloaded. Off by default — the switch is applied to the SEARCH RESULT, so such a candidate
    /// neither enters the ranking nor costs a download unit.
    /// </summary>
    public bool AllowAiTranslatedSubs
    {
        // ST-28: the source's file answers first (as with the direction switches, ST-28); if it says
        // nothing, the legacy value from the plugin configuration applies.
        get => Sources.SourceSwitches.Flag(Sources.Subdl.SubdlEngine.SourceKey,
                   Sources.Subdl.SubdlEngine.FieldAllowAiTranslatedSubs) ?? _allowAiTranslatedSubs;
        set => _allowAiTranslatedSubs = value;
    }

    // ST-28: the legacy values as fallback — they come from the XML and stay readable unchanged.
    private bool _allowAiTranslatedSubs = false;
    private bool _downloadContinueAfterLimit = true;
    private bool _uploadContinueAfterLimit = true;

    /// <summary>
    /// DL-16: report a subtitle that failed twice (download delivered no data, or the file did not
    /// pass the content gates) to SubDL, using its own report form. On by default; one report per
    /// subtitle and defect, ever, and only after the second failed attempt.
    /// </summary>
    public bool ReportBrokenSubtitles { get; set; } = true;

    /// <summary>DL-24: correction is ONE section with ONE switch — no intermediate heading, the description belongs on the switch.</summary>
    public bool QaDownloadAutoSync { get; set; } = true;

    /// <summary>
    /// DL-18 (development): the audio track an audio-reading gate decodes, chosen by
    /// LANGUAGE rather than by stream order.
    /// <para>
    /// Priority: (1) a track in the subtitle's own language, (2) English, (3) the
    /// first track without a language tag, else the first track. Measured on 304 files
    /// with sidecar subtitles, this picks a different track than the first in 34 of
    /// 387 (file, language) cases (~9 %) — typically an Italian release whose first
    /// track is the Italian dub, with the English original on track 1. 76 files carry
    /// no language tag on their first track at all.
    /// </para>
    /// <para>
    /// The effect on the VERDICT is small (both tracks of the one multi-track file
    /// measured closely agreed: span 17.4 vs. 18.1 s); what the switch removes is the
    /// assumption that the first track is the right one, which is measurably false.
    /// </para>
    /// Default: true.
    /// </summary>
    public bool QaDownloadAudioTrackByLanguage { get; set; } = true;

    /// <summary>
    /// DL-19 (operator request 05.12.2026, verbatim: "Fit on the embedded first track with
    /// significance criteria and ignoring sound descriptions / non-spoken language"):
    /// the audio comparison reads the FIRST SPOKEN track of the file, not the track in the language of the
    /// subtitle. Expert / General.
    /// <para>
    /// The subtitle's language is the wrong question: an English subtitle file on a
    /// German audio track is the normal case, and <see cref="QaDownloadAudioTrackByLanguage"/> sent
    /// the comparison to the English track then — or, when there was none, to an arbitrary first one.
    /// What is read now is the first audio track in container order that is not marked as an audio description,
    /// audio-film version, commentary or effects track (<c>AudioTrackChoice.ChooseSpoken</c>).
    /// </para>
    /// <para>
    /// What this does NOT change: which track the operator HEARS, and that a result is only applied with an evidenced
    /// win (significance check, DL-21). If the switch is off, the language choice applies again —
    /// but then without loss of significance, because the same check runs.
    /// </para>
    /// Default: true.
    /// </summary>
    public bool QaDownloadFitFirstTrack { get; set; } = true;

    /// <summary>
    /// DL-19: validity of the stored audio envelope in days. Operator default 05.12.2026:
    /// "for 3 days". After expiry it is decoded anew; an entry that is older is
    /// deleted on the next cleanup. Expert only.
    /// </summary>
    public int QaDownloadAudioFitCacheDays { get; set; } = 3;

    /// <summary>
    /// DL-19: upper limit of the audio envelope store in megabytes. Operator default 05.12.2026:
    /// "128mb ceiling". On writing, cleanup happens: first everything older than the validity, then
    /// the oldest entries, until the sum lies below it again. Expert only.
    /// </summary>
    public int QaDownloadAudioFitCacheMb { get; set; } = 128;

    /// <summary>
    /// QA-02 (user decision 30.09.2026): allocate missing language codes to the media files
    /// themselves. Expert / General.
    /// <para>
    /// A subtitle track with no language tag, or the literal <c>und</c>/<c>undefined</c>, cannot be
    /// mapped: <see cref="LanguageMapper.MapToSubdl"/> invents the code <c>UN</c> through its
    /// two-letter fallback, and a null tag produces no registry row at all. Either way every reader
    /// of the embedded area is answered from nothing — the language reads as absent for a track
    /// that is right there, and the item is queued and searched for what it already carries.
    /// </para>
    /// <para>
    /// With this on, the seeder resolves those tracks (one ffmpeg pass per file, QA-01), applies the
    /// 2 KB floor and the offline detector (<c>QaGates.DetectLanguage</c>), writes the found
    /// language back into the container as a real track tag, and records the file under its NEW
    /// hash together with the languages it now carries. What the detector cannot decide is left
    /// WITHOUT a tag on purpose: a wrong language would claim coverage the file does not have.
    /// </para>
    /// <para>
    /// This is one switch and not two, because the two halves are not independent: the file was
    /// already re-read to detect the language, and a language written into the file is the only
    /// form other tools can see. The write is what makes the file <em>change identity</em>, so the
    /// gate runs before the hash and the file is re-registered under it (see
    /// <see cref="Registry.ContentHashRegistry.ReplaceMediaIdentity"/>).
    /// </para>
    /// <para>
    /// Default: false. Measured on a 525 MB episode with 44 text tracks: extraction 0.8 s,
    /// detection 13.7 s, tag write 29.9 s — the write dominates because the container is copied
    /// through. It runs once per file and never again, but a first pass over an untagged library
    /// is a long task and must not be the default.
    /// </para>
    /// </summary>
    public bool AllocateMissingLanguageCodes { get; set; }

    /// <summary>
    /// (user decision 11.09.2026): ItemAdded debounce window in minutes —
    /// how long the arrival watcher waits after the first event before running
    /// the cycle (download first, then upload), so that files arriving together
    /// (season import, NAS sync) are processed in ONE cycle.
    /// (user decision 02.11.2026): default back to 5 — superseded by the order of 05.12.2026,
    /// which lowered it to 3: an import of one season finishes well inside three minutes.
    /// </summary>
    // Operator order 05.12.2026: default lowered from 5 to 3 minutes — an import of one season is done
    // in well under three minutes, and waiting longer only delays the first pass.
    public int ArrivalDebounceMinutes { get; set; } = 3;

    /// <summary>
    /// (user decision 14.09.2026): when a due job (anchor fire, recovery
    /// fire, event batch, prune) finds the global run lock busy, the scheduler
    /// does NOT drop it — it defers the job by this many minutes and retries on
    /// the next tick after the new due time. Default: 15.
    /// </summary>
    public int JobSpacingMinutes { get; set; } = 15;

    /// <summary>
    /// (user request 14.09.2026): number of pages fetched per SubDL API
    /// search (10 results per page server-side). Applies to the download
    /// Search. (user decision 14.09.2026):
    /// default 3 — all wanted languages go in ONE call (server-side filter,
    /// Early-stop) so 3 pages = 30 results is normally plenty; deeper
    /// digging is opt-in. Clamp 1–100.
    /// </summary>
    public int SearchMaxPages { get; set; } = 3;



    /// <summary>Gets or sets a value indicating whether the download pipeline runs in dry-run mode (no file writes, no external subs placed).</summary>
    public bool DownloadDryRun { get; set; } = false;

    /// <summary>
    /// Gets or sets how many days a downloaded archive is kept on disk (ST-04). A season pack
    /// serves one episode per run, and the free daily limit is 50 downloads, so the same pack is
    /// asked for again on the following days — on disk it is answered without a request. Measured
    /// 01.11.2026: 51 archive fetches for 45 files, 26 of them on three packs. The value is
    /// clamped to <see cref="ArchiveCacheBounds.MinDays"/>..<see cref="ArchiveCacheBounds.MaxDays"/>
    /// days (, operator 19.12.2026: "min 1 day, max 90 days").
    /// </summary>
    // UP-26 (operator order 03.11.2026): default lowered from 14 days to 7 — a week is enough for a
    // season pack that the free daily limit spreads over several runs, and the cache cannot grow unbounded.
    // Operator order 05.12.2026: back up to 15 days, because a weekly show is asked for again after the
    // free limit has moved on and a pack that is still on disk costs no request at all.
    public int DownloadArchiveCacheDays { get; set; } = 15;

    /// <summary>
    /// Gets or sets the size ceiling of the archive cache in megabytes (ST-04). When the cache
    /// grows past it the oldest archives are dropped first. The value is clamped to
    /// <see cref="ArchiveCacheBounds.MinMb"/>..<see cref="ArchiveCacheBounds.MaxMb"/> megabytes
    /// (, operator 19.12.2026: "min 2 days, 16 MB, max 90 days, 1024 MB"); 512 MB at first, 256 MB since UP-26.
    /// </summary>
    // UP-26: ceiling lowered from 512 MB to 256 MB. Measured on 02.11.2026: the whole library's packs
    // fit well below it, so the smaller ceiling costs no extra fetches.
    public int DownloadArchiveCacheMaxMb { get; set; } = 256;

    /// <summary>
    /// (user decision 20.09.2026): override for the ffmpeg executable path used to
    /// extract embedded text subtitles. Empty means auto-detect: Jellyfin's configured
    /// encoder path first, then "ffmpeg" in PATH, then common system locations.
    /// </summary>
    public string FfmpegPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the DOWNLOAD pipeline waits out a daily
    /// SubDL limit hit and then continues (RS-07). Downloads can hit TWO quotas:
    /// the account-wide API request quota (2,000/day free tier) AND the download
    /// quota (~50/day via direct dl.subdl.com links) — a 429 from either stops
    /// the run when this is off. Default on: the run waits once and retries. Off: it stops; remaining items keep
    /// their refetch clock and the next scheduled run picks them up. On: the run
    /// waits (once per run, at most 24 h) until the server-reported reset time and
    /// retries the current candidate; a second 429 in the same run stops.
    /// </summary>
    public bool DownloadContinueAfterLimit
    {
        // ST-28: file first, then the legacy value.
        get => Sources.SourceSwitches.Flag(Sources.Subdl.SubdlEngine.SourceKey,
                   Sources.Subdl.SubdlEngine.FieldDownloadContinueAfterLimit) ?? _downloadContinueAfterLimit;
        set => _downloadContinueAfterLimit = value;
    }

    /// <summary>
    /// Gets or sets a value indicating whether the UPLOAD pipeline waits out the
    /// account-wide SubDL API request quota (2,000/day free tier, HTTP 429) once per
    /// run and continues after the server-reported reset. Uploads draw only from the
    /// API quota (no download quota involved). Default on: the run waits once and retries. Off: it stops; the next
    /// run picks up the remaining items.
    /// History: DownloadContinueAfterLimit → ContinueAfterDailyLimit (general, 08.09.2026
    /// evening) → split into UploadContinueAfterLimit + DownloadContinueAfterLimit
    /// (user decision: download can hit TWO quotas — API requests AND ~50 downloads/day —
    /// while upload only hits the API quota).
    /// </summary>
    public bool UploadContinueAfterLimit
    {
        // ST-28: file first, then the legacy value.
        get => Sources.SourceSwitches.Flag(Sources.Subdl.SubdlEngine.SourceKey,
                   Sources.Subdl.SubdlEngine.FieldUploadContinueAfterLimit) ?? _uploadContinueAfterLimit;
        set => _uploadContinueAfterLimit = value;
    }

    #endregion

    /// <summary>
    /// UP-27 (operator decision 02.11.2026): lead time of the upload follow-up after the end
    /// of an upload run, in minutes. **0 switches the follow-up off** — then no due time is ever
    /// set. Valid are 0..1440. **There is no fixed anchor any more** — every finished
    /// upload run reschedules the follow-up to "run end + these minutes", and the **last
    /// order wins**: a still open due time is overwritten, not added to. So if
    /// upload 1 ends at 12:15, the follow-up stands at 12:45; if upload 2 ends at 12:30, it stays at
    /// 12:45 (12:30 + 30 = 13:00 is NOT added, instead the existing order is cancelled and
    /// scheduled anew — the last run determines the due time).
    /// <para>
    /// The reason: the handle remap upload id → entry id and the removal of rejected uploads
    /// ran on the daily anchor before and thus only on the next morning — a pack built on
    /// the same day still deleted its single uploads with the upload id, which
    /// <c>deletePublishedSubtitle</c> does not know (UP-14: 3758706 = entry, 380828 = upload).
    /// </para>
    /// </summary>
    public int UploadPostprocessDelayMinutes { get; set; } = 30; // 0 = inaktiv, Bereich 0..1440

    /// <summary>
    /// UP-26 (operator decision 04.11.2026): the CEILING of the page walk, not its length. The walk
    /// stops at <see cref="PostprocessWatermarkUtc"/>; this value only bounds a catch-up run after a
    /// long gap, so it must be large enough to reach the bottom of a big list (25 entries per page).
    /// </summary>
    public int PostprocessMaxPages { get; set; } = 20000;

    /// <summary>
    /// UP-26: the newest <c>createdAt</c> the last pass has already walked, stored as the account
    /// reported it. The next pass pages down only until it reaches entries older than this, so a
    /// daily pass costs a handful of pages instead of the whole list — and a pass after a pause
    /// catches up by itself.
    /// </summary>
    public DateTime? PostprocessWatermarkUtc { get; set; }

    #region QA gates (B2, UP-12–M16) — the release-aware duplicate pre-check (TM-08) lives in postprocessing (UP-40)

    /// <summary>
    /// Gets or sets a value indicating whether SRT parser validation runs before upload (UP-12):
    /// valid cue timings, monotonically growing start timestamps, plausible cue durations.
    /// Default on (user decision 08.09.2026 — all QA gates on by default).
    /// </summary>
    /// <summary>
    /// LG-22 (operator instruction 15.12.2026: "Please make the ram diagnostic point switchable
    /// under expert gui under general. Default off."): releases the memory report.
    /// <para>
    /// As long as the switch is off, <c>/Plugins/SubdlSync/Memory</c> answers with 404 and the
    /// diagnostic fetch delivers no <c>Memory</c> field. The numbers are process data of the server
    /// (heap, working set, private bytes) — they do not belong in every installation.
    /// </para>
    /// </summary>
    public bool MemoryReportEnabled { get; set; } = false;

    /// <summary>
    /// LG-23 (operator instruction 31.12.2026): read/write access to the plugin's SQLite databases.
    /// Default off. When off, <c>/Plugins/SubdlSync/Database</c> answers 404 for GET and POST.
    /// Allowed databases: main (sub-scribe.sqlite), reports (sub-scribe-reports.sqlite),
    /// search-cache (api-search-cache.sqlite), audio-fit (audio-fit.sqlite).
    /// </summary>
    public bool DatabaseConsoleEnabled { get; set; } = false;

    /// <summary>
    /// TM-27 (operator instruction 31.12.2026): correct IMDb/TMDb ids in the Jellyfin library by
    /// testing each item against TMDb by title and year. Runs as its own worker before the pipelines
    /// of the same cycle. Default off.
    /// </summary>
    public bool CorrectLibraryIdsEnabled { get; set; } = false;

    public bool QaValidateSrt { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether sync plausibility runs before upload (UP-12):
    /// cue span vs. item runtime, concentration check. Default on.
    /// </summary>
    public bool QaCheckSync { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether language verification runs before upload (UP-11):
    /// detected content language vs. stream tag. A mismatch does not skip the subtitle — the
    /// detected language wins and the subtitle goes up under it (UP-11). Default on.
    /// </summary>
    public bool QaVerifyLanguage { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the minimum-size gate is enforced beyond the
    /// hard 2 KB floor (UP-12): ≥30 cues required. Default on — the hard 2 KB floor
    /// stays active independently of this flag.
    /// </summary>
    public bool QaMinCues { get; set; } = true;

    /// <summary>
    /// Legacy property — DEAD. The release-aware duplicate pre-check it used to gate was
    /// removed (UP-40); duplicates are handled by the postprocessing job. No code path
    /// reads this value any more: the one remaining caller (the local self-echo guard in
    /// the upload pipeline) is unconditional. Kept only so old config files deserialize
    /// without error.
    /// </summary>
    [Obsolete("Removed with the duplicate pre-check (UP-40). Not read by any code path.")]
    public bool QaDuplicateCheck
    {
        get => true;
        set { /* ignored */ }
    }

    /// <summary>
    /// TM-01 (operator order 15.11.2026: "Mandatory configuration is tmdb key. If subdl is not
    /// configured -> skip subdl upload/download. Marking as required for subdl"): the ONE
    /// credential the plugin cannot run without, in ONE place so both pipelines and the settings page
    /// answer the same question.
    /// <para>
    /// Only the TMDb key is mandatory. It is what resolves and corrects the ids the store, the ranking
    /// and tvsubtitles.net's upload comment are all keyed on, in both directions and for both sources —
    /// without it neither direction can do its job, so the run is refused up front with the field named
    /// instead of failing later at the first call that needs it.
    /// </para>
    /// </summary>
    /// <remarks>
    /// TM-14 (operator order 15.11.2026, found by the testbench run): the question was already asked
    /// <b>per source and direction</b>, because credentials do not belong to the plugin, they belong to
    /// what the run is going to do. A run that only asks tvsubtitles.net never logs in to SubDL, so
    /// demanding the SubDL login pair refused a run that could have worked — measured on jf-test: two
    /// cycles died on credentials that the configured sources never needed.
    /// <para>
    /// TM-01 narrows that to its end: SubDL's own credentials are a SOURCE question, not a run
    /// question. A missing API key or login pair no longer refuses anything — the source simply does
    /// not take part (<see cref="IsConfiguredForUpload"/>, <see cref="IsConfiguredForDownload"/>) and
    /// the run says so in one line. The refusal that remains is the TMDb key alone.
    /// </para>
    /// <para>
    /// UP-25 and this rule do not contradict each other. The dry run makes no API call at all, so it
    /// NEEDS no credentials and is never refused for missing ones — that is what it means for a dry run
    /// to walk the same decision path: it is not asked to log in. Live, a source that is not configured
    /// does not take part. One rule about needing (dry run: nothing) and one about taking part (both
    /// modes, live binding), and the second one is the general one.
    /// </para>
    /// </remarks>
    /// <returns>The human-readable labels of every missing MANDATORY credential; empty when complete.</returns>
    public List<string> MissingCredentials()
    {
        var missing = new List<string>();

        // TM-01: the only mandatory key. See the remarks above for why nothing else is demanded here,
        // and for how that stands beside the dry-run rule (UP-25).
        if (string.IsNullOrWhiteSpace(TmdbApiKey))
        {
            missing.Add("TMDb API key (v3)");
        }

        return missing;
    }

    /// <summary>
    /// TM-01: is this source configured for the UPLOAD direction?
    /// <para>
    /// The SubDL login pair authenticates the upload (its three steps carry a Bearer token from
    /// /login); tvsubtitles.net takes no credentials at all, so there is nothing to configure. This is
    /// the second half of "may this source take part" — <see cref="IsUploadEnabled"/> is the first —
    /// and the pipelines ask both, right before a source starts.
    /// </para>
    /// </summary>
    /// <param name="provider">The subtitle source asked about.</param>
    /// <returns>True when this source has what its upload path needs.</returns>
    public bool IsConfiguredForUpload(SubtitleProvider provider) =>
        // CF-23: the rule stands ONCE in SourceSwitches.ReadyForUpload (per source key) — here
        // it is only asked with this source's key.
        HasProvider(provider) && SourceSwitches.ReadyForUpload(SourceSwitches.KeyOf(provider), this);

    /// <summary>
    /// TM-01: is this source configured for the DOWNLOAD direction?
    /// <para>
    /// The SubDL API key authenticates the search, the file fetch and the quota read — the download
    /// direction and nothing else. Without it SubDL cannot search, so the source steps aside instead of
    /// taking the run down with a 403 on its first call.
    /// </para>
    /// </summary>
    /// <param name="provider">The subtitle source asked about.</param>
    /// <returns>True when this source has what its download path needs.</returns>
    public bool IsConfiguredForDownload(SubtitleProvider provider) =>
        // CF-23: the same one rule in SourceSwitches.ReadyForDownload.
        HasProvider(provider) && SourceSwitches.ReadyForDownload(SourceSwitches.KeyOf(provider), this);

    /// <summary>
    /// Gets or sets the REQUIRED TMDB API key (v3), the TMDb-authoritative source for
    /// id resolution (UP-15/TM-01, user decision 25.09.2026). It resolves missing
    /// IMDb/TMDb ids, corrects Jellyfin's ids, and decides film vs series.
    /// Empty/null → nothing runs: a run without the key is refused up front (TM-01),
    /// because the id resolution it feeds is not optional in either direction. The GUI
    /// refuses to save an empty key.
    /// </summary>
    public string TmdbApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Legacy property (): the own-account mySubtitles fetch that ran before
    /// upload was removed on 08.09.2026 — own uploads already appear in the normal
    /// search results, so the extra fetch was redundant. Kept for deserialization
    /// only; the value is no longer read by any code path. Since UP-40 the duplicate
    /// decision happens in postprocessing (mySubtitles sweep).
    /// </summary>
    public bool QaOwnUploadCheck { get; set; } = true;

    /// <summary>
    /// UP-11 (user decision 10.09.2026): resolve 'und' (undefined-language) subtitle
    /// streams via language detection before upload. ON: the detected language replaces
    /// the tag and the stream uploads normally; detection failure → skip. OFF: every
    /// 'und' stream is removed from the upload set (skip, logged). Default: on.
    /// </summary>
    public bool UploadResolveUnd { get; set; } = true;

    #endregion

    #region Provider switches (CF-13/CF-13)

    /// <summary>
    /// CF-13 (operator order 15.11.2026): is the DOWNLOAD direction on for this source?
    /// SubDL: the per-provider switch answers; while it is null the legacy <see cref="DownloadEnabled"/>
    /// answers, so a configuration written before the split keeps its meaning.
    /// CF-13: tvsubtitles.net has no legacy value — an undecided tvst download is ON (the operator's
    /// default), an explicitly stored false is OFF.
    /// A source with no provider wired in is always off (CF-13) — see <see cref="HasProvider"/>.
    /// </summary>
    /// <param name="provider">The subtitle source asked about.</param>
    /// <returns>True when the download direction runs for this source.</returns>
    public bool IsDownloadEnabled(SubtitleProvider provider) =>
        // CF-23: the ranking (own file → legacy value → default) stands ONCE in
        // SourceSwitches.DownloadOn and is only asked here with the source's key. That way
        // there is no second place where a legacy value would be read differently than the flow reads it.
        HasProvider(provider) && SourceSwitches.DownloadOn(SourceSwitches.KeyOf(provider), this);

    /// <summary>
    /// Gets a value indicating whether the DOWNLOAD direction runs at all — for ANY source.
    /// TM-14 (operator order 15.11.2026): the tasks and the cycle gates used to ask this question of
    /// SubDL alone, so switching SubDL off and tvsubtitles on made the whole direction look disabled and
    /// the run was skipped with "Download pipeline disabled" although a source wanted to work.
    /// </summary>
    public bool AnyDownloadEnabled =>
        Array.Exists(Enum.GetValues<SubtitleProvider>(), IsDownloadEnabled);

    /// <summary>
    /// Gets a value indicating whether the UPLOAD direction runs at all — for ANY source (TM-14).
    /// </summary>
    public bool AnyUploadEnabled =>
        Array.Exists(Enum.GetValues<SubtitleProvider>(), IsUploadEnabled);

    /// <summary>
    /// TM-28: a cycle may run for a direction OR for the library id correction worker.
    /// This is the single gate the scheduler and the task pre-checks ask.
    /// </summary>
    public bool AnyCycleEnabled =>
        AnyDownloadEnabled || AnyUploadEnabled || CorrectLibraryIdsEnabled;

    /// <summary>
    /// CF-13: is the UPLOAD direction on for this source? Same answering order as
    /// <see cref="IsDownloadEnabled"/>: provider switch first, legacy <see cref="UploadEnabled"/> as fallback.
    /// </summary>
    /// <param name="provider">The subtitle source asked about.</param>
    /// <returns>True when the upload direction runs for this source.</returns>
    public bool IsUploadEnabled(SubtitleProvider provider) =>
        // CF-23: the same one ranking as with the download (SourceSwitches.UploadOn).
        HasProvider(provider) && SourceSwitches.UploadOn(SourceSwitches.KeyOf(provider), this);

    /// <summary>
    /// CF-13 (continued by TM-11/CF-13/TM-14): does a provider exist for this source? Every
    /// address of the tvst family has a client, a pipeline branch, a route and an endpoint pair; the
    /// question now only answers the "is this source served at all" switch-off case and stays the one
    /// place a caller asks it (<see cref="IsDownloadEnabled"/>, <see cref="IsUploadEnabled"/>).
    /// </summary>
    public static bool HasProvider(SubtitleProvider provider) =>
        // CF-23: "does this source exist in THIS build" is answered by the registry via its seat —
        // an enumeration of all four names stood here until CF-22.
        Sources.SourceRegistry.Seat(SourceSwitches.KeyOf(provider)) is not null;

    /// <summary>
    /// CF-13: the operator-facing reason a switch is inert, or null when it works. The page prints it
    /// under the switch; the worker-off note uses the same sentence so there is one wording, not two.
    /// <para>
    /// TM-14: the family appears as ONE source, with its two addresses and the media type that
    /// decides between them — not as two sources next to SubDL. The upload of the film address is
    /// blocked until an evidenced language mapping (TM-14); the sentence says that instead of declaring the switch
    /// ineffective.
    /// </para>
    /// </summary>
    /// <param name="provider">The subtitle source asked about.</param>
    /// <returns>The reason, or null when the source is wired in.</returns>
    public static string? MissingProviderReason(SubtitleProvider provider) => provider switch
    {
        SubtitleProvider.TvSubtitles => "tvst — one source with two addresses: tvsubtitles.net for series, "
            + "moviesubtitles.org for films. Which one is asked follows the media kind. Season packs and "
            + "the HI pool stay with SubDL.",
        SubtitleProvider.MovieSubtitles => "tvst (film address) — moviesubtitles.org for films. "
            + "Download: on by default. Upload: blocked until the language mapping is proven (TM-14).",
        SubtitleProvider.OpenSubtitles => "opensubtitles.com — films and series over a REST interface. "
            + "Download: on by default (daily quota, 20 fetches free). Upload: beta route without effect, "
            + "off by default.",
        SubtitleProvider.Subsource => "subsource.net — films and series over a REST interface. "
            + "Download: on by default (free key, 60 requests per minute). "
            + "Upload: no route exists, download only.",
        SubtitleProvider.Subf2m => "subf2m.co — films and series, an HTML page without an interface and "
            + "without access. Download: on by default. Season archives behind two switches, plus a filter "
            + "on the rating good. Upload and reporting: no route exists.",
        SubtitleProvider.Wyzie => "wyzie.io — films and series over one REST interface in front of "
            + "thirteen subtitle libraries (NATO codenames). Download: on by default. The four free "
            + "libraries are on, the nine Pro libraries are switches that stand off; machine-translated "
            + "rows are dropped unless the AI switch is on. Upload and reporting: no route exists.",
        SubtitleProvider.Yts => "yts-subs.com — films only, an HTML page without interface and without "
            + "access. Download: on by default (IMDb id as the key, no account). Upload and reporting: "
            + "no route exists.",
        _ => null,
    };
    /// TM-14 (operator clarification 15.11.2026: "Seperate into subdl and tvst. Tvst is splitted into
    /// tvst and moviesub itself"): the configured order on FAMILY level.
    /// <para>
    /// TWO values, not three: SubDL and the tvst family. The family is split into two addresses —
    /// tvsubtitles.net (series) and moviesubtitles.org (films) — and the media type from TMDb decides
    /// which of the two is asked (<c>Api.Endpoints.SourceOrder.FamilyPage</c>). "tvst first" therefore
    /// means tvsubtitles.net first for a series and moviesubtitles.org first for a film, SubDL after it
    /// in both cases. A third value would be a position for an address, and the addresses are not
    /// sources.
    /// </para>
    /// </summary>
    public enum DownloadSourceOrder
    {
        /// <summary>SubDL first, the tvst family (its page for this media type) when SubDL has nothing.</summary>
        SubdlFirst = 0,

        /// <summary>
        /// The tvst family first — tvsubtitles.net for a series, moviesubtitles.org for a film — and
        /// SubDL when that page has nothing (the default, TM-14).
        /// </summary>
        TvSubtitlesFirst = 1,
    }

    #endregion

    #region Status counters (LG-03/M24): cumulative, persisted in the plugin config

    /// <summary>Gets or sets the total subtitles uploaded (all runs).</summary>
    public long StatusUploaded { get; set; }

    /// <summary>Gets or sets the total subtitles downloaded (all runs).</summary>
    public long StatusDownloaded { get; set; }

    /// <summary>Statistics period start (UTC) — set on "Reset statistics",
    /// shown as "since" in the one-line stats display.</summary>
    public DateTime? StatusStatsSinceUtc { get; set; }

    #endregion
}