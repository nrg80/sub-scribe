using System;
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
/// F-M993: legt die GEPARSTE Suchantwort einer Quelle in der Antwort-Ablage ab.
/// <para>
/// Bis 12.4.2.101 stand diese Hülle um den Download-Endpunkt (<c>CachedDownloadEndpoint</c>). Der Ablauf
/// sucht aber über <c>engine.SearchAsync</c> (gemessen am 12.12.2026: 1.770 Datei-Cache-Zeilen im Lauf,
/// null Zeilen in der Ablage) — die Hülle saß am Abrufpfad und bekam nie eine Suche zu sehen. Sie sitzt
/// deshalb jetzt dort, wo die Antwort entsteht: um die Engine.
/// </para>
/// <para>
/// Eine Antwort aus der Ablage ist kein Abruf: sie kostet weder Anfrage noch Kontingent und zählt nicht
/// als Download (F-M988). Ein Fehler wird NICHT abgelegt — „die Quelle hat nicht geantwortet" ist keine
/// Auskunft über den Bestand der Quelle, und sie darf den nächsten Lauf nicht abschneiden.
/// </para>
/// </summary>
public sealed class CachedSearchEngine : ISourceEngine
{
    /// <summary>Fassung des Parsers. Ändert sie sich, ist jede abgelegte Antwort ungültig.</summary>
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

    /// <summary>Initializes a new instance of the <see cref="CachedSearchEngine"/> class.</summary>
    /// <param name="inner">Die Engine, deren Antworten abgelegt werden.</param>
    /// <param name="logger">Für die Lese- und Schreibzeilen (Debug, F-M990).</param>
    public CachedSearchEngine(ISourceEngine inner, ILogger? logger)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _logger = logger;
        _scope = "answer:" + (inner.Capabilities.Key ?? "source") + ":" + AnswerVersion;
    }

    /// <inheritdoc />
    public SourceCapabilities Capabilities => _inner.Capabilities;

    /// <inheritdoc />
    public IReadOnlyList<SourceField> Fields => _inner.Fields;

    /// <summary>Gets die Engine hinter dieser Hülle — für Prüfungen.</summary>
    public ISourceEngine Inner => _inner;

    /// <summary>Gets der Ablage-Bereich dieser Quelle.</summary>
    public string Scope => _scope;

    /// <summary>F-M993: baut den Schlüssel aus der Frage — normalisiert, damit zwei gleiche Fragen ihn treffen.</summary>
    /// <param name="request">Die Suchfrage.</param>
    /// <returns>Der Schlüssel.</returns>
    public static string KeyOf(SourceSearchRequest? request)
    {
        if (request is null)
        {
            return "empty";
        }

        var sprachen = (request.Languages ?? Array.Empty<string>())
            .Select(l => (l ?? string.Empty).Trim().ToLowerInvariant())
            .Where(l => l.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(l => l, StringComparer.Ordinal);

        var b = new StringBuilder(160);
        b.Append(Norm(request.Name)).Append('|')
         .Append(Norm(request.OriginalName)).Append('|')
         .Append(request.Year?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('|')
         .Append(request.IsSeries ? 'S' : 'F').Append('|')
         .Append(request.Season?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('|')
         .Append(request.Episode?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('|')
         .Append(Norm(request.ImdbId)).Append('|')
         .Append(Norm(request.TmdbId)).Append('|')
         .Append(Norm(request.OsHash)).Append('|')
         .Append(Norm(request.MediaNumber)).Append('|')
         .Append(string.Join(",", sprachen)).Append('|')
         .Append(request.HearingImpaired is null ? "-" : request.HearingImpaired.Value ? "hi" : "plain").Append('|')
         .Append(request.WantsPack ? "pack" : "single").Append('|')
         .Append(request.EarlyStop.ToString(CultureInfo.InvariantCulture));
        return b.ToString();
    }

    /// <inheritdoc />
    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        string key = KeyOf(request);

        if (TryRead(key) is { } kept)
        {
            // F-M990: Treffer werden protokolliert, aber nur im Debug-Modus des Plugins.
            LogUtil.Detail(_logger, "[Sub Scribe-Answer] read hit {Scope} \"{Key}\" — {Count} candidate(s), no request spent (F-M993)",
                _scope, key, kept.Candidates.Count);
            return kept;
        }

        LogUtil.Detail(_logger, "[Sub Scribe-Answer] read miss {Scope} \"{Key}\" — asking the source (F-M993)", _scope, key);

        SourceSearchAnswer answer = await _inner.SearchAsync(request, ct).ConfigureAwait(false);

        // Ein Fehler ist keine Auskunft über den Bestand — er wird nicht abgelegt.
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

        return answer;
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
            // Eine unlesbare Zeile ist kein Treffer: sie wird übergangen, der nächste Schreibvorgang
            // ersetzt sie.
            return null;
        }
    }

    private static string Norm(string? value)
        => string.IsNullOrWhiteSpace(value) ? "-" : value.Trim().ToLowerInvariant();
}
