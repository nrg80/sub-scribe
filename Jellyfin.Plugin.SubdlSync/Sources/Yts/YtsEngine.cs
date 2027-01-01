// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the Free
// Software Foundation, either version 3 of the License, or (at your option)
// any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY; without
// even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR
// PURPOSE. See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Language;

namespace Jellyfin.Plugin.SubScribe.Sources.Yts;

/// <summary>
/// yts-subs.com as a source: the subtitle archive of the YIFY/YTS film releases. Films only.
/// <para>
/// WHY IT SITS WHERE IT SITS. The operator ordered it in front of moviesubtitles.org on 20.12.2026
/// ("please add it, in front of moviesubtitles"): it answers faster than that site (measured 0.2 s against
/// 0.4 s) and carries far more titles — but its strength is English (approx. 48,100 films) while
/// German is thin (approx. 3,900), so it must not stand in front of the sources that carry German.
/// </para>
/// <para>
/// WHAT IT CANNOT DO, and that is measured: no series (the site answers 404 for a series id), no
/// upload, no reporting, no quota and no hearing-impaired mark. All four stand as a statement, never
/// as an empty success.
/// </para>
/// <para>
/// THE HANDLE IS THE SLUG. The archive address follows from it
/// (<c>https://subtitles.yts-subs.com/subtitles/&lt;slug&gt;.zip</c>, measured against the site's own
/// base64 field), so a fetch needs no page in between. Every row is one file — the ZIP holds exactly
/// one subtitle — so <c>CanOfferSeasonPacks</c> stays off.
/// <para>
/// ONE PAGE, THE LANGUAGES SIEVED FROM ITS ROWS (UP-50). The film page lists every language it
/// carries in one answer; the engine asks once and keeps the wanted ones
/// (<see cref="Zielsprachen"/>), so a second target language costs no second request.
/// </para>
/// </summary>
public sealed class YtsEngine : ISourceEngine
{
    /// <summary>The key of the source.</summary>
    public const string SourceKey = "yts";

    /// <summary>The handle of the search.</summary>
    public const string HandlePrefix = "yts:";

    /// <summary>Field: download direction.</summary>
    public const string FieldDownloadEnabled = "downloadEnabled";

    /// <summary>
    /// The self-report of the source.
    /// </summary>
    public static SourceCapabilities Seat { get; } = new SourceCapabilities
    {
        Key = SourceKey,
        DisplayName = "yts-subs.com",
        TabName = "yts",
        ShortName = "yts",
        CanUpload = false,
        CanReport = false,

        // Measured: a series id (tt0944947, tt0903747) answers 404 — the site carries films only.
        ServesSeries = false,
        ServesMovies = true,

        // The rows print rating, language, release, uploader, download. No mark for the
        // hearing-impaired variant exists, and none is invented.
        CanHearingImpaired = false,

        // One row = one file; the ZIP carries exactly one subtitle.
        CanOfferSeasonPacks = false,
        CanSeasonPacks = false,

        // WITHOUT this line the run never asks the source (SR-29 k).
        UsesEngineEndpoint = true,

        // The site is addressed by IMDb id. It has a name search of its own, but the run holds the
        // id and a name would return the sequel and the remake langs with the film.
        SearchesByImdb = true,
        SearchesByTmdb = false,
        SearchesByName = false,
        SearchesByHash = false,

        // No key, no daily allowance — nothing to read.
        CanQuota = false,
        Pace = new SourcePace(),

        Language = SourceLanguages.Voice(SourceKey) ?? new SourceLanguageVoice(
            YtsLanguages.ToSite, YtsLanguages.FromSite, YtsLanguages.Supported),
    };

    /// <summary>The fields this source declares.</summary>
    public static IReadOnlyList<SourceField> Declared { get; } = new[]
    {
        // ST-28: the direction switch stands alone — this source has no access field, no key and
        // no library to switch.
        new SourceField(
            FieldDownloadEnabled,
            "Download",
            SourceFieldKind.Switch,
            Default: "true",
            Group: SourceField.Badges,
            Help: "Films only — the site carries no series."),
    };

    private readonly YtsClient _client;
    private readonly SourceEngineContext _context;
    private readonly SourceSettings _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="YtsEngine"/> class.
    /// </summary>
    /// <param name="client">The client, or null — then the engine builds it from the run's HttpClient.</param>
    /// <param name="context">What the plugin passes in.</param>
    /// <param name="seasonPacks">Does this source sit in the pack slot in this run? (Always no here.)</param>
    /// <param name="settings">The settings from this source's own file.</param>
    public YtsEngine(
        YtsClient? client, SourceEngineContext context, bool seasonPacks, SourceSettings? settings = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _settings = settings ?? SourceSettings.Empty(SourceKey, Declared);
        _client = client ?? new YtsClient(context.Http, context.Trace, context.Logger);

        _ = seasonPacks;

        Capabilities = Seat with
        {
            Diagnostics = new YtsDiagnostics(_client),
        };
    }

    /// <summary>Gets what this engine can do.</summary>
    public SourceCapabilities Capabilities { get; }

    /// <summary>Gets the declared fields.</summary>
    public IReadOnlyList<SourceField> Fields => Declared;

    /// <summary>Gets the settings that were read.</summary>
    public SourceSettings Settings => _settings;

    /// <inheritdoc />
    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        _client.ResetStatus();

        if (request.IsSeries)
        {
            // SR-23: the reason belongs in the answer — "films only" is the source's own statement
            // and the status line shows it, instead of a silent zero.
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "yts-subs.com carries films only — a series id answers 404 there"));
        }

        string? identifier = request.ImdbId;
        if (string.IsNullOrWhiteSpace(identifier)
            || !identifier.Trim().StartsWith("tt", StringComparison.OrdinalIgnoreCase))
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "yts-subs.com is addressed by its IMDb id — the request carries none"));
        }

        YtsAnswer response = await _client.SearchAsync(identifier.Trim(), ct).ConfigureAwait(false);

        _context.Trace?.Invoke(
            $"yts search \"{identifier}\" — {response.Rows.Count} row(s) (HTTP {response.Status})");

        if (response.Status == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.Transient(response.Error));
        }

        if (response.Status is 429 or 503)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.RateLimited(null, response.Error));
        }

        if (!response.Found)
        {
            // A 404 is a statement about the site's holdings, not about our question: the id is
            // unknown there. That costs no strike and is not an error.
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "yts-subs.com knows no film under " + identifier.Trim()));
        }

        if (response.Error is not null)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.Transient(response.Error));
        }

        var candidates = Candidates(response.Rows, request.Languages);

        return new SourceSearchAnswer(candidates);
    }

    /// <inheritdoc />
    public async Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!TryParseGriff(request.Handle, out string slug))
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("no handle"));
        }

        // SR-34 ("we cache everything") for this source too: a row IS one file, so the store takes
        // it as well — the same file asked twice must not cost a second request.
        string cacheKey = "yts-" + slug + ".srt";
        if (_context.ArchiveCache is { } cacheStore
            && cacheStore.TryGetBody(cacheKey, out byte[]? fromCache, out _)
            && fromCache is { Length: > 0 })
        {
            _context.Trace?.Invoke(
                $"[Sub Scribe-Cache] hit \"{cacheKey}\" — {fromCache.Length} B, file from the store");
            return new SourceFetchAnswer(
                fromCache,
                slug + ".srt",
                slug,
                SourceNeutral.ContentHash(fromCache))
            {
                Status = 200,
                ServedFromCache = true,
            };
        }

        YtsDownload fetched = await _client.DownloadAsync(slug, ct).ConfigureAwait(false);
        if (fetched.Bytes.Length == 0)
        {
            return SourceFetchAnswer.Because(fetched.Error is null
                ? SourceFaultInfo.NotFound("yts-subs.com delivered no subtitle")
                : SourceFaultInfo.Transient(fetched.Error));
        }

        string name = fetched.FileName.Length > 0 ? fetched.FileName : slug + ".srt";

        if (_context.ArchiveCache is { } store)
        {
            store.PutBody(cacheKey, fetched.Bytes, name);
            _context.Trace?.Invoke(
                $"[Sub Scribe-Cache] stored \"{cacheKey}\" — {fetched.Bytes.Length} B");
        }

        return new SourceFetchAnswer(
            fetched.Bytes,
            name,
            slug,
            SourceNeutral.ContentHash(fetched.Bytes))
        {
            Status = fetched.Status,
        };
    }

    /// <inheritdoc />
    public Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        SourceTitleAnswer title = request.EnsureTitle
            ? new SourceTitleAnswer(
                SourceTitleState.NotAskable, null, "yts-subs.com has no route to create a title")
            : SourceTitleAnswer.NotAsked;

        return Task.FromResult(SourceSendAnswer.Failed(
            "yts-subs.com offers no upload route — this source only downloads") with { Title = title });
    }

    /// <inheritdoc />
    public Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
        => Task.FromResult(SourceReportAnswer.Failed("yts-subs.com has no reporting channel"));

    /// <summary>
    /// The house codes a request asks for, in whatever spelling the configuration holds them.
    /// </summary>
    /// <param name="languages">The request's languages (<c>EN</c>, <c>eng</c>, <c>ENG</c>).</param>
    /// <returns>The canonical three-letter codes.</returns>
    public static IReadOnlyCollection<string> ResolveTargetLanguages(IEnumerable<string> languages)
        => new HashSet<string>(
            languages.Select(l => LanguageMapper.Canonical(l) ?? l.ToUpperInvariant()),
            StringComparer.Ordinal);

    /// <summary>
    /// Picks the rows of one page that answer a request. SR-29, measured live on 20.12.2026: the
    /// page carries all languages at once, and two filters decide — the language and the deliberate
    /// skip for a spelling the table does not carry. There is NO hearing-impaired filter: the site
    /// marks no variant, and a filter would have thrown away all 402 rows of one film.
    /// </summary>
    /// <param name="rows">The rows of the page.</param>
    /// <param name="languages">The request's languages.</param>
    /// <returns>The candidates, in the site's order.</returns>
    public static IReadOnlyList<SourceCandidate> Candidates(
        IReadOnlyList<YtsRow> rows, IEnumerable<string> languages)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var requested = ResolveTargetLanguages(languages ?? Array.Empty<string>());
        var candidates = new List<SourceCandidate>();

        foreach (YtsRow row in rows)
        {
            if (row.Language.Length == 0)
            {
                // A language this table does not carry (the site's "English/ German" pair, "None",
                // "Big 5 code") is a deliberate skip (UP-37) — it must not land in a foreign bin.
                continue;
            }

            if (requested.Count > 0 && !requested.Contains(row.Language))
            {
                continue;
            }

            candidates.Add(new SourceCandidate(
                HandlePrefix + row.Slug,
                SourceNeutral.CandidateLanguage(row.Language, YtsLanguages.FromSite),
                false,
                row.Slug,
                false)
            {
                Downloads = row.Rating,
                Author = row.Uploader.Length > 0 ? row.Uploader : null,
            });
        }

        return candidates;
    }

    /// <summary>Reads the slug out of a handle.</summary>
    /// <param name="handle">The handle.</param>
    /// <param name="slug">The slug.</param>
    /// <returns>True when the handle is readable.</returns>
    public static bool TryParseGriff(string? handle, out string slug)
    {
        slug = string.Empty;
        if (string.IsNullOrWhiteSpace(handle) || !handle.StartsWith(HandlePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        slug = handle[HandlePrefix.Length..].Trim();
        return slug.Length > 0;
    }

    /// <summary>The self-report of this source — it reads the client it holds anyway.</summary>
    private sealed class YtsDiagnostics : ISourceDiagnostics
    {
        private readonly YtsClient _client;

        public YtsDiagnostics(YtsClient client) => _client = client;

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
}
