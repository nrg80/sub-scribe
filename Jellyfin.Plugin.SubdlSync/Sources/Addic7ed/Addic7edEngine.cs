// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it under the terms of the
// GNU General Public License as published by the Free Software Foundation, either version 3 of the
// License, or (at your option) any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY;
// without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Language;

namespace Jellyfin.Plugin.SubScribe.Sources.Addic7ed;

/// <summary>
/// SR-29: addic7ed.com as the NINTH source — series and films, one file per row, and no upload.
/// <para>
/// WHY IT SITS WHERE IT SITS. The operator instruction of 20.12.2026 placed it directly in front of
/// tvsubtitles.net: the site carries both media types, holds German (measured: 16 German versions for
/// one season-1 episode) and names every file with version, completed state, HI mark, correction mark,
/// fetch counter and uploader. Its weakness is the way in: there is NO IMDb or TMDb route at all, so a
/// run that knows only an id cannot enter it — exactly this source therefore does not lead the German
/// sources, it follows them.
/// </para>
/// <para>
/// WHAT IT CANNOT DO, and that is measured: no upload (<c>/upload.php</c> and <c>/add.php</c> answer
/// 404 "You shouldn't be here"), no report route, no quota and no container (no ZIP, no torrent, no
/// "download all"; <c>/downloadmultiple.php</c> demands a login). Every one of those stands as a
/// statement of the capability and as a plain answer of the request — never as an empty success.
/// </para>
/// <para>
/// THE HANDLE CARRIES THE PAGE AND THE FILE: <c>a7ed:/movie/105322|/original/105322/3</c>. The page is
/// needed because a download WITHOUT a referer is answered with a 302 onto the episode page (measured);
/// the file path is taken over unchanged from the row, because the site's addressing mixes a language
/// segment (<c>/updated/11/…</c>) and a bare file index (<c>/original/…/3</c>) that no caller may
/// reconstruct.
/// <para>
/// ONE REQUEST PER LANGUAGE, because the site takes ONLY THE FIRST language of a list
/// (UP-50, measured 27.12.2026): <c>langs=|1|</c> answered 78 rows, <c>langs=|11|</c> 183, and
/// <c>langs=|1|11|</c> fell back to 78 — a list would silently drop the second language. The engine
/// therefore loops over the requested languages and asks each one on its own.
/// </para>
/// </summary>
public sealed class Addic7edEngine : ISourceEngine
{
    /// <summary>The key of the source.</summary>
    public const string SourceKey = "addic7ed";

    /// <summary>The handle of the search.</summary>
    public const string HandlePrefix = "a7ed:";

    /// <summary>Field: download direction.</summary>
    public const string FieldDownloadEnabled = "downloadEnabled";

    /// <summary>
    /// The self-report of this source — what the site IS, independent of the operator's switches.
    /// </summary>
    public static SourceCapabilities Seat { get; } = new SourceCapabilities
    {
        Key = SourceKey,
        DisplayName = "addic7ed.com",
        TabName = "addic7ed",
        ShortName = "addic7ed",
        CanUpload = false,
        CanReport = false,

        // Measured 20.12.2026: a series page, a season table, an episode page and a FILM page
        // (/movie/105322) all answer — and an episode page needs its language segment
        // (/serie/<show>/<S>/<E> without it answers 404).
        ServesSeries = true,
        ServesMovies = true,

        // The row carries an "Hearing Impaired" image and the page of a file repeats it.
        CanHearingImpaired = true,

        // : the site cannot be ASKED for the HI side — the filter field knows hd and hi, but one
        // answer carries both variants marked. The answer therefore serves both sides and the run sieves
        // the one it wants after reading.
        SearchSweepsBothHiSides = true,

        // : the season table is per season, the episode is filtered while reading — but the
        // handle and the candidate carry the episode, and the episode page of the fallback needs it in
        // the ADDRESS. The source is therefore asked per episode, like tvsubtitles.
        SearchTakesSeasonAlone = false,

        // No ZIP, no torrent, no "download all" (measured); /downloadmultiple.php answers 302 onto
        // /login.php without an account.
        CanOfferSeasonPacks = false,
        CanSeasonPacks = false,

        // WITHOUT this line the run never asks the source (SR-29 k).
        UsesEngineEndpoint = true,

        // The site is searched by NAME only. An IMDb id answers "0 results found", and the series page
        // carries neither an IMDb nor a TMDb id.
        SearchesByName = true,
        SearchesByImdb = false,
        SearchesByTmdb = false,
        SearchesByHash = false,

        // No key, no account, no allowance — nothing to read.
        CanQuota = false,

        // Measured: a burst of five requests at 0.3 s distance answered five times 200, no 429 and no
        // captcha; the answer times swung between 0.49 s and 1.34 s. One second between two requests is
        // the cushion the measurement supports.
        Pace = new SourcePace(UploadsPerHour: 0, MinCallPauseSeconds: 1),

        Language = SourceLanguages.Voice(SourceKey) ?? new SourceLanguageVoice(
            Addic7edLanguages.ToSite, Addic7edLanguages.FromSite, Addic7edLanguages.Supported),
    };

    /// <summary>The fields this source declares.</summary>
    public static IReadOnlyList<SourceField> Declared { get; } = new[]
    {
        // One switch and nothing else: there is no key, no account and no library to choose, and a
        // second field would claim a decision that does not exist.
        new SourceField(
            FieldDownloadEnabled,
            "Download",
            SourceFieldKind.Switch,
            Default: "true",
            Group: SourceField.Badges,
            Help: "Series and films; every row is one file — the site has no season pack."),
    };

    private readonly Addic7edClient _client;
    private readonly SourceEngineContext _context;
    private readonly SourceSettings _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="Addic7edEngine"/> class.
    /// </summary>
    /// <param name="client">The client, or null — then the engine builds it from the run's HttpClient.</param>
    /// <param name="context">What the plugin passes in.</param>
    /// <param name="seasonPacks">Does this source sit in the pack slot in this run? (Always no here.)</param>
    /// <param name="settings">The settings from this source's own file.</param>
    public Addic7edEngine(
        Addic7edClient? client, SourceEngineContext context, bool seasonPacks, SourceSettings? settings = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _settings = settings ?? SourceSettings.Empty(SourceKey, Declared);
        _client = client ?? new Addic7edClient(context.Http, context.Trace, context.Logger);

        _ = seasonPacks;

        Capabilities = Seat with
        {
            Diagnostics = new Addic7edDiagnostics(_client),
        };
    }

    /// <summary>Gets what this engine can do.</summary>
    public SourceCapabilities Capabilities { get; }

    /// <summary>Gets the declared fields.</summary>
    public IReadOnlyList<SourceField> Fields => Declared;

    /// <summary>Gets the settings that were read.</summary>
    public SourceSettings Settings => _settings;

    /// <summary>
    /// SR-38: two empty answers and the title is done for THIS run. Measured on 24.12.2026:
    /// addic7ed answered 398 questions with a 4 % hit rate and ate 87 % of the run time, because the
    /// same title was asked again for every single episode. The memory lives exactly as long as the
    /// engine, and the engine lives exactly one run.
    /// </summary>
    private readonly ConcurrentDictionary<string, int> _withoutFind = new(StringComparer.Ordinal);

    /// <summary>The number of empty answers after which a title is left alone for this run.</summary>
    private const int WithoutFindLimit = 2;

    /// <inheritdoc />
    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        _client.ResetStatus();

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "addic7ed.com is searched by name — the request carries none"));
        }

        if (request.IsSeries)
        {
            if (request.Season is not { } season || season < 1)
            {
                return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                    "addic7ed.com is addressed per season; the request names none"));
            }

            if (request.Episode is not { } episode || episode < 1)
            {
                return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                    "addic7ed.com is addressed per episode; the request names none"));
            }
        }

        // The languages are translated BEFORE anything is asked: a code the site does not carry is a
        // result of its own (as with tvsubtitles), and it must not cost a request.
        var languages = new List<(string Iso, string Id)>();
        foreach (string language in request.Languages)
        {
            string iso = SourceNeutral.IsoLanguage(language);
            string? id = Addic7edLanguages.ToSite(language);
            if (id is null)
            {
                return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                    "addic7ed.com has no language '" + language + "'"));
            }

            languages.Add((iso, id));
        }

        if (languages.Count == 0)
        {
            // The site is addressed per language and answers a language it does not know with its WHOLE
            // list — so a question without a language cannot be answered honestly.
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "addic7ed.com is addressed per language; the request names none"));
        }

        // SR-38: a title that stayed empty twice in this run is not asked a third time. The site's
        // own "nothing here" is not a fault of ours — it is an answer that holds for this run.
        string merkKey = SiteNumberCache.Fold(request.Name) + "|" + (request.IsSeries
            ? "S" + (request.Season ?? 0).ToString(CultureInfo.InvariantCulture)
            : "film");
        if (_withoutFind.TryGetValue(merkKey, out int empty) && empty >= WithoutFindLimit)
        {
            _context.Trace?.Invoke(
                $"addic7ed \"{request.Name}\" — twice empty, no longer asked for this run (SR-38)");
            return SourceSearchAnswer.Empty;
        }

        void Verbuchen(int hit)
        {
            if (hit > 0)
            {
                _withoutFind.TryRemove(merkKey, out _);
                return;
            }

            _withoutFind.AddOrUpdate(merkKey, 1, (_, previous) => previous + 1);
        }

        Addic7edResolve target;
        try
        {
            target = await _client
                .ResolveAsync(request.Name, request.IsSeries, request.Season ?? 0, request.Episode ?? 0, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
        }

        _context.Trace?.Invoke(
            $"addic7ed search \"{request.Name}\" — {target.Kind} {target.Note} (HTTP {target.Status})");

        if (target.Status is 429 or 503)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.RateLimited(null, target.Note));
        }

        if (target.Status == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.Transient(target.Note));
        }

        if (!target.Found)
        {
            // The site's own statement about its holdings is no fault of ours: no candidates, no strike.
            Verbuchen(0);
            return SourceSearchAnswer.Empty;
        }

        var candidates = new List<SourceCandidate>();

        if (target.Kind == "movie")
        {
            // ONE page carries every language of a film — the language is filtered while reading.
            string page = Addic7edClient.MoviePfad + target.Number.ToString(CultureInfo.InvariantCulture);
            Addic7edAnswer response = await PageBodyAsync(page, ct).ConfigureAwait(false);
            if (response.Error is not null)
            {
                return SourceSearchAnswer.Because(SourceFaultInfo.Transient(response.Error));
            }

            foreach ((string iso, _) in languages)
            {
                candidates.AddRange(Candidates(response.Rows, iso, 0, 0, page));
            }

            _context.Trace?.Invoke(
                $"addic7ed Seite {page} — {response.Rows.Count} block(s), {candidates.Count} candidate(s)");
            Verbuchen(candidates.Count);
            return new SourceSearchAnswer(candidates);
        }

        foreach ((string iso, string id) in languages)
        {
            IReadOnlyList<Addic7edRow> rows;
            string page;

            if (target.Kind == "show")
            {
                // One request for the whole season; the episode is filtered while reading.
                page = Addic7edClient.ShowPfad + target.Number.ToString(CultureInfo.InvariantCulture);
                Addic7edAnswer response = await _client
                    .SeasonAsync(target.Number, request.Season ?? 0, id, ct)
                    .ConfigureAwait(false);
                if (response.Error is not null)
                {
                    return SourceSearchAnswer.Because(SourceFaultInfo.Transient(response.Error));
                }

                rows = response.Rows;
            }
            else
            {
                // The fallback out of the result list: the episode page needs its language segment.
                page = "/serie/" + Uri.EscapeDataString(target.Slug) + "/"
                    + (request.Season ?? 0).ToString(CultureInfo.InvariantCulture) + "/"
                    + (request.Episode ?? 0).ToString(CultureInfo.InvariantCulture) + "/" + id;
                Addic7edAnswer response = await PageBodyAsync(page, ct).ConfigureAwait(false);
                if (response.Error is not null)
                {
                    return SourceSearchAnswer.Because(SourceFaultInfo.Transient(response.Error));
                }

                // The fallback page names neither season nor episode in its rows — they stand in the
                // address we asked, and only there.
                rows = response.Rows
                    .Select(r => r with { Season = request.Season ?? 0, Episode = request.Episode ?? 0 })
                    .ToList();
            }

            IReadOnlyList<SourceCandidate> part = Candidates(
                rows, iso, request.Season ?? 0, request.Episode ?? 0, page);
            _context.Trace?.Invoke(
                $"addic7ed {page} [{iso} via {id}] — {rows.Count} row(s), {part.Count} candidate(s)");
            candidates.AddRange(part);
        }

        Verbuchen(candidates.Count);
        return new SourceSearchAnswer(candidates);
    }

    /// <inheritdoc />
    public async Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!TryParseGriff(request.Handle, out string page, out string file))
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("no handle"));
        }

        // SR-34: a row IS one file, so the shared archive serves it too — the same file asked twice
        // must not cost a second request.
        string cacheKey = "addic7ed-" + Addic7edClient.SubIdOf(file) + "-"
            + (file.Split('/').LastOrDefault() ?? "0") + ".srt";
        if (_context.ArchiveCache is { } cacheStore
            && cacheStore.TryGetBody(cacheKey, out byte[]? fromCache, out _)
            && fromCache is { Length: > 0 })
        {
            _context.Trace?.Invoke(
                $"[Sub Scribe-Cache] hit \"{cacheKey}\" — {fromCache.Length} B, file from the archive");
            return new SourceFetchAnswer(
                fromCache,
                cacheKey,
                Addic7edClient.SubIdOf(file),
                SourceNeutral.ContentHash(fromCache))
            {
                Status = 200,
                ServedFromCache = true,
            };
        }

        Addic7edDownload geholt;
        try
        {
            geholt = await _client.LadenAsync(file, page, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
        }

        if (geholt.Bytes.Length == 0)
        {
            return SourceFetchAnswer.Because(geholt.Error is null
                ? SourceFaultInfo.NotFound("addic7ed.com delivered no subtitle")
                : SourceNeutral.FaultForStatus(geholt.Status, null, _context.Clock)
                  ?? SourceFaultInfo.Transient(geholt.Error));
        }

        string name = geholt.FileName.Length > 0 ? geholt.FileName : cacheKey;

        if (_context.ArchiveCache is { } speicher)
        {
            speicher.PutBody(cacheKey, geholt.Bytes, name);
            _context.Trace?.Invoke(
                $"[Sub Scribe-Cache] stored \"{cacheKey}\" — {geholt.Bytes.Length} B");
        }

        return new SourceFetchAnswer(
            geholt.Bytes,
            name,
            Addic7edClient.SubIdOf(file),
            SourceNeutral.ContentHash(geholt.Bytes))
        {
            Status = geholt.Status,
        };
    }

    /// <inheritdoc />
    public Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        SourceTitleAnswer title = request.EnsureTitle
            ? new SourceTitleAnswer(
                SourceTitleState.NotAskable, null, "addic7ed.com has no route to create a title")
            : SourceTitleAnswer.NotAsked;

        // Measured: /upload.php and /add.php answer 404 "You shouldn't be here"; an upload needs an
        // account of its own, and this source has none.
        return Task.FromResult(SourceSendAnswer.Failed(
            "addic7ed.com offers no upload route — this source only downloads") with { Title = title });
    }

    /// <inheritdoc />
    public Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
        => Task.FromResult(SourceReportAnswer.Failed("addic7ed.com has no reporting channel"));

    /// <summary>
    /// SR-29: the candidates of ONE answer. Two sieves stand here and both are load-bearing: the row
    /// must name the requested season and episode (a season table carries the whole season) and — the
    /// reason this method exists — the row must name the REQUESTED LANGUAGE. Measured 20.12.2026: the
    /// site answers an unknown or absent language with HTTP 200 and its whole list, so a filter that
    /// trusts the question alone would hand an English file over as German.
    /// </summary>
    /// <param name="rows">The rows of the answer.</param>
    /// <param name="iso">The wanted language (ISO 639-2, upper case).</param>
    /// <param name="season">The wanted season (0 = no sieve).</param>
    /// <param name="episode">The wanted episode (0 = no sieve).</param>
    /// <param name="pagePath">The page the rows came from — it becomes part of the handle.</param>
    /// <returns>The candidates, in the site's order.</returns>
    public static IReadOnlyList<SourceCandidate> Candidates(
        IReadOnlyList<Addic7edRow> rows, string iso, int season, int episode, string pagePath)
    {
        ArgumentNullException.ThrowIfNull(rows);

        string requested = SourceNeutral.IsoLanguage(iso);
        var candidates = new List<SourceCandidate>();

        foreach (Addic7edRow row in rows)
        {
            if (season > 0 && row.Season != season)
            {
                continue;
            }

            if (episode > 0 && row.Episode != episode)
            {
                continue;
            }

            // THE check of this source (see the summary): the language of the ROW decides, never the
            // language of the question.
            string? language = Addic7edLanguages.FromSite(row.Printed);
            if (language is null
                || !string.Equals(SourceNeutral.IsoLanguage(language), requested, StringComparison.Ordinal))
            {
                continue;
            }

            string release = row.Version.Length > 0
                ? row.Version
                : Api.Endpoints.Provenance.Name(Configuration.SubtitleProvider.Addic7ed) + " " + row.Printed;

            candidates.Add(new SourceCandidate(
                HandlePrefix + pagePath + "|" + row.DownloadPath,
                language,
                row.HearingImpaired,
                release,
                false)
            {
                Season = row.Season,
                Episode = row.Episode,
                Downloads = row.Downloads,
                Author = row.Uploader.Length > 0 ? row.Uploader : null,
                EntryId = row.SubId.Length > 0 ? row.SubId : null,
                Address = row.DownloadPath,
            });
        }

        return candidates;
    }

    /// <summary>
    /// Reads the page and the file out of a handle (<c>a7ed:/movie/105322|/original/105322/3</c>).
    /// </summary>
    /// <param name="handle">The handle.</param>
    /// <param name="pagePath">The page the row came from.</param>
    /// <param name="downloadPath">The file on the site.</param>
    /// <returns>True when the handle is readable.</returns>
    public static bool TryParseGriff(string? handle, out string pagePath, out string downloadPath)
    {
        pagePath = string.Empty;
        downloadPath = string.Empty;
        if (string.IsNullOrWhiteSpace(handle) || !handle.StartsWith(HandlePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string rest = handle[HandlePrefix.Length..];
        int trenner = rest.IndexOf('|', StringComparison.Ordinal);
        if (trenner <= 0 || trenner == rest.Length - 1)
        {
            return false;
        }

        pagePath = rest[..trenner].Trim();
        downloadPath = rest[(trenner + 1)..].Trim();
        return pagePath.StartsWith('/') && downloadPath.StartsWith('/');
    }

    /// <summary>The self-report of this source — it reads the client it holds anyway.</summary>
    private sealed class Addic7edDiagnostics : ISourceDiagnostics
    {
        private readonly Addic7edClient _client;

        public Addic7edDiagnostics(Addic7edClient client) => _client = client;

        /// <inheritdoc />
        public int LastStatus => _client.LastStatus;

        /// <inheritdoc />
        public int FormatRejected => 0;

        /// <inheritdoc />
        public string? ContainerError { get; private set; }

        /// <inheritdoc />
        public string? ResolvedMediaNumber => null;

        /// <inheritdoc />
        public string MediaNumberField => string.Empty;
    }

    private async Task<Addic7edAnswer> PageBodyAsync(string pagePath, CancellationToken ct)
    {
        try
        {
            return await _client.PageBodyAsync(pagePath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new Addic7edAnswer(Array.Empty<Addic7edRow>(), 0, ex.Message);
        }
    }
}
