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
    private readonly IReadOnlyList<string> _targets;
    private readonly bool _sweepsHi;
    private readonly bool _seasonAlone;

    /// <summary>Initializes a new instance of the <see cref="CachedSearchEngine"/> class.</summary>
    /// <param name="inner">Die Engine, deren Antworten abgelegt werden.</param>
    /// <param name="logger">Für die Lese- und Schreibzeilen (Debug, F-M990).</param>
    /// <param name="targetLanguages">
    /// F-M994: die Zielsprachen des Laufs aus der Konfiguration. Sie werden EINMAL gefragt und die
    /// Antwort für alle Sprachvarianten benutzt; welche Sprache der Aufrufer will, entscheidet erst
    /// das Aussieben nach dem Lesen.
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
    /// <param name="sweepsBothHiSides">Führt die Quelle beide HI-Seiten in einer Antwort?</param>
    /// <param name="seasonQuestion">
    /// F-M997: die Frage gilt der ganzen Staffel. Dann bleibt der Dateiname draußen — er nennt die
    /// einzelne Folge (`…S02E03…`) und machte aus jeder Folge einen eigenen Schlüssel. Nur erlaubt,
    /// wenn eine feste Kennung den Titel vertritt; ohne sie bleibt der Name der einzige Unterschied.
    /// </param>
    /// <returns>Der Schlüssel.</returns>
    public static string KeyOf(SourceSearchRequest? request, bool sweepsBothHiSides = false, bool seasonQuestion = false)
    {
        if (request is null)
        {
            return "empty";
        }

        bool kennungDa = !string.IsNullOrWhiteSpace(request.ImdbId) || !string.IsNullOrWhiteSpace(request.TmdbId);
        bool nameDraussen = seasonQuestion && kennungDa;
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
         .Append(request.WantsPack ? "pack" : "single").Append('|')
         .Append(request.EarlyStop.ToString(CultureInfo.InvariantCulture));
        return b.ToString();
    }

    /// <inheritdoc />
    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        // F-M997: nimmt die Quelle die Staffel allein, wird EINMAL je Staffel gefragt — die Folge
        // traegt dann nicht im Schluessel, und die zweite Folge derselben Staffel trifft dieselbe
        // Zeile. Welche Folge der Aufrufer will, entscheidet erst das Aussieben nach dem Lesen.
        // Der Datei-Hash gehoert zur EINZELNEN Datei. Bliebe er in der Staffelfrage, truege jede Folge
        // ihren eigenen Schluessel und die Staffelzeile waere nie zu treffen — deshalb faellt er mit
        // der Folge weg. Das ist nur bei Quellen erlaubt, die ohnehin nicht nach Hash suchen
        // (`SearchTakesSeasonAlone` wird nur dort gesetzt).
        SourceSearchRequest keyReq = _seasonAlone && request is { IsSeries: true, Season: > 0, Episode: > 0 }
            ? request with { Episode = null, OsHash = null }
            : request;
        string key = KeyOf(keyReq, _sweepsHi, seasonQuestion: !ReferenceEquals(keyReq, request));

        if (TryRead(key) is { } kept)
        {
            // F-M990: Treffer werden protokolliert, aber nur im Debug-Modus des Plugins.
            LogUtil.Detail(_logger, "[Sub Scribe-Answer] read hit {Scope} \"{Key}\" — {Count} candidate(s), no request spent (F-M993)",
                _scope, key, kept.Candidates.Count);

            // F-M997: auch eine Zeile aus der Ablage traegt die ganze Staffel — die Folge des
            // Aufrufers wird genauso ausgesiebt wie bei einer frisch geholten Antwort.
            return Narrow(kept, request);
        }

        LogUtil.Detail(_logger, "[Sub Scribe-Answer] read miss {Scope} \"{Key}\" — asking the source (F-M993)", _scope, key);

        // F-M997: die Staffelfrage wird eigens protokolliert — sonst sähe man im Protokoll nicht,
        // dass die Folge absichtlich fehlt und die Antwort für die ganze Staffel gilt.
        if (!ReferenceEquals(keyReq, request))
        {
            LogUtil.Detail(_logger, "[Sub Scribe-Answer] season question {Scope} \"{Name}\" S{Season} — one answer for every episode, the caller's episode is picked after reading (F-M997)",
                _scope, request.Name, request.Season);
        }

        // F-M994: gefragt wird BREIT — alle Zielsprachen des Laufs in einem Zug. Was der Aufrufer
        // davon haben will, wird erst nach dem Lesen ausgesiebt (Narrow). Ohne Zielsprachen in der
        // Konfiguration bleibt es bei der Anfrage, wie sie kommt.
        SourceSearchRequest wide = keyReq with
        {
            Languages = _targets.Count == 0 ? request.Languages : _targets,

            // F-M996: fuehrt die Quelle beide HI-Seiten in einer Antwort, wird sie ohne Merkmal gefragt —
            // sonst schnitte sie die andere Seite schon im Abruf ab.
            HearingImpaired = _sweepsHi ? null : request.HearingImpaired,
        };
        SourceSearchAnswer answer = await _inner.SearchAsync(wide, ct).ConfigureAwait(false);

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

        return Narrow(answer, request);
    }

    /// <summary>
    /// F-M994: siebt aus der breiten Antwort das heraus, was DIESER Aufrufer bestellt hat — Sprache
    /// und Suchbreite. Die abgelegte Zeile bleibt die volle Liste.
    /// </summary>
    /// <param name="answer">Die Antwort der Quelle (breit).</param>
    /// <param name="request">Die Anfrage des Aufrufers.</param>
    /// <returns>Die verengte Antwort.</returns>
    private SourceSearchAnswer Narrow(SourceSearchAnswer answer, SourceSearchRequest request)
    {
        if (answer.Fault is not null)
        {
            return answer;
        }

        IReadOnlyList<SourceCandidate> kandidaten = answer.Candidates;

        // F-M997: eine Staffelantwort traegt alle Folgen. Behalten wird, was zu DIESER Folge gehoert:
        // der Eintrag nennt sie selbst, ist ein Staffelpack (Folge 0) oder deckt sie als Bereich ab.
        if (_seasonAlone && request is { IsSeries: true, Episode: > 0 })
        {
            int folge = request.Episode.Value;
            kandidaten = kandidaten
                .Where(k => k.Episode == 0
                    || k.Episode == folge
                    || (k.EpisodeFrom > 0 && k.EpisodeEnd > 0 && k.EpisodeFrom <= folge && folge <= k.EpisodeEnd))
                .ToList();
        }

        // F-M996: fuehrt die Quelle beide HI-Seiten in einer Antwort, siebt erst dieser Schritt sie aus.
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
                // Zuerst in der Schreibweise der Quelle übersetzen, sonst roh vergleichen: eine
                // unbekannte Schreibweise darf den Kandidaten nicht stillschweigend verschlucken.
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
            // Eine unlesbare Zeile ist kein Treffer: sie wird übergangen, der nächste Schreibvorgang
            // ersetzt sie.
            return null;
        }
    }

    private static string Norm(string? value)
        => string.IsNullOrWhiteSpace(value) ? "-" : value.Trim().ToLowerInvariant();
}
