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

using System.Threading;
using System.Threading.Tasks;
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Sources.Addic7ed;
using Jellyfin.Plugin.SubScribe.Sources.Msub;
using Jellyfin.Plugin.SubScribe.Sources.Os;
using Jellyfin.Plugin.SubScribe.Sources.Subdl;
using Jellyfin.Plugin.SubScribe.Sources.Subf2m;
using Jellyfin.Plugin.SubScribe.Sources.Subsource;
using Jellyfin.Plugin.SubScribe.Sources.Tvst;

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// F-M682: the ONE place that builds the engines. No reflection scan, no DI container, no
/// service locator — the list stands here in the source, so a reader sees it in one line.
/// <para>
/// The registration is the only place that may know source names: every engine gets its
/// key from its own class, and the flow asks for it later via
/// <see cref="PackSlot"/> respectively <see cref="With"/>. Wiring a new source means:
/// write an engine and add one line here.
/// </para>
/// <para>
/// The engines are built from the configuration, that is WITH the operator's switches: they
/// are handed the <see cref="SourceEngineContext"/> (HttpClient, archive cache, logger, timer and the
/// clients already carrying their credentials) and create none of that themselves
/// (F-M682, boundary rule b).
/// </para>
/// </summary>
public sealed class SourceRegistry
{
    private readonly IReadOnlyList<ISourceEngine> _engines;
    private readonly IReadOnlyList<ISourceMaintenance> _maintenance;
    private readonly IReadOnlyList<ISourceStatus> _status;

    /// <summary>
    /// F-M768: the SEATS of all sources of this build — ONE line per source, and the only place where
    /// a new source is registered. A seat says what the source is and can do (key,
    /// family, media types, main search, peculiarities); the switches of a run are added when the
    /// registry is built.
    /// <para>
    /// The flow reads ONLY here now: order, off-gating, off-state, provenance name and the
    /// peculiarities of a source therefore sit in one place instead of as a <c>case</c> branch in two dozen
    /// files.
    /// </para>
    /// </summary>
    public static IReadOnlyList<SourceCapabilities> Seats { get; } =
        // F-M833 (operator announcement 30.11.2026: "please sort subsource to pos 3 in the
        // order by default"): subsource.net sits on the third seat, behind SubDL and
        // tvsubtitles, ahead of moviesubtitles and opensubtitles. The line here is the order —
        // cards, registers and the query fallback read it (F-M767/F-M768).
        // F-M836 (operator announcement 30.11.2026: "Ss is no.1. subdl is no. 2. Tvst is no. 3. Mst is no.4.
        // os is no. 5"): the default order is set anew — the fifth source leads.
        // F-M933 (operator announcement 09.12.2026: "or: right above tvst"): subf2m.co sits directly ABOVE
        // tvsubtitles.net, that is in place 3 — subsource.net, SubDL.com, subf2m.co, tvsubtitles.net,
        // moviesubtitles.org, opensubtitles.com.
        // F-M1118 (operator instruction 20.12.2026: "in der sortierreihenfolge bitte standardmäßig
        // vorletzter vor os"): wyzie.io sits second-to-last, directly in front of opensubtitles.com.
        // F-M1120 (operator instruction 20.12.2026: "bitte einbauen, vor moviesubtitles"):
        // yts-subs.com sits directly in front of moviesubtitles.org — it answers faster and carries
        // far more films there, but its strength is English, so it must not stand before the
        // German-carrying sources.
        // F-M1126 (operator instruction 20.12.2026: "Sitzplatz DIREKT VOR tvst"): addic7ed.com sits
        // directly in front of tvsubtitles.net — both media types, German included, but it is addressed
        // by NAME only, so a run that knows just an id cannot enter it and it must not lead.
        // F-M1127 (Bedieneranweisung 20.12.2026): "1. subsource, 2: sub2fm, 3: addic7ed, 4: tvst,
        // 5: yts-subs, 6: mst, 7: subdl 8: os, 9: wyzie" — die Vorgabe der Reihenfolge, nicht die
        // gespeicherte Liste des Bedieners (die weiter Vorrang hat).
        new[] { SubsourceEngine.Seat, Subf2mEngine.Seat, Addic7edEngine.Seat, TvstEngine.Seat, Yts.YtsEngine.Seat, MsubEngine.Seat, SubdlEngine.Seat, OsEngine.Seat, Wyzie.WyzieEngine.Seat };

    /// <summary>F-M768: the seat of a source, or null for a name this build does not know.</summary>
    /// <param name="key">The source key.</param>
    /// <returns>The seat, or null.</returns>
    public static SourceCapabilities? Seat(string? key) =>
        string.IsNullOrWhiteSpace(key)
            ? null
            : Seats.FirstOrDefault(s => string.Equals(s.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// F-M768: the seat of the MAIN SEARCH — the source whose query runs the id check, the backfill, the
    /// HI pool and the quota paths. Exactly one source reports the capability.
    /// </summary>
    /// <returns>The seat of the main search, or null when no source carries it.</returns>
    public static SourceCapabilities? MainSearchSeat => Seats.FirstOrDefault(s => s.IsMainSearch);

    /// <summary>
    /// F-M768: is the DOWNLOAD direction of the main search on? The question stood as
    /// <c>config.IsDownloadEnabled(SubtitleProvider.Subdl)</c> in the flow; now the capability
    /// (<see cref="SourceCapabilities.IsMainSearch"/>) selects the source, and its switch answers.
    /// </summary>
    /// <param name="config">The configuration, or null.</param>
    /// <returns>True when the main search may download.</returns>
    public static bool MainSearchDownloadOn(PluginConfiguration? config)
        => SourceSwitches.DownloadOn(MainSearchSeat?.Key ?? string.Empty, config);

    /// <summary>F-M768: is the UPLOAD direction of the main search on?</summary>
    /// <param name="config">The configuration, or null.</param>
    /// <returns>True when the main search may upload.</returns>
    public static bool MainSearchUploadOn(PluginConfiguration? config)
        => SourceSwitches.UploadOn(MainSearchSeat?.Key ?? string.Empty, config);

    /// <summary>
    /// F-M768: does the family's series address run in this direction? The quota probe and the
    /// queuing asked exactly this one address until now (<c>IsDownloadEnabled(SubtitleProvider.TvSubtitles)</c>);
    /// the answer stays the same, the source is merely selected via its capabilities.
    /// </summary>
    /// <param name="config">The configuration, or null.</param>
    /// <returns>True when the family's series address may download.</returns>
    public static bool FamilySeriesDownloadOn(PluginConfiguration? config)
        => Seats.Any(seat => seat.Family.Length > 0
            && seat.ServesSeries
            && SourceSwitches.DownloadOn(seat.Key, config));

    private SourceRegistry(
        IReadOnlyList<ISourceEngine> engines,
        IReadOnlyList<ISourceMaintenance> maintenance,
        IReadOnlyList<ISourceStatus> status,
        Wyzie.WyzieEngine? wyzie = null)
    {
        _engines = engines;
        _maintenance = maintenance;
        _status = status;
        WyzieEngineInstance = wyzie;
    }

    /// <summary>Gets the engines in the order in which they are asked.</summary>
    public IReadOnlyList<ISourceEngine> Engines => _engines;

    /// <summary>
    /// F-M1162: the wyzie engine BEFORE its wrappers. Its reset ping needs the engine itself — the
    /// list above carries <c>Seal(CachedSearchEngine(AuditedSourceEngine(…)))</c>, so a lookup by type
    /// there never finds it (measured 26.12.2026: "<c>wyzie reset ping skipped: no key configured</c>"
    /// on two instances whose key was demonstrably set, once proven by the API revealing it and once by
    /// the source answering with HTTP 200 while an unkeyed call answers 401).
    /// </summary>
    public Wyzie.WyzieEngine? WyzieEngineInstance { get; }

    /// <summary>
    /// F-M729: the sources that offer their account upkeep (list submissions, withdraw) — a
    /// SECOND, optional contract next to the four jobs. Whoever does not implement it is simply
    /// missing here; the flow asks no source for its name.
    /// </summary>
    public IReadOnlyList<ISourceMaintenance> Maintenance => _maintenance;

    /// <summary>
    /// F-M730: every source's self-report — the THIRD, narrow contract. Every source can fulfil it
    /// (including one without an account), and the status page only paints what comes back here.
    /// </summary>
    public IReadOnlyList<ISourceStatus> Status => _status;

    /// <summary>Gets the keys of the engines, in the same order.</summary>
    public IReadOnlyList<string> Keys
        => _engines.Select(e => e.Capabilities.Key).ToList();

    /// <summary>
    /// F-M682: builds the engines of this build from the configuration.
    /// <para>
    /// The SubDL client comes from the plugin and already carries its credentials; if it is missing, one
    /// is built over the supplied HttpClient. tvst and the movie address likewise — the supplied client, if it
    /// exists, otherwise one over the same HttpClient and the same archive cache.
    /// </para>
    /// </summary>
    /// <param name="context">What the plugin hands the engine.</param>
    /// <param name="config">The settings of this run (operator switches).</param>
    /// <returns>The registration.</returns>
    public static SourceRegistry Build(SourceEngineContext context, PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(config);

        // F-M683: the migration runs ONCE (marker in `sources/`), afterwards the engines read from their
        // own files. It sits here because every source is built exactly once here anyway —
        // a second place where someone would have to remember it would be a place where it gets forgotten.
        SourceSettingsSeed.Ensure(context.DataFolder, config);

        // F-M691: carry over the direction switches where they still sit in the plugin configuration.
        // A marker of its own so that the carry-over also reaches an instance whose migration
        // (F-M683) ran long ago.
        var richtungen = SourceSettingsSeed.EnsureDirectionSwitches(context.DataFolder, config);
        _ = SourceSettingsSeed.EnsureSubdlSwitches(context.DataFolder, config);   // F-M711
        if (richtungen.Count > 0)
        {
            context.Logger?.LogInformation(
                "[Sub Scribe] the upload/download switch of {Count} source(s) now lives in their own file "
                + "(F-M691): {Keys}",
                richtungen.Count,
                string.Join(", ", richtungen));
        }

        // F-M694: carry over the account password (old value from the plugin configuration), marker of its own.
        var zugang = SourceSettingsSeed.EnsureCredentials(context.DataFolder, config);
        if (zugang.Count > 0)
        {
            context.Logger?.LogInformation(
                "[Sub Scribe] the account password of {Count} source(s) now lives in their own file "
                + "(F-M694): {Keys}",
                zugang.Count,
                string.Join(", ", zugang));
        }

        // F-M693: the same carry-over for packs and report, marker of its own.
        var faehigkeiten = SourceSettingsSeed.EnsureCapabilitySwitches(context.DataFolder, config);
        if (faehigkeiten.Count > 0)
        {
            context.Logger?.LogInformation(
                "[Sub Scribe] the packs and report switch of {Count} source(s) now lives in their own file "
                + "(F-M693): {Keys}",
                faehigkeiten.Count,
                string.Join(", ", faehigkeiten));
        }

        // F-M654: SubDL always sits in the pack slot — this source's switch decides one level
        // higher whether the run packs at all, not this list. That is the state before F-M682 and it
        // stays so: the rework changes the answer, not the scope.
        // F-M683/F-M729: this source's file is read ONCE and used by both contracts —
        // the four jobs and the account upkeep therefore see the same credentials.
        var subdlSettings = Settings(context, SubdlEngine.SourceKey, SubdlEngine.Declared);
        var subdlClient = context.Subdl ?? new Api.ScribeApiClient(context.Http);

        var subdl = new SubdlEngine(subdlClient, context, seasonPacks: true, subdlSettings);

        // F-M495: the second source hangs on ITS upload switch — the question is answered here from the
        // configuration, not in the flow by name.
        var tvst = new TvstEngine(
            context.Tvst,
            context,
            seasonPacks: config.IsUploadEnabled(SubtitleProvider.TvSubtitles),
            Settings(context, TvstEngine.SourceKey, TvstEngine.Declared));

        var msub = new MsubEngine(
            context.Msub, context, Settings(context, MsubEngine.SourceKey, MsubEngine.Declared));

        // The fourth source: it reads its credentials (consumer key, account, password) from its
        // own file and is handed the run's HttpClient — it builds neither client nor
        // connection itself. It knows no operator upload switch in the plugin configuration;
        // its switch sits in its own file, as with the others.
        var os = new OsEngine(context, Settings(context, OsEngine.SourceKey, OsEngine.Declared));

        // The fifth source: it reads its key from its own file and is handed the run's
        // HttpClient. It knows no upload switch because it has no upload path.
        var subsource = new SubsourceEngine(
            context, Settings(context, SubsourceEngine.SourceKey, SubsourceEngine.Declared));

        // subf2m.co: no credentials, no API — it reads HTML. Like subsource.net it has
        // no upload path; its download switch and its pack switches sit in its own file.
        var subf2m = new Subf2mEngine(
            null,
            context,
            seasonPacks: config.IsUploadEnabled(SubtitleProvider.Subf2m),
            Settings(context, Subf2mEngine.SourceKey, Subf2mEngine.Declared));

        // yts-subs.com: no credentials, no API — it reads HTML and is addressed by IMDb id. Films
        // only, one file per row, no container.
        var yts = new Yts.YtsEngine(
            null,
            context,
            seasonPacks: false,
            Settings(context, Yts.YtsEngine.SourceKey, Yts.YtsEngine.Declared));

        // F-M1126: addic7ed.com — no credentials and no interface, it reads HTML and is addressed by
        // NAME. Both media types, one file per row, no container and no upload route.
        var addic7ed = new Addic7edEngine(
            null,
            context,
            seasonPacks: false,
            Settings(context, Addic7edEngine.SourceKey, Addic7edEngine.Declared));

        // wyzie.io: one interface in front of thirteen libraries, addressed by NATO codenames. Its key
        // and its library switches sit in its own file; there is no upload route and no container.
        var wyzie = new Wyzie.WyzieEngine(
            null,
            context,
            seasonPacks: false,
            Settings(context, Wyzie.WyzieEngine.SourceKey, Wyzie.WyzieEngine.Declared));

        // F-M684: every engine goes ONCE through the speaking wrapper — one debug line per job, one
        // visible line per error case, one counter per source. The wrapper passes capabilities and fields
        // on unchanged; the flow notices nothing of it.
        // F-M769: and afterwards ONCE through the switch wrapper — it folds the direction switches
        // of this run (own file, then old value) and the question "is what this source needs present"
        // into the capabilities. The flow then reads `Capabilities.DownloadEnabled`, not the
        // configuration.
        // F-M994: the run's target languages. The wrapper asks the source for them ONCE and filters
        // out what is ordered for each request afterwards — so a query with fewer
        // languages meets the answer of the broader query.
        var ziele = (config.DownloadLanguages ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var gehoert = new ISourceEngine[]
        {
            // F-M833: the order in which the sources are asked is the seat row — this list is the
            // second bearer of the same statement (the check run compares both lists, T476).
            // F-M1127: the default order of 20.12.2026 — subsource, subf2m, addic7ed, tvst, yts,
            // msub, subdl, os, wyzie.
            Seal(new CachedSearchEngine(new StrikeGuardEngine(new AuditedSourceEngine(subsource, context.Logger, config.LogMode)), context.Logger, ziele), config),
            Seal(new CachedSearchEngine(new StrikeGuardEngine(new AuditedSourceEngine(subf2m, context.Logger, config.LogMode)), context.Logger, ziele), config),
            Seal(new CachedSearchEngine(new StrikeGuardEngine(new AuditedSourceEngine(addic7ed, context.Logger, config.LogMode)), context.Logger, ziele), config),
            Seal(new CachedSearchEngine(new StrikeGuardEngine(new AuditedSourceEngine(tvst, context.Logger, config.LogMode)), context.Logger, ziele), config),
            Seal(new CachedSearchEngine(new StrikeGuardEngine(new AuditedSourceEngine(yts, context.Logger, config.LogMode)), context.Logger, ziele), config),
            Seal(new CachedSearchEngine(new StrikeGuardEngine(new AuditedSourceEngine(msub, context.Logger, config.LogMode)), context.Logger, ziele), config),
            Seal(new CachedSearchEngine(new StrikeGuardEngine(new AuditedSourceEngine(subdl, context.Logger, config.LogMode)), context.Logger, ziele), config),
            Seal(new CachedSearchEngine(new StrikeGuardEngine(new AuditedSourceEngine(os, context.Logger, config.LogMode)), context.Logger, ziele), config),
            Seal(new CachedSearchEngine(new StrikeGuardEngine(new AuditedSourceEngine(wyzie, context.Logger, config.LogMode)), context.Logger, ziele), config),
        };

        // F-M729: the account upkeep stands next to the four jobs. Today only SubDL can do it —
        // tvsubtitles carries no submission list, moviesubtitles has no upload.
        var pflege = new ISourceMaintenance[]
        {
            new Subdl.SubdlMaintenance(context, subdlSettings),
        };

        return new SourceRegistry(gehoert, pflege, StatusEngines(context, subdlSettings), wyzie);
    }

    /// <summary>
    /// F-M729: builds ONLY the account upkeep — for callers that run no cycle and therefore need neither the
    /// search clients of the sources nor the four jobs (the upload catch-up). The boundary rules
    /// apply unchanged: the HttpClient is handed in, not created.
    /// </summary>
    /// <param name="context">What the plugin hands over (HttpClient, logger, timer).</param>
    /// <param name="config">The settings (not read today, stays in the signature for the call).</param>
    /// <returns>The registration with an empty job list.</returns>
    public static SourceRegistry BuildMaintenance(SourceEngineContext context, PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(context);

        var subdlSettings = Settings(context, SubdlEngine.SourceKey, SubdlEngine.Declared);
        var pflege = new ISourceMaintenance[]
        {
            new Subdl.SubdlMaintenance(context, subdlSettings),
        };

        _ = config;
        return new SourceRegistry(Array.Empty<ISourceEngine>(), pflege, StatusEngines(context, subdlSettings));
    }

    /// <summary>
    /// F-M733: the quota, LIVE — the run's answer. It is that of the FIRST source in
    /// registry order that carries a quota (<c>CanQuota</c>), and that is SubDL.
    /// <para>
    /// WHY THE FIRST AND NOT JUST ANY. Since the fourth source exists, TWO sources carry a
    /// quota, and both numbers mean something different: SubDL counts requests and fetches PER HOUR
    /// (the run's rhythm, <c>UploadsPerHour</c>, hangs on these counters), opensubtitles.com counts
    /// FETCHES PER DAY (20 free, VIP 1000). An answer that carries sometimes one and sometimes the other number
    /// would not be comparable — and the run that reads it would brake itself with a
    /// daily budget. That is why the one answer of the run stays SubDL's: same source, same
    /// number, same behaviour as before the fourth source. Whoever needs the quota of ONE source
    /// asks it by its key (<see cref="QuotaAsync(string?, bool, CancellationToken)"/>).
    /// </para>
    /// </summary>
    /// <param name="forDownload">True for the download counter, false for search/upload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome plus numbers, when the source names any.</returns>
    public Task<SourceQuotaAnswer> QuotaAsync(bool forDownload, CancellationToken ct)
        => QuotaAsync(null, forDownload, ct);

    /// <summary>
    /// F-M733: the quota of ONE source, via its key (<c>subdl</c>, <c>os</c>, …) — the
    /// unambiguous answer, since two sources carry a quota. Without a key the first
    /// source of the registry that carries one answers (see <see cref="QuotaAsync(bool, CancellationToken)"/>).
    /// </summary>
    /// <param name="key">The source key, or null for the run's default.</param>
    /// <param name="forDownload">True for the download counter, false for search/upload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome plus numbers, when the source names any.</returns>
    public async Task<SourceQuotaAnswer> QuotaAsync(string? key, bool forDownload, CancellationToken ct)
    {
        foreach (var engine in _engines)
        {
            if (!engine.Capabilities.CanQuota)
            {
                continue;
            }

            if (key is { Length: > 0 }
                && !string.Equals(engine.Capabilities.Key, key, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var status in _status)
            {
                if (string.Equals(status.Key, engine.Capabilities.Key, StringComparison.Ordinal))
                {
                    return await status.QuotaAsync(forDownload, ct).ConfigureAwait(false);
                }
            }
        }

        return new SourceQuotaAnswer(
            SourceQuotaState.Unreadable,
            Reason: key is { Length: > 0 } ? "this source offers no quota" : "no source offers a quota");
    }

    /// <summary>
    /// F-M730: builds ONLY the self-report — for the status page, which runs no cycle.
    /// </summary>
    /// <param name="context">What the plugin hands over (HttpClient, logger, timer).</param>
    /// <param name="config">The plugin settings (not read today: the credentials sit in the source files).</param>
    /// <returns>The registration with an empty job list.</returns>
    public static SourceRegistry BuildStatus(SourceEngineContext context, PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(context);

        var subdlSettings = Settings(context, SubdlEngine.SourceKey, SubdlEngine.Declared);
        _ = config;
        return new SourceRegistry(
            Array.Empty<ISourceEngine>(),
            Array.Empty<ISourceMaintenance>(),
            StatusEngines(context, subdlSettings));
    }

    /// <summary>
    /// F-M730: the self-report of all three sources. SubDL knows the most (account and quota), the
    /// other two answer only the question of reachability — the only one they can
    /// answer themselves.
    /// </summary>
    /// <param name="context">What the plugin hands over.</param>
    /// <param name="subdlSettings">The settings read from SubDL.</param>
    /// <returns>The list in display order.</returns>
    private static ISourceStatus[] StatusEngines(SourceEngineContext context, SourceSettings subdlSettings) =>
        new ISourceStatus[]
        {
            new Subdl.SubdlStatus(context, subdlSettings),
            // F-M1063: tvsubtitles.net measures 11.9 s to its start page — with the 20 s of the
            // other lights that is too tight, so exactly this light gets its own limit.
            new ReachabilityStatus(
                Tvst.TvstEngine.SourceKey, "tvst", "tvst (tvsubtitles.net)", Api.TvSubtitlesClient.BaseUrl, context,
                zeitlimit: TimeSpan.FromSeconds(40)),
            // F-M871: mst carries movies only — the line therefore names what the source answered last
            // ("films only", an error of the site, or nothing).
            new ReachabilityStatus(
                Msub.MsubEngine.SourceKey,
                "mst",
                "mst (moviesubtitles.org)",
                Api.MovieSubtitlesClient.BaseUrl,
                context,
                zusatz: () => Msub.MsubEngine.LetzteAntwort,
                zeitlimit: TimeSpan.FromSeconds(25)),
            // The fourth source alone carries an ACCOUNT and can name its quota itself; it
            // reads its credentials from the same file as its four jobs (F-M683), which is why the
            // file is read a second time here and not passed through.
            new Os.OsStatus(context, Settings(context, Os.OsEngine.SourceKey, Os.OsEngine.Declared)),

            // The fifth source answers with ONE light: it carries no account whose quota it
            // could name (the API has no account endpoint) — it checks its key.
            new Subsource.SubsourceStatus(
                context, Settings(context, Subsource.SubsourceEngine.SourceKey, Subsource.SubsourceEngine.Declared)),

            // The sixth source: no account, no key — a light that knocks at the site.
            new ReachabilityStatus(
                Subf2m.Subf2mEngine.SourceKey,
                "subf2m",
                "subf2m (subf2m.co)",
                Subf2m.Subf2mClient.BaseUrl,
                context,
                zeitlimit: TimeSpan.FromSeconds(25)),

            // F-M1128: addic7ed.com sits between subf2m.co and tvsubtitles.net (F-M1127). No account,
            // no key on the search path — the light knocks at the site. Its pages are the slowest in the
            // row (a search measures 30 s and more), so exactly this light gets tvst's wide limit.
            new ReachabilityStatus(
                Addic7ed.Addic7edEngine.SourceKey,
                "addic7ed",
                "addic7ed (addic7ed.com)",
                Addic7ed.Addic7edClient.BaseUrl,
                context,
                zeitlimit: TimeSpan.FromSeconds(40)),

            // yts-subs.com: no account, no key — a light that knocks at the site.
            new ReachabilityStatus(
                Yts.YtsEngine.SourceKey,
                "yts",
                "yts-subs (yts-subs.com)",
                Yts.YtsClient.BaseUrl,
                context,
                zeitlimit: TimeSpan.FromSeconds(25)),

            // wyzie.io answers with one light and one counter: GET /usage is free on every key and
            // names balance, day limit and reset — a real quota, unlike the pure rate windows of
            // subsource.net.
            new Wyzie.WyzieStatus(
                context, Settings(context, Wyzie.WyzieEngine.SourceKey, Wyzie.WyzieEngine.Declared)),
        };

    /// <summary>
    /// F-M683: the settings of ONE source from its own file. No cache: the file
    /// is small, it is read once per run, and a cache would be the place where a
    /// change just saved would only arrive at the next restart.
    /// </summary>
    /// <param name="context">The run's context (carries the data folder).</param>
    /// <param name="key">The source key.</param>
    /// <param name="schema">This source's declaration.</param>
    /// <returns>The settings; the defaults without a data folder.</returns>
    public static SourceSettings Settings(SourceEngineContext context, string key, IReadOnlyList<SourceField> schema)
        => SourceSettingsFile.Load(context.DataFolder, key, schema, context.Logger);

    /// <summary>
    /// F-M769: puts THIS run's switches into the engine's capabilities. The
    /// registry thus answers every switch question with the same object the flow holds anyway.
    /// </summary>
    /// <param name="inner">The engine (already behind its speaking wrapper).</param>
    /// <param name="config">The settings of this run.</param>
    /// <returns>The engine with the switches folded in.</returns>
    private static ISourceEngine Seal(ISourceEngine inner, PluginConfiguration config)
        => new SwitchedEngine(inner, config);

    // F-M993: the answer store sits INSIDE (CachedSearchEngine around the engine), the switch OUTSIDE
    // (SwitchedEngine). That way the flow calls `SearchAsync` as before — and gets either the
    // stored answer or the source's.

    /// <summary>
    /// F-M769: the wrapper that writes the source's direction switch (own file, then old value) and its
    /// readiness into the capabilities. Everything else it passes on unchanged.
    /// </summary>
    private sealed class SwitchedEngine : ISourceEngine
    {
        private readonly ISourceEngine _inner;

        public SwitchedEngine(ISourceEngine inner, PluginConfiguration config)
        {
            ArgumentNullException.ThrowIfNull(inner);
            ArgumentNullException.ThrowIfNull(config);
            _inner = inner;

            SourceCapabilities caps = inner.Capabilities;

            // F-M945 (operator instruction 09.12.2026: "f2m and mst need none either"): "ready" asks
            // for what THIS source needs — not whether there is an account for it. The rule
            // stands in SourceSwitches since F-M768: only the main search demands its key, every
            // other one reads publicly or carries its credentials in its own file. Via
            // `IsConfiguredForDownload(provider)` all sources without an account entry counted as "not
            // ready" — measured on 09.12.2026, tvsubtitles, subf2m and moviesubtitles needed none.
            Capabilities = caps with
            {
                DownloadEnabled = SourceSwitches.DownloadOn(caps.Key, config),
                UploadEnabled = SourceSwitches.UploadOn(caps.Key, config),
                ReadyForDownload = SourceSwitches.ReadyForDownload(caps.Key, config),
                ReadyForUpload = SourceSwitches.ReadyForUpload(caps.Key, config),
            };
        }

        public SourceCapabilities Capabilities { get; }

        /// <summary>Gets the engine BEHIND this wrapper — for checks, not for the flow.</summary>
        public ISourceEngine Inner => _inner;

        public IReadOnlyList<SourceField> Fields => _inner.Fields;

        public Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
            => _inner.SearchAsync(request, ct);

        public Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
            => _inner.FetchAsync(request, ct);

        public Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
            => _inner.SendAsync(request, ct);

        public Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
            => _inner.ReportAsync(request, ct);
    }

    /// <summary>
    /// F-M769: the capabilities of ONE source as they apply in THIS run (with switches) — or null.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <returns>The capabilities, or null when this build does not build the source.</returns>
    public SourceCapabilities? Capabilities(string? key)
        => ByKey(key)?.Capabilities;

    /// <summary>F-M769: is the download switch of this source on in THIS run?</summary>
    /// <param name="key">The source key.</param>
    /// <returns>True when it may download.</returns>
    public bool DownloadOn(string? key) => Capabilities(key)?.DownloadEnabled ?? false;

    /// <summary>F-M769: is the upload switch of this source on in THIS run?</summary>
    /// <param name="key">The source key.</param>
    /// <returns>True when it may upload.</returns>
    public bool UploadOn(string? key) => Capabilities(key)?.UploadEnabled ?? false;

    /// <summary>F-M769: the engine of the MAIN SEARCH (capability <see cref="SourceCapabilities.IsMainSearch"/>), or null.</summary>
    public ISourceEngine? MainSearch => _engines.FirstOrDefault(e => e.Capabilities.IsMainSearch);

    /// <summary>
    /// F-M684: the engine BEHIND the wrapper, by its type — for checks and for callers that need
    /// a source's peculiarities. The flow does not use it; it knows only the contract.
    /// </summary>
    /// <typeparam name="T">The type of the engine.</typeparam>
    /// <returns>The engine, or null when this build does not build it.</returns>
    public T? Engine<T>()
        where T : class, ISourceEngine
        => _engines
            .Select(e => e switch
            {
                SwitchedEngine s => s.Inner,
                _ => e,
            })
            // F-M993: the answer store is a further wrapper — without this step
            // Engine<T>() would look straight through it into nothing (measured on 12.12.2026: NullReferenceException
            // in the sources run at the first line that expects a concrete engine).
            .Select(e => e is CachedSearchEngine cache ? cache.Inner : e)
            // F-M1177: der Waechter der Aussetzer sitzt zwischen Antwort-Speicher und Protokoll.
            // Ohne diesen Schritt faende Engine<T>() die konkrete Quelle nicht mehr (gemessen
            // 26.12.2026: NullReferenceException im sources-Lauf, 33 statt 616 Pruefungen).
            .Select(e => e is StrikeGuardEngine wache ? wache.Inner : e)
            .Select(e => e is AuditedSourceEngine huelle ? huelle.Inner : e)
            .OfType<T>()
            .FirstOrDefault();

    /// <summary>F-M682: looks up an engine.</summary>
    /// <param name="key">The source key.</param>
    /// <returns>The engine, or null when the source is not wired.</returns>
    public ISourceEngine? ByKey(string? key)
        => string.IsNullOrWhiteSpace(key)
            ? null
            : _engines.FirstOrDefault(e => string.Equals(e.Capabilities.Key, key, StringComparison.Ordinal));

    /// F-M682: the engines that report a capability — in question order. The flow works through this
    /// list instead of having a branch per source.
    /// </summary>
    /// <param name="capability">The capability asked for.</param>
    /// <returns>The engines that report it.</returns>
    public IReadOnlyList<ISourceEngine> With(Func<SourceCapabilities, bool> capability)
        => _engines.Where(e => capability(e.Capabilities)).ToList();

    /// <summary>
    /// F-M682: the sources that belong in the pack slot in THIS run — the "season pack" capability
    /// from the registry, not two hard-wired names in the flow.
    /// <para>
    /// The answer is the same as before the rework: with the tvst upload switch on
    /// <c>subdl, tvsubtitles</c>, otherwise <c>subdl</c> alone (F-M680 demands the same answer for every
    /// run that packs at all). The order is the order of the engines.
    /// </para>
    /// </summary>
    /// <returns>The keys of the slot's sources, in question order.</returns>
    public IReadOnlyList<string> PackSlot()
        => _engines.Where(e => e.Capabilities.CanSeasonPacks)
            .Select(e => e.Capabilities.Key)
            .ToList();

    /// <summary>
    /// F-M682: the sources that COULD accept containers but do not sit in the slot in this run —
    /// because their switch is off. The flow thus names the reason without knowing a source name
    /// (before, a comparison against <c>tvsubtitles</c> stood here).
    /// </summary>
    /// <returns>The keys of the sources the switch keeps out of the slot.</returns>
    public IReadOnlyList<string> PackSlotExcluded()
        => _engines.Where(e => e.Capabilities.CanOfferSeasonPacks && !e.Capabilities.CanSeasonPacks)
            .Select(e => e.Capabilities.Key)
            .ToList();
}
