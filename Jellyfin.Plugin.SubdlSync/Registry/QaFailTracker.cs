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
using System.Linq;
using Jellyfin.Plugin.SubScribe.Data;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.SubScribe.Pipeline;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// F-M320 (operator order 08.10.2026): the FAIL COUNTER is GONE. It counted saveless runs of a
/// (item, language) pair and closed the pair once it reached the limit, and both readers of that
/// verdict — the queue gate and the pipeline's work list — were removed with it. The operator's rule
/// is that <c>DownloadQaRetryLimit</c> bounds the FIT (F-M318), not the other gates, so the value is
/// read from the configuration where the fit needs it and nothing counts rejections here any more.
/// <para>
/// What remains is the ONLY thing this class was ever asked to remember: which specific SubDL
/// releases were already fetched and discarded, so the next run walks fresh candidates instead of
/// paying for the same mistake twice (F-M200).
/// </para>
/// </summary>
public sealed class QaFailTracker
{
    private readonly ScribeDbContext _db;
    private readonly ILogger? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="QaFailTracker"/> class.
    /// </summary>
    /// <param name="db">Database context.</param>
    /// <param name="logger">Optional logger.</param>
    public QaFailTracker(ScribeDbContext db, ILogger? logger = null)
    {
        _db = db;
        _logger = logger;
    }

    /// <summary>SubDL release ids already fetched and discarded for this file and language.</summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="language">Language code.</param>
    /// <returns>Discarded release ids.</returns>
    public List<string> GetSkippedCandidates(string itemId, string language)
    {
        // F-M672: das Subjekt ist die DATEI des Items — die verbrauchten Kandidaten hängen an ihr
        // (Tabelle `badapple`), nicht an einer Item-Id. Ist die Datei unbekannt, ist nichts verbraucht.
        var subjekt = SourceStore.FileSubjectOfItem(_db, itemId);
        if (subjekt == null)
        {
            return new List<string>();
        }

        // The language comparison runs in LINQ-to-objects, NOT pushed down as SQL.
        // No provider can translate string.Equals(..., StringComparison.OrdinalIgnoreCase) and
        // emitted `(($.ItemId = @p0) AND (( = $.Language) = true))`, which failed the entire
        // F-M193a: no construct the database cannot translate may cross into a query.
        // download cycle with "Invalid BsonExpression when converted from Linq expression".
        // Same pattern as ContentHashRegistry.GetRejectedCandidates; the ItemId index still
        // does the heavy lifting.
        // F-M450 (operator order 09.11.2026): a reported candidate is SPENT. Once a defect is on
        // file with SubDL there is nothing left to learn from the same package, and every further
        // fetch costs a quota unit — so a row blocks as soon as it carries a report. An "empty"
        // row without a report still blocks nothing: that is the case where the switch was off,
        // and a single hiccup must not burn a candidate for good.
        return SourceStore.BadApplesOf(_db, subjekt, language)
            .Where(x => !string.Equals(x.Kind, "empty", StringComparison.Ordinal) || x.ReportedAt != null)
            .Select(x => x.SourceId)
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// F-M893: dieselben verbrauchten Kandidaten, aber nach QUELLE getrennt. Eine Nummer allein sagt
    /// nicht, wem sie gehört: subsource, SubDL und OpenSubtitles zählen alle numerisch, tvsubtitles
    /// liefert Schlüssel wie <c>seasonpack:512:9:en:22</c>. Ein Vergleich nur über die Nummer ließ eine
    /// tvst-Zeile einen SubDL-Kandidaten mit derselben Zahl blocken.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="language">Language code.</param>
    /// <returns>Quelle → verbrauchte Kennungen.</returns>
    public Dictionary<string, HashSet<string>> GetSkippedBySource(string itemId, string language)
    {
        var ergebnis = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var subjekt = SourceStore.FileSubjectOfItem(_db, itemId);
        if (subjekt == null)
        {
            return ergebnis;
        }

        // Dieselbe Auswahl wie GetSkippedCandidates: eine Zeile ohne Meldung und ohne Messung
        // (kind = empty) blockt nichts — sonst fiele ein Kandidat wegen eines einmaligen Aussetzers.
        foreach (var zeile in SourceStore.BadApplesOf(_db, subjekt, language)
                     .Where(x => !string.Equals(x.Kind, "empty", StringComparison.Ordinal) || x.ReportedAt != null))
        {
            string quelle = zeile.Source ?? string.Empty;
            if (string.IsNullOrWhiteSpace(quelle) || string.IsNullOrWhiteSpace(zeile.SourceId))
            {
                continue;
            }

            if (!ergebnis.TryGetValue(quelle, out HashSet<string>? ids))
            {
                ids = new HashSet<string>(StringComparer.Ordinal);
                ergebnis[quelle] = ids;
            }

            ids.Add(zeile.SourceId);
        }

        return ergebnis;
    }

    /// <summary>
    /// F-M450: the stored rows of this file and language — what a report needs (report id, finding,
    /// kind, report timestamp). Read once per walk instead of once per candidate.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="language">Language code.</param>
    /// <returns>Stored rows.</returns>
    public List<BadAppleEntity> GetRows(string itemId, string language)
        => SourceStore.BadApplesOf(_db, SourceStore.FileSubjectOfItem(_db, itemId), language);

    /// <summary>
    /// F-M450: marks one row as reported, so no second report is ever sent for it.
    /// </summary>
    /// <param name="row">The row that was accepted by SubDL.</param>
    public void MarkReported(BadAppleEntity row)
    {
        SourceStore.MarkBadAppleReported(_db, row);
    }

    /// <summary>
    /// Remembers discarded download candidates. Upserts on item + language + release id, so
    /// re-recording one is an update, never a second row.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="language">Language code.</param>
    /// <param name="subdlIds">Release ids to remember.</param>
    /// <param name="source">Die Quelle des Kandidaten — der Sitz, nicht „subdl".</param>
    /// <param name="reason">Why they were discarded.</param>
    /// <param name="details">Was eine Meldung braucht (Melde-Id, Befund, Releasename).</param>
    /// <param name="kind">qa oder empty.</param>
    /// <param name="sources">
    /// F-M893: Quelle JE KENNUNG. Ein Lauf kann Kandidaten mehrerer Quellen verbrennen; die Liste
    /// <paramref name="entryIds"/> nennt dann nur Nummern, und eine Nummer allein sagt nicht, wem sie
    /// gehört. Fehlt der Eintrag und ist <paramref name="source"/> leer, wird die Zeile NICHT
    /// geschrieben — lieber keine Zeile als eine, die eine fremde Quelle behauptet.
    /// </param>
    public void RecordSkippedCandidates(string itemId, string language, IEnumerable<string> entryIds,
                                        string source,
                                        string reason = RejectReason.CandidateRejected,
                                        IReadOnlyDictionary<string, ReportFacts>? details = null,
                                        string kind = "qa",
                                        IReadOnlyDictionary<string, string>? sources = null)
    {
        // F-M672: ohne Datei gibt es kein Subjekt. Der Pfad läuft immer über ein Item, dessen Datei der
        // Store kennt; fehlt sie, wird nichts behauptet (und nichts verbrannt) — das wird geloggt.
        var subjekt = SourceStore.FileSubjectOfItem(_db, itemId);
        if (subjekt == null)
        {
            LogUtil.Detail(_logger, "[Sub Scribe-DB] burned candidates {Item}|{Lang}: no file row, nothing recorded", itemId, language);
            return;
        }

        int recorded = 0;
        // F-M672: die Tabelle ist quellenneutral, also darf hier keine Form einer einzelnen Quelle
        // entscheiden. Der alte Filter `IsUploadId` liess nur rein numerische Kennungen durch — das ist
        // die Form eines SubDL-Eintrags; tvsubtitles liefert Schlüssel wie `download-3234-2-en` und wäre
        // damit stillschweigend nie erfasst worden. Was ein Eintrag ist, weiß die Engine, die ihn geholt
        // hat; hier zählt nur, dass eine Kennung da ist.
        foreach (var id in entryIds.Where(IsEntryId).Distinct())
        {
            // F-M893: die Quelle gehört zur Kennung, nicht zum Lauf. Vorher trug jede Zeile den
            // Standardwert „subdl" — ein tvst-Pack oder eine subsource-Nummer wurde damit als SubDL
            // verbucht und später über den SubDL-Meldeweg geschickt, den es für sie nicht gibt.
            string quelle = source;
            if (sources != null && sources.TryGetValue(id, out string? bekannt))
            {
                quelle = bekannt ?? string.Empty;
            }

            if (string.IsNullOrWhiteSpace(quelle))
            {
                // Keine Quelle, keine Behauptung. Eine geratene Zeile blockt später fremde Kandidaten
                // mit derselben Nummer — genau der Fehler, den F-M893 abschafft.
                LogUtil.Detail(_logger, "[Sub Scribe-DB] burned candidate {Id}|{Lang}: no source, nothing recorded", id, language);
                continue;
            }

            // F-M450: keep what a report needs — the subtitle's report id and the bare finding.
            // The verdict itself is unchanged; the row simply remembers more than the skip memo.
            string nId = string.Empty;
            string finding = string.Empty;
            string release = string.Empty;
            string member = string.Empty;
            if (details != null && details.TryGetValue(id, out var detail))
            {
                nId = detail.NId ?? string.Empty;
                finding = detail.Finding ?? string.Empty;
                release = detail.ReleaseName ?? string.Empty;
                member = detail.Member ?? string.Empty;
            }

            // F-M450: the row may already carry a report timestamp. Upsert replaces the whole row,
            // so it is read first — otherwise every further failure would erase "already reported"
            // and the same broken package would be reported again and again.
            // F-M672: gelesen und geschrieben wird die Zeile in `badapple`, adressiert über
            // (Datei, Quelle, Kandidaten-Id).
            // F-M893: die Quelle gehört in den Vergleich — sonst erbt eine tvst-Zeile den Meldevermerk
            // einer SubDL-Zeile mit derselben Nummer.
            var previous = SourceStore.BadApplesOf(_db, subjekt, language)
                .FirstOrDefault(x => string.Equals(x.Source, quelle, StringComparison.Ordinal)
                                     && string.Equals(x.SourceId, id, StringComparison.Ordinal));
            DateTime? reportedAt = previous?.ReportedAt;
            if (string.IsNullOrEmpty(nId))
            {
                nId = previous?.NId ?? string.Empty;
            }

            if (string.IsNullOrEmpty(finding))
            {
                finding = previous?.Finding ?? string.Empty;
            }

            if (string.IsNullOrEmpty(release))
            {
                release = previous?.ReleaseName ?? string.Empty;
            }

            // F-M961: der Mitgliedsname gehoert wie NId/Befund/Release nur ergaenzt, nie geleert — ein
            // spaeterer Aufruf ohne Namen darf den gemessenen nicht loeschen.
            if (string.IsNullOrEmpty(member))
            {
                member = previous?.Member ?? string.Empty;
            }

            // F-M200: the verdict is burned here, keyed by file + source + candidate id.
            // F-M893: „source" ist die Quelle DIESER Kennung (siehe oben), nicht der Lauf-Standard.
            // F-M929: die gemessene Datei geht mit — `FileName` ist der Name in Jellyfin, `Path` die
            // Notreserve, falls eine aeltere Zeile ihn nicht fuehrt.
            string datei = SourceStore.MediaFileNameOfItem(_db, itemId);
            SourceStore.RecordBadApple(
                _db, subjekt, quelle, id, language, reason, finding, nId, release, kind, reportedAt,
                member: member,
                mediaFile: datei);
            recorded++;
        }

        if (recorded > 0)
        {
            PruneOldest(itemId, language);
            LogUtil.Detail(_logger, "[Sub Scribe-DB] burned candidates {Item}|{Lang} +{Count}", itemId, language, recorded);
        }
    }

    /// <summary>
    /// Clears the burned candidates for this file and language — called after a real save, because a
    /// successful download proves these discards do not apply to this file any more.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="language">Language code.</param>
    public void RecordSuccess(string itemId, string language)
    {
        // The stored language is the UPPER-CASE form the key builder wrote, so the comparison is
        // ordinal and exact. It must not become a case-insensitive one: OrdinalIgnoreCase would also
        // match a row stored in another case, which the previous engine's exact EQ never did.
        // F-M672: der Beleg hängt an der Datei; ohne sie gibt es nichts zurückzunehmen.
        SourceStore.ClearBadApples(_db, SourceStore.FileSubjectOfItem(_db, itemId), language);
        LogUtil.Detail(_logger, "[Sub Scribe-DB] burned candidates reset {Item}|{Lang}", itemId, language);
    }

    /// <summary>Removes the burned candidates of items that no longer exist.</summary>
    /// <param name="itemExists">Predicate over Jellyfin item ids.</param>
    /// <returns>Number of removed rows.</returns>
    public int PruneDeadItems(Func<string, bool> itemExists)
    {
        // F-M672: „tot" heißt: das Subjekt (die Datei) ist fort oder sein Jellyfin-Item gibt es nicht
        // mehr. Die Zeile fällt mit ihrem Subjekt — sie nennt sonst eine Datei, die niemand mehr kennt.
        int removed = 0;
        foreach (var subjekt in _db.BadApples.FindAll().Select(c => c.SubjectId).Distinct(StringComparer.Ordinal).ToList())
        {
            var datei = _db.Files.FindOne(f => string.Equals(f.FileId, subjekt, StringComparison.Ordinal));
            if (datei == null || !itemExists(datei.JellyfinItemId ?? string.Empty))
            {
                removed += SourceStore.ForgetSubject(_db, subjekt);
            }
        }

        if (removed > 0)
        {
            LogUtil.Detail(_logger, "[Sub Scribe-DB] burned candidate prune {Removed}", removed);
        }

        return removed;
    }

    /// <summary>No-op flush: the store writes at the point of the write.</summary>
    public void Flush()
    {
    }

    /// <summary>
    /// Keeps the newest 50 burned candidates per file and language, so a pathological sequence of
    /// candidates cannot grow the record without bound.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="language">Language code.</param>
    private void PruneOldest(string itemId, string language)
    {
        // Language filtered in LINQ-to-objects — see GetSkippedCandidates for why.
        var subjekt = SourceStore.FileSubjectOfItem(_db, itemId);
        if (subjekt == null)
        {
            return;
        }

        var all = SourceStore.BadApplesOf(_db, subjekt, language)
            .OrderByDescending(x => x.Written)
            .ToList();

        if (all.Count <= 50)
        {
            return;
        }

        foreach (var old in all.Skip(50))
        {
            _db.BadApples.Delete(old.Key);
        }
    }

    /// <summary>
    /// True for a plausible SubDL upload id: one or two all-digit segments.
    /// </summary>
    /// <param name="s">Candidate id.</param>
    /// <returns>True when it looks like an id.</returns>
    /// <summary>
    /// F-M672: genügt eine vorhandene Kennung — die Form prüft die Quelle, nicht diese Stelle. Ein
    /// Formtest hier wäre eine Aussage über EINE Quelle (der alte numerische Test war SubDL) und hätte
    /// jede andere Engine stillschweigend ausgeschlossen.
    /// </summary>
    /// <param name="s">Die Kennung des fremden Eintrags.</param>
    /// <returns>Wahr, wenn eine Kennung vorliegt.</returns>
    private static bool IsEntryId(string s) => !string.IsNullOrWhiteSpace(s);
}
