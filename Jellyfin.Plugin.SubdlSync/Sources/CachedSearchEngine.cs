using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Pipeline;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// F-M993: stores the PARSED search response of a source in the response store.
/// <para>
/// Until 12.4.2.101 this wrapper sat around the download endpoint (<c>CachedDownloadEndpoint</c>). The flow
/// however searches through <c>engine.SearchAsync</c> (measured on 12.12.2026: 1,770 file-cache rows in the run,
/// zero rows in the store) — the wrapper sat on the fetch path and never saw a search. It therefore
/// now sits where the response originates: around the engine.
/// </para>
/// <para>
/// A response from the store is not a fetch: it costs neither request nor quota and does not count
/// as a download (F-M988). An error is NOT stored — "the source did not answer" is no
/// statement about the source's holdings, and it must not cut off the next run.
/// </para>
/// </summary>
public sealed class CachedSearchEngine : ISourceEngine
{
    /// <summary>Version of the parser. If it changes, every stored response is invalid.</summary>
    public const string AnswerVersion = "search:1";

    private static readonly TimeSpan SearchLifetime = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan MissLifetime = TimeSpan.FromMinutes(30);

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
    };

    private readonly ISourceEngine _inner;
    private readonly ILogger? _logger;
    private readonly string _scope;
    private readonly IReadOnlyList<string> _targets;
    private readonly bool _sweepsHi;
    private readonly bool _seasonAlone;

    /// <summary>
    /// F-M1118: a source that offers no season pack cannot answer a "pack" question differently
    /// from a "single" one. The pack marker therefore stays out of its key, so both questions share
    /// one cached answer instead of two identical ones (operator: "halt auch unscharf … alle
    /// gesuchten … mit in die gecachte kandidatenliste").
    /// </summary>
    private readonly bool _packless;
    private readonly bool _searchesByName;

    /// <summary>
    /// F-M1119: one question per key at a time. Measured on production 20.12.2026: two workers asked
    /// the same key within 1,7 s, both read a miss and both spent a request ("The Hunger Games: Sunrise
    /// on the Reaping" at 10:59:45,771 and 10:59:47,417). The second caller now waits for the first
    /// answer instead of asking again — the store is only written after the source answered, so a
    /// second miss is not a second question.
    /// </summary>
    private readonly ConcurrentDictionary<string, Task<SourceSearchAnswer>> _inFlight = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="CachedSearchEngine"/> class.</summary>
    /// <param name="inner">The engine whose responses are stored.</param>
    /// <param name="logger">For the read and write lines (Debug, F-M990).</param>
    /// <param name="targetLanguages">
    /// F-M994: the target languages of the run from the configuration. They are asked ONCE and the
    /// answer is used for all language variants; which language the caller wants is decided only by
    /// the narrowing after the read.
    /// </param>
    public CachedSearchEngine(ISourceEngine inner, ILogger? logger, IReadOnlyList<string>? targetLanguages = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _logger = logger;
        _targets = (targetLanguages ?? Array.Empty<string>())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => l.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        _scope = "answer:" + (inner.Capabilities.Key ?? "source") + ":" + AnswerVersion;
        _sweepsHi = inner.Capabilities.SearchSweepsBothHiSides;
        _seasonAlone = inner.Capabilities.SearchTakesSeasonAlone;
        _packless = !inner.Capabilities.CanOfferSeasonPacks;
        _searchesByName = inner.Capabilities.SearchesByName;
    }

    /// <inheritdoc />
    public SourceCapabilities Capabilities => _inner.Capabilities;

    /// <inheritdoc />
    public IReadOnlyList<SourceField> Fields => _inner.Fields;

    /// <summary>Gets the engine behind this wrapper — for checks.</summary>
    public ISourceEngine Inner => _inner;

    /// <summary>Gets the store area of this source.</summary>
    public string Scope => _scope;

    /// <summary>F-M993: builds the key from the question — normalised so that two equal questions hit it.</summary>
    /// <param name="request">The search request.</param>
    /// <param name="sweepsBothHiSides">Does the source serve both HI sides in one response?</param>
    /// <param name="seasonQuestion">
    /// F-M997: the question targets the whole season. Then the file name stays out — it names the
    /// individual episode (`…S02E03…`) and would turn every episode into its own key. Only allowed
    /// when a fixed id represents the title; without it the name stays the only difference.
    /// </param>
    /// <param name="packless">
    /// F-M1118: the source offers no season pack. Then the pack marker stays out of the key — a
    /// question for a pack and one for a single file are the same question to it.
    /// </param>
    /// <param name="searchesByName">
    /// F-M1158: does the source EVER search by a name? A source that goes by id alone (subdl,
    /// wyzie, yts — `SearchesByName` is off there) never sees the file name, so the name cannot
    /// change its answer and stays out of the key as soon as an id is there. Measured 24.12.2026:
    /// 25 subdl questions, all of them films, each key led by its file name — and with the name
    /// taken out still 25 different keys, because every film was asked once.
    /// </param>
    /// <returns>The key.</returns>
    public static string KeyOf(SourceSearchRequest? request, bool sweepsBothHiSides = false, bool seasonQuestion = false, bool packless = false, bool searchesByName = true)
    {
        if (request is null)
        {
            return "empty";
        }

        bool kennungDa = !string.IsNullOrWhiteSpace(request.ImdbId) || !string.IsNullOrWhiteSpace(request.TmdbId);
        bool nameDraussen = kennungDa && (seasonQuestion || !searchesByName);
        var b = new StringBuilder(160);
        b.Append(nameDraussen ? "-" : Norm(request.Name)).Append('|')
         .Append(nameDraussen ? "-" : Norm(request.OriginalName)).Append('|')
         .Append(request.Year?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('|')
         .Append(request.IsSeries ? 'S' : 'F').Append('|')
         .Append(request.Season?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('|')
         .Append(request.Episode?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('|')
         .Append(Norm(request.ImdbId)).Append('|')
         .Append(Norm(request.TmdbId)).Append('|')
         .Append(Norm(request.OsHash)).Append('|')
         .Append(Norm(request.MediaNumber)).Append('|')
         .Append(sweepsBothHiSides
             ? "-"
             : request.HearingImpaired is null ? "-" : request.HearingImpaired.Value ? "hi" : "plain").Append('|')
         .Append(packless ? "-" : request.WantsPack ? "pack" : "single").Append('|')
         .Append(request.EarlyStop.ToString(CultureInfo.InvariantCulture));
        return b.ToString();
    }

    /// <inheritdoc />
    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        // F-M997: if the source takes the season alone, it is asked ONCE per season — the episode
        // then does not enter the key, and the second episode of the same season hits the same
        // row. Which episode the caller wants is decided only by the narrowing after the read.
        // The file hash belongs to the INDIVIDUAL file. If it stayed in the season question, every episode
        // would carry its own key and the season row could never be hit — which is why it is dropped
        // together with the episode. That is only allowed for sources that do not search by hash anyway
        // (`SearchTakesSeasonAlone` is only set there).
        SourceSearchRequest keyReq = _seasonAlone && request is { IsSeries: true, Season: > 0, Episode: > 0 }
            ? request with { Episode = null, OsHash = null }
            : request;
        string key = KeyOf(keyReq, _sweepsHi, seasonQuestion: !ReferenceEquals(keyReq, request), packless: _packless, searchesByName: _searchesByName);

        if (TryRead(key) is { } kept)
        {
            // F-M990: hits are logged, but only in the Debug mode of the plugin.
            LogUtil.Detail(_logger, "[Sub Scribe-Answer] read hit {Scope} \"{Key}\" — {Count} candidate(s), no request spent (F-M993)",
                _scope, key, kept.Candidates.Count);

            // F-M997: a row from the store also carries the whole season — the caller's
            // episode is narrowed out exactly as with a freshly fetched response.
            return Narrow(kept, request);
        }

        LogUtil.Detail(_logger, "[Sub Scribe-Answer] read miss {Scope} \"{Key}\" — asking the source (F-M993)", _scope, key);

        // F-M997: the season question is logged separately — otherwise the log would not show
        // that the episode is deliberately absent and the response covers the whole season.
        if (!ReferenceEquals(keyReq, request))
        {
            LogUtil.Detail(_logger, "[Sub Scribe-Answer] season question {Scope} \"{Name}\" S{Season} — one answer for every episode, the caller's episode is picked after reading (F-M997)",
                _scope, request.Name, request.Season);
        }

        // F-M994: the question is asked WIDE — all target languages of the run in one go. What the caller
        // wants of it is narrowed out only after the read (Narrow). Without target languages in the
        // configuration the request stays as it comes.
        SourceSearchRequest wide = keyReq with
        {
            Languages = _targets.Count == 0 ? request.Languages : _targets,

            // F-M996: if the source serves both HI sides in one response, it is asked without that marker —
            // otherwise it would cut off the other side already in the fetch.
            HearingImpaired = _sweepsHi ? null : request.HearingImpaired,
        };
        // F-M1119: the same question is asked ONCE, however many workers want it. The second caller
        // joins the answer that is already on its way instead of spending a second request — the log
        // showed two searches for one title inside 1,7 s, both after a miss.
        var own = new TaskCompletionSource<SourceSearchAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<SourceSearchAnswer> inFlight = _inFlight.GetOrAdd(key, own.Task);
        if (!ReferenceEquals(inFlight, own.Task))
        {
            LogUtil.Detail(_logger, "[Sub Scribe-Answer] joined {Scope} \"{Key}\" — the same question is already on its way, no second request (F-M1119)",
                _scope, key);
            SourceSearchAnswer shared = await inFlight.ConfigureAwait(false);
            return Narrow(shared, request);
        }

        try
        {
            SourceSearchAnswer answer = await _inner.SearchAsync(wide, ct).ConfigureAwait(false);

            // An error is no statement about the holdings — it is not stored.
            if (answer.Fault is null)
            {
                TimeSpan ttl = answer.Candidates.Count == 0 ? MissLifetime : SearchLifetime;
                try
                {
                    ApiSearchCache.Put(_scope, key, JsonSerializer.Serialize(answer, Json), ttl);
                    LogUtil.Detail(_logger, "[Sub Scribe-Answer] write {Scope} \"{Key}\" — {Count} candidate(s), {Minutes} min (F-M993)",
                        _scope, key, answer.Candidates.Count, (int)ttl.TotalMinutes);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    LogUtil.Detail(_logger, "[Sub Scribe-Answer] write failed {Scope} \"{Key}\": {Type}: {Msg} (F-M993)",
                        _scope, key, ex.GetType().Name, ex.Message);
                }
            }

            own.TrySetResult(answer);
            return Narrow(answer, request);
        }
        catch (Exception ex)
        {
            // The waiters must not hang on a question that failed — they get the same error.
            own.TrySetException(ex);
            throw;
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// F-M994: narrows out of the wide response what THIS caller ordered — language
    /// and search width. The stored row stays the full list.
    /// </summary>
    /// <param name="answer">The source's response (wide).</param>
    /// <param name="request">The caller's request.</param>
    /// <returns>The narrowed response.</returns>
    private SourceSearchAnswer Narrow(SourceSearchAnswer answer, SourceSearchRequest request)
    {
        if (answer.Fault is not null)
        {
            return answer;
        }

        IReadOnlyList<SourceCandidate> kandidaten = answer.Candidates;

        // F-M997: a season response carries all episodes. Kept is what belongs to THIS episode:
        // the entry names it itself, is a season pack (episode 0) or covers it as a range.
        if (_seasonAlone && request is { IsSeries: true, Episode: > 0 })
        {
            int folge = request.Episode.Value;
            kandidaten = kandidaten
                .Where(k => k.Episode == 0
                    || k.Episode == folge
                    || (k.EpisodeFrom > 0 && k.EpisodeEnd > 0 && k.EpisodeFrom <= folge && folge <= k.EpisodeEnd))
                .ToList();
        }

        // F-M996: if the source serves both HI sides in one response, only this step narrows them out.
        if (_sweepsHi && request.HearingImpaired is { } hiSeite)
        {
            kandidaten = kandidaten.Where(k => k.HearingImpaired == hiSeite).ToList();
        }

        var gewuenscht = (request.Languages ?? Array.Empty<string>())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => l.Trim().ToUpperInvariant())
            .ToHashSet(StringComparer.Ordinal);
        if (gewuenscht.Count > 0)
        {
            Func<string?, string?>? fromSite = SourceLanguages.Voice(Capabilities.Key)?.FromSite;
            var bleibt = new List<SourceCandidate>(kandidaten.Count);
            foreach (var kandidat in kandidaten)
            {
                // First translate into the source's spelling, otherwise compare raw: an
                // unknown spelling must not silently swallow the candidate.
                string? iso = null;
                try
                {
                    iso = fromSite?.Invoke(kandidat.Language);
                }
                catch (Exception)
                {
                    iso = null;
                }

                string geprueft = (iso ?? kandidat.Language ?? string.Empty).Trim().ToUpperInvariant();
                if (geprueft.Length == 0 || gewuenscht.Contains(geprueft))
                {
                    bleibt.Add(kandidat);
                }
            }

            kandidaten = bleibt;
        }

        return ReferenceEquals(kandidaten, answer.Candidates)
            ? answer
            : new SourceSearchAnswer(kandidaten, answer.Fault);
    }

    /// <inheritdoc />
    public Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
        => _inner.FetchAsync(request, ct);

    /// <inheritdoc />
    public Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
        => _inner.SendAsync(request, ct);

    /// <inheritdoc />
    public Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
        => _inner.ReportAsync(request, ct);

    private SourceSearchAnswer? TryRead(string key)
    {
        if (!ApiSearchCache.TryGet(_scope, key, out string? body) || string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<SourceSearchAnswer>(body, Json);
        }
        catch (JsonException)
        {
            // An unreadable row is not a hit: it is skipped, the next write
            // replaces it.
            return null;
        }
    }

    private static string Norm(string? value)
        => string.IsNullOrWhiteSpace(value) ? "-" : value.Trim().ToLowerInvariant();
}
