// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it under
// the terms of the GNU General Public License as published by the Free Software
// Foundation, either version 3 of the License, or (at your option) any later
// version.
//
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Api.Endpoints;

/// <summary>
/// F-M989: keeps the PARSED answer of a search — the offer list, not the page it came from.
/// <para>
/// Betreiber-Entscheidung 12.12.2026: „lässt sich nicht die parsebare Nettoantwort ohne Grafiken cachen?"
/// Ja — und so ist es auch richtig. Eine Seite ist 150–300 KB Verpackung (Menüs, Grafiken, Skripte,
/// Sitzungsmarke, je nach Sprache ein anderer Zeichensatz); das Ergebnis der Suche sind ein paar
/// Zeilen <see cref="SubtitleHit"/>. Abgelegt wird nur das Ergebnis: kein Zeichensatz, keine Cookies,
/// kein Sitzungsrest, und ein Treffer ist ein paar Kilobyte statt eines Dokuments.
/// </para>
/// <para>
/// WARUM HIER UND NICHT IM HTTP-WEG. Alle sechs Quellen enden bei <see cref="SearchAsync"/>; ein
/// Dekorator an dieser Stelle deckt API-Quellen und HTML-Quellen mit einer Regel ab, und keine Engine
/// muss von einem Zwischenspeicher wissen. Weil der Treffer VOR dem Transport entsteht, zählt er auch
/// nicht als Abruf — die Lichter einer Quelle bleiben ehrlich.
/// </para>
/// <para>
/// WAS NICHT HINEINGEHÖRT. Zustände: Kontingent, Restabrufe, Rate-Grenzen ändern sich mit jedem
/// Abruf und werden immer frisch gelesen. Dateien (ZIP, SRT) liegen im Archiv-Cache.
/// </para>
/// </summary>
public sealed class CachedDownloadEndpoint : IDownloadEndpoint
{
    /// <summary>
    /// Bump this whenever the way we read a source changes. The version is part of every key, so a
    /// corrected parser takes effect at once instead of after the lifetime — otherwise a wrong list
    /// would keep being served for another hour after the fix.
    /// </summary>
    public const int AnswerVersion = 1;

    /// <summary>How long a search answer with hits is kept: one rule for every source.</summary>
    public static readonly TimeSpan SearchLifetime = TimeSpan.FromMinutes(60);

    /// <summary>How long an empty answer is kept: shorter, so new uploads are not hidden.</summary>
    public static readonly TimeSpan MissLifetime = TimeSpan.FromMinutes(30);

    private readonly IDownloadEndpoint _inner;
    private readonly ILogger? _logger;

    /// <summary>Initializes a new instance of the <see cref="CachedDownloadEndpoint"/> class.</summary>
    /// <param name="inner">The endpoint whose answers are kept.</param>
    /// <param name="logger">Logger for the read/write lines (debug only, F-M990).</param>
    public CachedDownloadEndpoint(IDownloadEndpoint inner, ILogger? logger = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _logger = logger;
    }

    /// <inheritdoc />
    public SubtitleProvider Provider => _inner.Provider;

    /// <inheritdoc />
    public bool Wired => _inner.Wired;

    /// <summary>Gets the scope the answers of this endpoint are stored under.</summary>
    public string Scope => "answer:" + _inner.Provider.ToString().ToLowerInvariant() + ":" + AnswerVersion.ToString(CultureInfo.InvariantCulture);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SubtitleHit>> SearchAsync(SubtitleQuery query, CancellationToken cancellationToken = default)
    {
        string key = KeyOf(query);
        if (ApiSearchCache.TryGet(Scope, key, out string? stored) && !string.IsNullOrEmpty(stored))
        {
            try
            {
                List<SubtitleHit>? kept = JsonSerializer.Deserialize<List<SubtitleHit>>(stored);
                if (kept != null)
                {
                    // F-M990: jeder Zugriff eine Zeile, aber nur auf Debug — die Frage, die Zahl der
                    // Angebote und die Tatsache, dass kein Abruf faellig war.
                    _logger?.LogDebug(
                        "[Sub Scribe-Answer] read hit {Scope} \"{Key}\" — {Count} offer(s), no request spent (F-M989)",
                        Scope, key, kept.Count);
                    return kept;
                }
            }
            catch (JsonException)
            {
                // A row we cannot read is no answer — ask the source, and the miss overwrites it.
            }
        }

        _logger?.LogDebug(
            "[Sub Scribe-Answer] read miss {Scope} \"{Key}\" — asking {Provider} (F-M989)",
            Scope, key, _inner.Provider);
        IReadOnlyList<SubtitleHit> answer = await _inner.SearchAsync(query, cancellationToken).ConfigureAwait(false);
        if (answer != null)
        {
            string body = JsonSerializer.Serialize(answer);
            // Ein leeres Ergebnis lebt kuerzer: „nichts da" darf neue Uploads nicht eine Stunde verdecken.
            TimeSpan ttl = answer.Count == 0 ? MissLifetime : SearchLifetime;
            ApiSearchCache.Put(Scope, key, body, ttl);
            _logger?.LogDebug(
                "[Sub Scribe-Answer] write {Scope} \"{Key}\" — {Count} offer(s), {Minutes} min (F-M989)",
                Scope, key, answer.Count, (int)ttl.TotalMinutes);
        }

        return answer ?? Array.Empty<SubtitleHit>();
    }

    /// <inheritdoc />
    public Task<SubtitlePayload?> FetchAsync(SubtitleHit hit, CancellationToken cancellationToken = default)
        => _inner.FetchAsync(hit, cancellationToken);

    /// <summary>
    /// F-M989: the key names the QUESTION, not the address: source, title, year, season, episode,
    /// language and the identifiers we already know. Two episodes of one season ask the same show —
    /// that is what makes this worth doing, a 24-episode season asked the page 24 times before.
    /// </summary>
    /// <param name="query">The question.</param>
    /// <returns>The key.</returns>
    private static string KeyOf(SubtitleQuery query)
        => string.Join(
            "|",
            query.ShowName?.Trim().ToUpperInvariant() ?? string.Empty,
            query.Year.ToString(CultureInfo.InvariantCulture),
            query.Season.ToString(CultureInfo.InvariantCulture),
            query.Episode.ToString(CultureInfo.InvariantCulture),
            query.Language?.Trim().ToUpperInvariant() ?? string.Empty,
            query.ImdbId ?? string.Empty,
            query.TmdbId ?? string.Empty,
            query.MovieId ?? string.Empty,
            query.PreferSeasonZip ? "zip" : "single")
          + "|v" + AnswerVersion.ToString(CultureInfo.InvariantCulture);
}
