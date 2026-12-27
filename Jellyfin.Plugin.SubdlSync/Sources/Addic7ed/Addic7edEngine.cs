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
/// F-M1126: addic7ed.com as the NINTH source — series and films, one file per row, and no upload.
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
/// (F-M1188, measured 27.12.2026): <c>langs=|1|</c> answered 78 rows, <c>langs=|11|</c> 183, and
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

        // F-M996: the site cannot be ASKED for the HI side — the filter field knows hd and hi, but one
        // answer carries both variants marked. The answer therefore serves both sides and the run sieves
        // the one it wants after reading.
        SearchSweepsBothHiSides = true,

        // F-M997: the season table is per season, the episode is filtered while reading — but the
        // handle and the candidate carry the episode, and the episode page of the fallback needs it in
        // the ADDRESS. The source is therefore asked per episode, like tvsubtitles.
        SearchTakesSeasonAlone = false,

        // No ZIP, no torrent, no "download all" (measured); /downloadmultiple.php answers 302 onto
        // /login.php without an account.
        CanOfferSeasonPacks = false,
        CanSeasonPacks = false,

        // WITHOUT this line the run never asks the source (F-M933 k).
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
    /// F-M1155: two empty answers and the title is done for THIS run. Measured on 24.12.2026:
    /// addic7ed answered 398 questions with a 4 % hit rate and ate 87 % of the run time, because the
    /// same title was asked again for every single episode. The memory lives exactly as long as the
    /// engine, and the engine lives exactly one run.
    /// </summary>
    private readonly ConcurrentDictionary<string, int> _ohneFund = new(StringComparer.Ordinal);

    /// <summary>The number of empty answers after which a title is left alone for this run.</summary>
    private const int OhneFundGrenze = 2;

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
            if (request.Season is not { } staffel || staffel < 1)
            {
                return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                    "addic7ed.com is addressed per season; the request names none"));
            }

            if (request.Episode is not { } folge || folge < 1)
            {
                return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                    "addic7ed.com is addressed per episode; the request names none"));
            }
        }

        // The languages are translated BEFORE anything is asked: a code the site does not carry is a
        // result of its own (as with tvsubtitles), and it must not cost a request.
        var sprachen = new List<(string Iso, string Id)>();
        foreach (string sprache in request.Languages)
        {
            string iso = SourceNeutral.IsoLanguage(sprache);
            string? id = Addic7edLanguages.ToSite(sprache);
            if (id is null)
            {
                return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                    "addic7ed.com has no language '" + sprache + "'"));
            }

            sprachen.Add((iso, id));
        }

        if (sprachen.Count == 0)
        {
            // The site is addressed per language and answers a language it does not know with its WHOLE
            // list — so a question without a language cannot be answered honestly.
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "addic7ed.com is addressed per language; the request names none"));
        }

        // F-M1155: a title that stayed empty twice in this run is not asked a third time. The site's
        // own "nothing here" is not a fault of ours — it is an answer that holds for this run.
        string merkKey = SiteNumberCache.Fold(request.Name) + "|" + (request.IsSeries
            ? "S" + (request.Season ?? 0).ToString(CultureInfo.InvariantCulture)
            : "film");
        if (_ohneFund.TryGetValue(merkKey, out int leer) && leer >= OhneFundGrenze)
        {
            _context.Trace?.Invoke(
                $"addic7ed \"{request.Name}\" — zweimal leer, für diesen Lauf nicht mehr gefragt (F-M1155)");
            return SourceSearchAnswer.Empty;
        }

        void Verbuchen(int treffer)
        {
            if (treffer > 0)
            {
                _ohneFund.TryRemove(merkKey, out _);
                return;
            }

            _ohneFund.AddOrUpdate(merkKey, 1, (_, alt) => alt + 1);
        }

        Addic7edResolve ziel;
        try
        {
            ziel = await _client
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
            $"addic7ed Suche \"{request.Name}\" — {ziel.Kind} {ziel.Note} (HTTP {ziel.Status})");

        if (ziel.Status is 429 or 503)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.RateLimited(null, ziel.Note));
        }

        if (ziel.Status == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.Transient(ziel.Note));
        }

        if (!ziel.Found)
        {
            // The site's own statement about its holdings is no fault of ours: no candidates, no strike.
            Verbuchen(0);
            return SourceSearchAnswer.Empty;
        }

        var kandidaten = new List<SourceCandidate>();

        if (ziel.Kind == "movie")
        {
            // ONE page carries every language of a film — the language is filtered while reading.
            string seite = Addic7edClient.MoviePfad + ziel.Number.ToString(CultureInfo.InvariantCulture);
            Addic7edAnswer antwort = await SeiteAsync(seite, ct).ConfigureAwait(false);
            if (antwort.Error is not null)
            {
                return SourceSearchAnswer.Because(SourceFaultInfo.Transient(antwort.Error));
            }

            foreach ((string iso, _) in sprachen)
            {
                kandidaten.AddRange(Kandidaten(antwort.Rows, iso, 0, 0, seite));
            }

            _context.Trace?.Invoke(
                $"addic7ed Seite {seite} — {antwort.Rows.Count} Block/Blöcke, {kandidaten.Count} Kandidat(en)");
            Verbuchen(kandidaten.Count);
            return new SourceSearchAnswer(kandidaten);
        }

        foreach ((string iso, string id) in sprachen)
        {
            IReadOnlyList<Addic7edRow> zeilen;
            string seite;

            if (ziel.Kind == "show")
            {
                // One request for the whole season; the episode is filtered while reading.
                seite = Addic7edClient.ShowPfad + ziel.Number.ToString(CultureInfo.InvariantCulture);
                Addic7edAnswer antwort = await _client
                    .SeasonAsync(ziel.Number, request.Season ?? 0, id, ct)
                    .ConfigureAwait(false);
                if (antwort.Error is not null)
                {
                    return SourceSearchAnswer.Because(SourceFaultInfo.Transient(antwort.Error));
                }

                zeilen = antwort.Rows;
            }
            else
            {
                // The fallback out of the result list: the episode page needs its language segment.
                seite = "/serie/" + Uri.EscapeDataString(ziel.Slug) + "/"
                    + (request.Season ?? 0).ToString(CultureInfo.InvariantCulture) + "/"
                    + (request.Episode ?? 0).ToString(CultureInfo.InvariantCulture) + "/" + id;
                Addic7edAnswer antwort = await SeiteAsync(seite, ct).ConfigureAwait(false);
                if (antwort.Error is not null)
                {
                    return SourceSearchAnswer.Because(SourceFaultInfo.Transient(antwort.Error));
                }

                // The fallback page names neither season nor episode in its rows — they stand in the
                // address we asked, and only there.
                zeilen = antwort.Rows
                    .Select(r => r with { Season = request.Season ?? 0, Episode = request.Episode ?? 0 })
                    .ToList();
            }

            IReadOnlyList<SourceCandidate> teil = Kandidaten(
                zeilen, iso, request.Season ?? 0, request.Episode ?? 0, seite);
            _context.Trace?.Invoke(
                $"addic7ed {seite} [{iso} über {id}] — {zeilen.Count} Zeile(n), {teil.Count} Kandidat(en)");
            kandidaten.AddRange(teil);
        }

        Verbuchen(kandidaten.Count);
        return new SourceSearchAnswer(kandidaten);
    }

    /// <inheritdoc />
    public async Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!TryParseGriff(request.Handle, out string seite, out string datei))
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("no handle"));
        }

        // F-M980: a row IS one file, so the shared archive serves it too — the same file asked twice
        // must not cost a second request.
        string cacheSchluessel = "addic7ed-" + Addic7edClient.SubIdOf(datei) + "-"
            + (datei.Split('/').LastOrDefault() ?? "0") + ".srt";
        if (_context.ArchiveCache is { } ablage
            && ablage.TryGetBody(cacheSchluessel, out byte[]? ausCache, out _)
            && ausCache is { Length: > 0 })
        {
            _context.Trace?.Invoke(
                $"[Sub Scribe-Cache] hit \"{cacheSchluessel}\" — {ausCache.Length} B, Datei aus der Ablage");
            return new SourceFetchAnswer(
                ausCache,
                cacheSchluessel,
                Addic7edClient.SubIdOf(datei),
                SourceNeutral.ContentHash(ausCache))
            {
                Status = 200,
                ServedFromCache = true,
            };
        }

        Addic7edDownload geholt;
        try
        {
            geholt = await _client.LadenAsync(datei, seite, ct).ConfigureAwait(false);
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

        string name = geholt.FileName.Length > 0 ? geholt.FileName : cacheSchluessel;

        if (_context.ArchiveCache is { } speicher)
        {
            speicher.PutBody(cacheSchluessel, geholt.Bytes, name);
            _context.Trace?.Invoke(
                $"[Sub Scribe-Cache] stored \"{cacheSchluessel}\" — {geholt.Bytes.Length} B");
        }

        return new SourceFetchAnswer(
            geholt.Bytes,
            name,
            Addic7edClient.SubIdOf(datei),
            SourceNeutral.ContentHash(geholt.Bytes))
        {
            Status = geholt.Status,
        };
    }

    /// <inheritdoc />
    public Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        SourceTitleAnswer titel = request.EnsureTitle
            ? new SourceTitleAnswer(
                SourceTitleState.NotAskable, null, "addic7ed.com has no route to create a title")
            : SourceTitleAnswer.NotAsked;

        // Measured: /upload.php and /add.php answer 404 "You shouldn't be here"; an upload needs an
        // account of its own, and this source has none.
        return Task.FromResult(SourceSendAnswer.Failed(
            "addic7ed.com offers no upload route — this source only downloads") with { Title = titel });
    }

    /// <inheritdoc />
    public Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
        => Task.FromResult(SourceReportAnswer.Failed("addic7ed.com has no reporting channel"));

    /// <summary>
    /// F-M1126: the candidates of ONE answer. Two sieves stand here and both are load-bearing: the row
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
    public static IReadOnlyList<SourceCandidate> Kandidaten(
        IReadOnlyList<Addic7edRow> rows, string iso, int season, int episode, string pagePath)
    {
        ArgumentNullException.ThrowIfNull(rows);

        string gewuenscht = SourceNeutral.IsoLanguage(iso);
        var kandidaten = new List<SourceCandidate>();

        foreach (Addic7edRow zeile in rows)
        {
            if (season > 0 && zeile.Season != season)
            {
                continue;
            }

            if (episode > 0 && zeile.Episode != episode)
            {
                continue;
            }

            // THE check of this source (see the summary): the language of the ROW decides, never the
            // language of the question.
            string? sprache = Addic7edLanguages.FromSite(zeile.Printed);
            if (sprache is null
                || !string.Equals(SourceNeutral.IsoLanguage(sprache), gewuenscht, StringComparison.Ordinal))
            {
                continue;
            }

            string release = zeile.Version.Length > 0
                ? zeile.Version
                : Api.Endpoints.Provenance.Name(Configuration.SubtitleProvider.Addic7ed) + " " + zeile.Printed;

            kandidaten.Add(new SourceCandidate(
                HandlePrefix + pagePath + "|" + zeile.DownloadPath,
                sprache,
                zeile.HearingImpaired,
                release,
                false)
            {
                Season = zeile.Season,
                Episode = zeile.Episode,
                Downloads = zeile.Downloads,
                Author = zeile.Uploader.Length > 0 ? zeile.Uploader : null,
                EntryId = zeile.SubId.Length > 0 ? zeile.SubId : null,
                Address = zeile.DownloadPath,
            });
        }

        return kandidaten;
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

    private async Task<Addic7edAnswer> SeiteAsync(string pagePath, CancellationToken ct)
    {
        try
        {
            return await _client.SeiteAsync(pagePath, ct).ConfigureAwait(false);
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
