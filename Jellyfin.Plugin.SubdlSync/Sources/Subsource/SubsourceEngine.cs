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
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Subsource;

/// <summary>
/// Die fünfte Quelle hinter der Grenze: subsource.net über <c>api.subsource.net</c>. Dieselben vier
/// Aufträge wie die anderen Engines, dieselbe Grenze, kein eigener HttpClient (er kommt aus dem
/// <see cref="SourceEngineContext"/>).
/// <para>
/// WAS DIESE QUELLE ANDERS MACHT. Sie führt Filme UND Serien, sie wird über eine IMDb-Kennung oder
/// einen Namen gefunden, und sie führt STAFFEL-BEHÄLTER: ein Eintrag, dessen Releasename eine Staffel
/// und keine Folge nennt, ist ein Behälter über die ganze Staffel (gemessen: <c>Dark.S01</c> mit zehn
/// Dateien im ZIP). Sie hat KEINEN Meldeweg und KEINEN Upload-Weg — die Schnittstelle kennt keine
/// solche Route (gemessen am 30.11.2026), also ist die Quelle für UNS reines Herunterladen.
/// <b>Achtung, feiner Unterschied:</b> die WEBSITE kennt das Hochladen (<c>subsource.net/upload</c>,
/// „Upload subtitles for movies and TV shows"), nur die API nicht. Was ein Mensch im Browser kann,
/// kann dieses Plugin dort trotzdem nicht — deshalb <c>CanUpload = false</c>. Wer die Karte liest,
/// soll nicht glauben, die Seite nehme überhaupt nichts an.
/// </para>
/// <para>
/// WARUM ES KEINEN FOLGEN-PARAMETER GIBT UND WAS DARAUS FOLGT. Die Schnittstelle filtert NICHT nach
/// Folge (<c>episode=1</c> und <c>episode=6</c> liefern dieselben Zeilen). Die Folge steht nur im
/// Releasename des Eintrags (<c>06 In der Hoehle des Loewen</c>, <c>Dark.S01E04…</c>). Die Zuordnung
/// passiert deshalb HIER, in der Suche, und der Griff trägt das Ergebnis: <c>s:&lt;id&gt;:&lt;folge&gt;</c>
/// für eine einzelne Folge, <c>p:&lt;id&gt;:&lt;folge&gt;</c> für einen Behälter, aus dem die Folge
/// erst beim Entpacken gewählt wird. Der Ablauf sieht davon nichts — für ihn ist der Griff
/// undurchsichtig.
/// </para>
/// <para>
/// WAS DER ABRUF NICHT HERGIBT. <see cref="SourceFetchRequest"/> kommt beim Hauptweg OHNE Folge an
/// (der Ablauf füllt nur Staffel und Sprache). Deshalb steht die gewünschte Folge im Griff und nicht
/// im Auftrag; fehlt sie in beiden, wird aus einem Behälter NICHTS gewählt, statt die erste Datei zu
/// nehmen (F-M215).
/// </para>
/// </summary>
public sealed class SubsourceEngine : ISourceEngine
{
    /// <summary>Der Schlüssel dieser Quelle — derselbe Wert, den der Bestand führt.</summary>
    public const string SourceKey = "subsource";

    /// <summary>Der Griff einer EINZELNEN Folge: <c>s:</c> + Kennung + <c>:</c> + Folge.</summary>
    private const string SinglePrefix = "s:";

    /// <summary>Der Griff eines BEHÄLTERS: <c>p:</c> + Kennung + <c>:</c> + gewünschte Folge.</summary>
    private const string PackPrefix = "p:";

    /// <summary>F-M683: der Schlüssel des Zugangs in der eigenen Datei dieser Quelle.</summary>
    public const string FieldApiKey = "apiKey";

    /// <summary>F-M691: der Download-Schalter in der eigenen Datei dieser Quelle.</summary>
    public const string FieldDownloadEnabled = SourceSwitches.DownloadField;

    /// <summary>F-M831: der Staffelpack-Schalter — dieselbe Schreibweise wie bei den anderen Quellen.</summary>
    public const string FieldPacksEnabled = SourceSwitches.PacksField;

    /// <summary>F-M831: die Vorliebe für den Behälter, wenn beide Formen vorliegen.</summary>
    public const string FieldPreferSeasonZip = "preferSeasonZip";

    /// <summary>
    /// Wie viele Seiten je Sprache und Titel höchstens gelesen werden (20 Einträge je Seite). Die
    /// Grenze ist eine Kostenfrage, keine Aussage über die Quelle: eine Staffel mit 948 Einträgen
    /// (Breaking Bad S5, gemessen) hätte 48 Seiten, und für eine Folge braucht niemand die letzte.
    /// </summary>
    private const int MaxPagesPerTitle = 10;

    /// <summary>Einträge je Seite — die Vorgabe der Schnittstelle.</summary>
    private const int PageSize = 20;

    /// <summary>Folge im Releasename: <c>S01E04</c>, <c>S1.E4</c>, <c>s01e04</c>.</summary>
    private static readonly Regex EpisodePattern = new(
        @"(?<![A-Za-z0-9])s(?<s>\d{1,2})[ ._-]?e(?<e>\d{1,3})(?!\d)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Folge im Releasename: <c>1x04</c>.</summary>
    private static readonly Regex CrossPattern = new(
        @"(?<!\d)(?<s>\d{1,2})x(?<e>\d{1,3})(?!\d)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Staffel im Releasename: <c>S01</c> (ohne folgendes <c>E</c>), <c>Staffel 1</c>, <c>Season 1</c>.
    /// </summary>
    private static readonly Regex SeasonPattern = new(
        @"(?<![A-Za-z0-9])(?:s(?<s>\d{1,2})(?![0-9])|(?:staffel|season|seizo?en)[ ._-]?(?<t>\d{1,2}))(?!\d)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Folge am ANFANG eines Releasenamens, zweistellig mit führender Null: <c>06 In der Hoehle des
    /// Loewen</c> (gemessen). Ein Jahr oder eine Auflösung (<c>1080p</c>) fällt durch, weil nach der
    /// Zahl ein Trennzeichen oder das Ende stehen muss.
    /// </summary>
    private static readonly Regex LeadingEpisodePattern = new(
        @"^(?<e>\d{2})(?:[ ._-]|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Die Erweiterungen, die als Untertitel gelten — die erste ist die, die zählt.</summary>
    private static readonly string[] SubtitleExtensions = { ".srt", ".ass", ".ssa", ".vtt", ".sub" };

    /// <summary>
    /// Die Felder, die DIESE Quelle erklärt. Sie erklärt NUR den Download: einen Upload-Weg gibt es
    /// nicht (die Schnittstelle kennt keine Abgabe-Route), und ein Schalter für etwas, das nicht
    /// existiert, wäre eine Frage ohne Adressat (dieselbe Entscheidung wie bei der Film-Adresse nach
    /// F-M508).
    /// </summary>
    public static IReadOnlyList<SourceField> Declared { get; } = new SourceField[]
    {
        new(FieldDownloadEnabled, "Download", SourceFieldKind.Switch, Default: "true",
            Group: SourceField.Badges, Help: null),
        new(FieldApiKey, "API key", SourceFieldKind.Secret, Default: string.Empty, Required: true,
            // F-M833 (Betreiberansage 30.11.2026: „api key eintragen und wording wie bei subdl free key
            // after registration at subsource.com mit subsource verlinkt"): derselbe Satz und dieselbe
            // Verlinkung wie auf der SubDL-Karte, nur mit der Adresse dieser Seite.
            Help: "Free API key after registration at subsource.net.",
            HelpUrl: "https://subsource.net", HelpLink: "subsource.net"),
        // F-M831: die Seite führt Staffel-Behälter (gemessen: The.Rookie.S01.1080p…-NTb, id 2575332,
        // 20 Folgen in einem ZIP). Der erste Schalter sagt, ob sie überhaupt angeboten werden, der
        // zweite, ob der Behälter den Einzelfolgen vorgezogen wird — dieselben zwei Schalter, dieselben
        // Schlüssel und dieselbe Beschriftung wie bei SubDL und tvsubtitles.
        new(FieldPacksEnabled, "Packs", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: null),
        // F-M901 (Betreiberbefund 04.12.2026: „Wieso hat ss eigentlich keinen prefer season pack schalter
        // mit funktion text beschreibung wie subdl?"): der Schalter WAR erklärt — aber mit einer Bedingung
        // in der Sprache der Geheimfelder (`VisibleWhen(packsEnabled, "set")`). Ein Schalter antwortet
        // „true"/„false", nie „set"; die Bedingung war damit nie erfüllt und die Zeile blieb für immer
        // unsichtbar. Jetzt ohne Bedingung — genau wie bei SubDL.com und tvsubtitles.net.
        new(FieldPreferSeasonZip, "Prefer season pack", SourceFieldKind.Switch, Default: "true",
            Help: "Takes the season pack instead of single episodes."),
    };

    private readonly SourceEngineContext _context;

    private readonly Api.ArchiveDiskCache? _ablage;
    private readonly SubsourceClient _client;

    // F-M962: die Antworten, die für alle Folgen einer Staffel identisch sind. Die Quelle hat keinen
    // Folgen-Parameter — Titel und Staffel sind der Schlüssel, die Folge ist keiner. Gemessen am
    // 11.12.2026: 231 Suchen für 45 (Titel, Staffel), also Faktor 5,1 ohne neuen Inhalt.
    private readonly SubsourceRunCache<SubsourceLookup> _titelCache = new();
    private readonly SubsourceRunCache<SubsourcePage> _seitenCache = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="SubsourceEngine"/> class.
    /// </summary>
    /// <param name="context">Was das Plugin reicht (HttpClient, Logger, Zeitgeber, Datenordner).</param>
    /// <param name="settings">F-M683: die Einstellungen aus der eigenen Datei dieser Quelle.</param>
    /// <param name="client">Der Client, wenn der Lauf schon einen hat — sonst baut ihn die Engine über
    /// den gereichten HttpClient.</param>
    public SubsourceEngine(SourceEngineContext context, SourceSettings? settings = null, SubsourceClient? client = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        Settings = settings ?? SourceSettings.Empty(SourceKey, Declared);

        // F-M845 (Betreiberansage 30.11.2026: „Und auch subsource hat packs die gechacht werden sollten"):
        // die gemeinsame Archiv-Ablage. Das ZIP eines Behälters wird EINMAL geholt und abgelegt; jede
        // weitere Folge desselben Behälters kommt aus der Ablage, ohne einen zweiten Abruf zu kosten.
        _ablage = context.ArchiveCache;
        _client = client ?? new SubsourceClient(context.Http, context.Clock, context.Logger);
        _client.ApiKey = Settings.Secret(FieldApiKey);

        // F-M831: die Vorliebe für den Behälter. Steht „Season packs" aus, wird auch beim Holen kein
        // Archiv angeboten (wie F-M719 bei SubDL); die Vorliebe ist zusätzlich ihr eigener Schalter.
        // Gelesen wird die eigene Datei — der Schlüssel kommt aus der Registry, nicht aus einer Liste.
        PreferSeasonZip = (SourceSwitches.Flag(SourceKey, FieldPacksEnabled)
                ?? Settings.Switch(FieldPacksEnabled))
            && Settings.Switch(FieldPreferSeasonZip);

        // F-M814: derselbe Debug-Kanal wie bei den anderen Quellen — zwei Zeilen je Anfrage, Stufe
        // Debug. Fehlt der Kanal (Statusabfrage, Testgerüst), kostet das Abonnement keine Zeile.
        if (context.Trace is not null)
        {
            _client.DebugTrace += context.Trace;
        }

        // F-M866: die eigene Selbstauskunft — der Status der letzten Suchantwort. Ohne sie meldete der
        // Lauf für jede leere Antwort „no answer" und stellte „0 Treffer" als Störung dar.
        Capabilities = Seat with { Diagnostics = new SubsourceDiagnostics(_client) };
    }

    /// <summary>
    /// F-M866: die Selbstauskunft dieser Quelle. Sie liest den Client, den sie ohnehin hält; der Lauf
    /// sieht nur die Schnittstelle. Was die Quelle nicht führt, bleibt leer (0 bzw. null).
    /// </summary>
    private sealed class SubsourceDiagnostics : ISourceDiagnostics
    {
        private readonly SubsourceClient _client;

        public SubsourceDiagnostics(SubsourceClient client) => _client = client;

        public int LastStatus => _client.LastStatus;

        public int FormatRejected => 0;

        public string? ContainerError => null;

        public string? ResolvedMediaNumber => null;

        public string MediaNumberField => SourceKey;
    }

    /// <summary>
    /// F-M768: was subsource.net IST — ein eigener Sitz (keine Familie), für Filme UND Serien, ohne
    /// Konto, ohne Nachlauf, ohne Meldeweg.
    /// <para>
    /// <see cref="SourceCapabilities.CanOfferSeasonPacks"/> ist wahr: die Seite führt Staffel-Behälter,
    /// und der Abruf löst die gewünschte Folge aus dem ZIP. <see cref="SourceCapabilities.CanSeasonPacks"/>
    /// bleibt FALSCH, und das ist kein Widerspruch, sondern die Bedeutung des Feldes: es ist der
    /// UPLOAD-Slot eines Laufs. Eine Quelle ohne Abgabe-Weg dort einzutragen hieße, dass jedes
    /// Staffelpaar auf einen Pack dieser Quelle wartet, den sie nie liefern kann — und F-M654 („schon
    /// gepackt" gilt nur, wenn JEDE Quelle des Slots ihren eigenen Pack hat) würde für alle übrigen
    /// Quellen nie wieder erfüllt.
    /// </para>
    /// <see cref="SourceCapabilities.OwnsArchiveFetch"/> bleibt FALSCH: die Fähigkeit heißt in dieser
    /// Fassung „der Ablauf holt das Archiv SELBST über den Archiv-Cache der Hauptsuche" — bei einer
    /// Quelle, deren ZIP nur ihre eigene Route ausliefert, würde der Abruf damit an SubDL gehen.
    /// Das Entpacken gehört trotzdem dieser Engine (<see cref="FetchAsync"/>).
    /// </summary>
    public static SourceCapabilities Seat { get; } = new SourceCapabilities
    {
        Key = SourceKey,
        DisplayName = "subsource.net",
        TabName = "subsource",   // Betreiberansage 30.11.2026: im Reiter ohne .net — die Karte traegt subsource.net
        ShortName = "subsource",

        // Kein Upload-Weg über die SCHNITTSTELLE — die führt keine Abgabe-Route (gemessen 30.11.2026).
        // Die Website kann es (subsource.net/upload); das Plugin hat dort keinen Weg hinein.
        CanUpload = false,
        CanPostprocess = false,
        CanReport = false,

        // hearingImpaired ist ein Feld JEDES Eintrags (gemessen) — die Quelle trennt die Fassungen.
        CanHearingImpaired = true,

        // Keine Umrechnung: der Abruf nimmt keine Bildrate entgegen.
        CanConvertFramerate = false,

        // Behälter: ja als Angebot, nein im Upload-Slot (siehe oben).
        CanOfferSeasonPacks = true,
        CanSeasonPacks = false,
        TakesPrebuiltPack = false,

        // Titel werden gesucht, nicht angelegt — die Schnittstelle kennt keinen Anlege-Weg.
        CanCreateTitle = false,

        // F-M835 (Betreiberansage 30.11.2026): die Kopfzeilen JEDER Antwort nennen die Töpfe
        // (x-ratelimit-remaining-hour/-day, gemessen 1798/1800 und 6730/7200) — die Quelle führt also
        // ein lesbares Kontingent, und der Lauf fragt sie danach. Steht Stunde oder Tag auf 0, pausiert
        // die Quelle für den Rest des Laufs; nur das Minutenfenster wird ausgesessen.
        CanQuota = true,

        ServesSeries = true,
        ServesMovies = true,

        SendsMediaHash = false,

        // F-M769: kein Alt-Client dieses Builds — die Quelle hängt am allgemeinen Engine-Endpunkt.
        UsesEngineEndpoint = true,
        OwnsArchiveFetch = false,

        // Gemessen: searchType=imdb (tt0903747 → sechs Einträge) und searchType=text (Dark → drei
        // Staffeln). Einen TMDb- oder Hash-Weg nennt die Schnittstelle nicht.
        SearchesByImdb = true,
        SearchesByTmdb = false,
        SearchesByName = true,
        SearchesByHash = false,

        // Die Quelle nennt keine Taktgrenze für Anfragen; ihre Fenster stehen in jeder Antwort und
        // werden von der Sonderlocke ausgesessen (F-M830). Erfunden wird hier keine Zahl.
        Pace = new SourcePace(),

        Language = SourceLanguages.Voice(SourceKey),
    };

    /// <inheritdoc />
    public SourceCapabilities Capabilities { get; }

    /// <inheritdoc />
    public IReadOnlyList<SourceField> Fields => Declared;

    /// <summary>Gets F-M683: die Einstellungen, die diese Engine aus ihrer Datei gelesen hat.</summary>
    public SourceSettings Settings { get; }

    /// <summary>
    /// Gets a value indicating whether F-M831: Staffel-Behälter angeboten werden UND den Einzelfolgen
    /// vorgezogen sind. Steht einer der beiden Schalter aus, liefert die Suche keine Behälter — die
    /// Frage „Behälter oder Folge" beantwortet damit die Quelle selbst, nicht der Ablauf.
    /// </summary>
    public bool PreferSeasonZip { get; private set; } = true;

    /// <summary>Gets der Client dieser Quelle — für Prüfungen und die Selbstauskunft.</summary>
    public SubsourceClient Client => _client;

    /// <inheritdoc />
    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!Settings.IsConfigured)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(Settings.Problem));
        }

        if (_client.ApiKey.Length == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "subsource.net needs an API key — the source carries none"));
        }

        // Die Sprachen der Anfrage in der Schreibweise der Seite. Führt sie eine nicht, fällt sie weg —
        // das ist ein Ergebnis und kein Fehler (wie bei den anderen Engines).
        IReadOnlyList<string> sprachen = SourceNeutral.MapLanguages(request.Languages, SubsourceLanguages.ToSite);
        if (request.Languages.Count > 0 && sprachen.Count == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "subsource.net knows none of the requested languages"));
        }

        IReadOnlyList<int> titel = await ResolveAsync(request, ct).ConfigureAwait(false);
        if (titel.Count == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "subsource.net knows no entry for this title"));
        }

        var kandidaten = new List<SourceCandidate>();
        var gesehen = new HashSet<int>();

        var fragen = sprachen.Count > 0 ? sprachen.Select(s => (string?)s).ToList() : new List<string?> { null };

        foreach (int movieId in titel)
        {
            foreach (string? sprache in fragen)
            {
                Sammlung sammlung = await SammleAsync(movieId, sprache, request, ct).ConfigureAwait(false);
                if (sammlung.Fault is { } fehler)
                {
                    if (fehler.Kind is SourceFault.AuthFailed or SourceFault.RateLimited)
                    {
                        // Anmeldung oder Bremse: die nächste Seite scheitert genauso.
                        return SourceSearchAnswer.Because(fehler);
                    }

                    continue;
                }

                foreach (SubsourceEntry eintrag in sammlung.Entries)
                {
                    if (!gesehen.Add(eintrag.SubtitleId))
                    {
                        continue;
                    }

                    SourceCandidate? kandidat = Kandidat(eintrag, sprache, request);
                    if (kandidat is not null)
                    {
                        kandidaten.Add(kandidat);
                    }
                }

                if (request.EarlyStop > 0 && kandidaten.Count >= request.EarlyStop)
                {
                    break;
                }
            }

            if (request.EarlyStop > 0 && kandidaten.Count >= request.EarlyStop)
            {
                break;
            }
        }

        return new SourceSearchAnswer(kandidaten);
    }

    /// <summary>
    /// Löst den Titel auf die Nummer(n) auf, unter denen die Seite ihn führt. Bei einer Serie ist das
    /// EINE Nummer JE STAFFEL — gewählt wird der Eintrag, dessen <c>season</c> der gefragten entspricht
    /// (gemessen: Dark S1 = 29047, S2 = 29171, alle mit derselben IMDb-Kennung).
    /// </summary>
    /// <param name="request">Die Anfrage.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die Nummern; leer, wenn die Seite den Titel nicht kennt.</returns>
    private async Task<IReadOnlyList<int>> ResolveAsync(SourceSearchRequest request, CancellationToken ct)
    {
        // F-M686: die Nummer, die das Medium bei dieser Quelle schon hat, führt — dann wird nicht
        // gesucht. Für diese Quelle führt der Bestand heute keine (es gibt keine Spalte dafür).
        if (int.TryParse(request.MediaNumber, NumberStyles.Integer, CultureInfo.InvariantCulture, out int bekannt)
            && bekannt > 0)
        {
            return new[] { bekannt };
        }

        // F-M962: die Titelsuche ist staffelweit dieselbe — sie wird EINMAL je (Kennung, Name) gefragt.
        string name = request.OriginalName.Length > 0 ? request.OriginalName : request.Name;
        string titelSchluessel = "t|" + (request.ImdbId ?? string.Empty).Trim().ToLowerInvariant()
            + "|" + name.Trim().ToLowerInvariant();
        SubsourceLookup antwort = await _titelCache
            .GetAsync(
                titelSchluessel,
                () => _client.SearchTitlesAsync(request.ImdbId, name, ct),
                a => a.Ok,
                ct)
            .ConfigureAwait(false);

        if (!antwort.Ok)
        {
            _context.Trace?.Invoke(
                "subsource.net: title search failed — " + (antwort.Reason ?? "HTTP "
                    + antwort.Status.ToString(CultureInfo.InvariantCulture)));
            return Array.Empty<int>();
        }

        string art = request.IsSeries ? "tvseries" : "movie";
        IEnumerable<SubsourceTitle> passend = antwort.Titles
            .Where(t => string.Equals(t.Type, art, StringComparison.OrdinalIgnoreCase));

        if (request.IsSeries && request.Season is > 0)
        {
            passend = passend.Where(t => t.Season == request.Season);
        }

        // Die Kennung des Titels schlägt alles andere: sie ist die einzige Angabe, die nicht rät.
        var liste = passend.ToList();
        if (!string.IsNullOrWhiteSpace(request.ImdbId))
        {
            var mitKennung = liste
                .Where(t => string.Equals(t.ImdbId, request.ImdbId.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (mitKennung.Count > 0)
            {
                liste = mitKennung;
            }
        }

        if (liste.Count == 0)
        {
            return Array.Empty<int>();
        }

        // Bei einer Serie ohne Staffelangabe bleibt der erste Eintrag; er ist der, den die Seite für
        // die Serie führt. Geraten wird keine Staffel.
        return request.IsSeries && request.Season is not > 0
            ? new[] { liste[0].MovieId }
            : liste.Select(t => t.MovieId).Distinct().ToList();
    }

    /// <summary>
    /// Liest die Einträge EINES Titels (bei einer Serie: einer Staffel) für EINE Sprache. Liefert der
    /// Sprachfilter NICHTS, wird die Seite EINMAL ohne Filter gelesen und die Sprache am Eintrag
    /// geprüft — ein Name, den die Tafel nicht kennt, kostet damit keine Kandidaten.
    /// </summary>
    /// <param name="movieId">Die Nummer des Titels bei der Seite.</param>
    /// <param name="sprache">Der Name der Sprache bei der Seite, oder null.</param>
    /// <param name="request">Die Anfrage (für die Suchbreite).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die Einträge und, wenn es schiefging, der Grund.</returns>
    private async Task<Sammlung> SammleAsync(
        int movieId, string? sprache, SourceSearchRequest request, CancellationToken ct)
    {
        Sammlung erste = await SeitenAsync(movieId, sprache, request.EarlyStop, ct).ConfigureAwait(false);
        if (erste.Fault is not null || sprache is null || erste.Entries.Count > 0)
        {
            return erste;
        }

        if (_context.Trace is not null)
        {
            _context.Trace.Invoke(
                "subsource.net: language '" + sprache + "' returned nothing — retrying without the filter");
        }

        return await SeitenAsync(movieId, null, request.EarlyStop, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Blättert die Einträge eines Titels durch — höchstens <see cref="MaxPagesPerTitle"/> Seiten.
    /// </summary>
    /// <param name="movieId">Die Nummer des Titels bei der Seite.</param>
    /// <param name="sprache">Der Name der Sprache bei der Seite, oder null.</param>
    /// <param name="earlyStop">Die Suchbreite (0 = alle Seiten bis zur Grenze).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die Einträge und, wenn es schiefging, der Grund.</returns>
    private async Task<Sammlung> SeitenAsync(
        int movieId, string? sprache, int earlyStop, CancellationToken ct)
    {
        var eintraege = new List<SubsourceEntry>();
        int seiten = 1;

        for (int seite = 1; seite <= Math.Min(seiten, MaxPagesPerTitle); seite++)
        {
            // F-M962: eine Seite ist eine reine Funktion aus (Titel, Sprache, Seite, Größe) — dieselbe
            // Anfrage liefert dieselben Zeilen. Der Schlüssel trägt alle vier Angaben.
            string seitenSchluessel = "p|" + movieId.ToString(CultureInfo.InvariantCulture)
                + "|" + (sprache ?? "-")
                + "|" + seite.ToString(CultureInfo.InvariantCulture)
                + "|" + PageSize.ToString(CultureInfo.InvariantCulture);
            SubsourcePage antwort = await _seitenCache
                .GetAsync(seitenSchluessel, () => _client.SubtitlesAsync(movieId, sprache, seite, PageSize, ct), a => a.Ok, ct)
                .ConfigureAwait(false);

            if (!antwort.Ok)
            {
                SourceFaultInfo grund = Fault(antwort.Status, antwort.Reason);
                if (eintraege.Count > 0 && grund.Kind is not (SourceFault.AuthFailed or SourceFault.RateLimited))
                {
                    // Was schon da ist, bleibt: eine abgebrochene zweite Seite ist kein Grund, die
                    // erste wegzuwerfen.
                    break;
                }

                return new Sammlung(eintraege, grund);
            }

            eintraege.AddRange(antwort.Entries);
            seiten = antwort.Pages > 0 ? antwort.Pages : 1;

            if (earlyStop > 0 && eintraege.Count >= earlyStop)
            {
                break;
            }
        }

        return new Sammlung(eintraege, null);
    }

    /// <summary>
    /// Macht aus EINEM Eintrag einen Kandidaten — oder null, wenn er nicht zur Frage passt. Hier
    /// stehen die drei Prüfungen, die die Seite selbst NICHT macht: die Sprache (der Filter ist
    /// unzuverlässig), die Folge (es gibt keinen Folgen-Parameter) und die Fassung (HI oder normal).
    /// </summary>
    /// <param name="eintrag">Der Eintrag der Seite.</param>
    /// <param name="sprache">Die gefragte Sprache bei der Seite, oder null.</param>
    /// <param name="request">Die Anfrage.</param>
    /// <returns>Der Kandidat, oder null.</returns>
    private SourceCandidate? Kandidat(SubsourceEntry eintrag, string? sprache, SourceSearchRequest request)
    {
        string iso = SourceNeutral.CandidateLanguage(eintrag.Language, SubsourceLanguages.FromSite);

        if (request.Languages.Count > 0)
        {
            var gewuenscht = request.Languages
                .Select(SourceNeutral.IsoLanguage)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!gewuenscht.Contains(iso))
            {
                return null;
            }
        }

        if (request.HearingImpaired is { } variante && eintrag.HearingImpaired != variante)
        {
            return null;
        }

        string release = eintrag.ReleaseInfo.FirstOrDefault(r => r.Length > 0)
            ?? "subsource " + eintrag.SubtitleId.ToString(CultureInfo.InvariantCulture);

        int staffel = 0;
        int folge = 0;
        bool behaelter = false;

        if (request.IsSeries)
        {
            (staffel, folge, behaelter) = Deuten(eintrag.ReleaseInfo);

            // Eine Staffel, die eine ANDERE ist als die gefragte, gehört nicht hierher.
            if (staffel > 0 && request.Season is > 0 && staffel != request.Season)
            {
                return null;
            }

            // Ohne Folge im Namen ist der Eintrag für eine bestimmte Folge nicht zu gebrauchen —
            // ausser er ist ein Behälter, aus dem die Folge beim Entpacken gewählt wird (F-M215).
            if (request.Episode is > 0 && folge != request.Episode && !behaelter)
            {
                return null;
            }

            // F-M831: ein Behälter zählt nur, wenn der Betreiber ihn will. Steht „Season packs" oder
            // „Prefer season pack" aus, bleibt er in der Liste der Seite — angeboten wird er nicht.
            if (behaelter && !PreferSeasonZip)
            {
                return null;
            }
        }

        int griffFolge = request.Episode ?? folge;
        string griff = (behaelter ? PackPrefix : SinglePrefix)
            + eintrag.SubtitleId.ToString(CultureInfo.InvariantCulture)
            + ":"
            + griffFolge.ToString(CultureInfo.InvariantCulture);

        // Der Behälter nennt SEINE Staffel; die Folge nennt er nicht (er deckt viele).
        return new SourceCandidate(griff, iso, eintrag.HearingImpaired, release, behaelter)
        {
            Season = staffel > 0 ? staffel : request.Season ?? 0,
            Episode = behaelter ? 0 : folge,
            Fps = eintrag.Fps,
            Downloads = eintrag.Downloads,
            Author = null,
            OriginalName = null,
            EntryId = eintrag.SubtitleId.ToString(CultureInfo.InvariantCulture),
            Address = null,
            ReportId = null,
            ContainerFileCount = behaelter && eintrag.Files > 0 ? eintrag.Files : 0,
        };
    }

    /// <summary>
    /// Liest Staffel, Folge und Behälter aus den Releasenamen eines Eintrags. Die Reihenfolge ist die
    /// der Messung: erst die ausdrückliche Folge (<c>S01E04</c>, <c>1x04</c>), dann die führende
    /// Folgennummer mit Null (<c>06 In der Hoehle des Loewen</c>), zuletzt die Staffel allein — und
    /// genau die ist es, die einen Behälter ausmacht (gemessen: <c>Dark.S01</c> trug zehn Dateien).
    /// </summary>
    /// <param name="releaseInfo">Die Releasenamen des Eintrags.</param>
    /// <returns>Staffel, Folge (0 = keine) und ob der Eintrag ein Behälter ist.</returns>
    private static (int Staffel, int Folge, bool Behaelter) Deuten(IReadOnlyList<string> releaseInfo)
    {
        int staffel = 0;
        foreach (string name in releaseInfo)
        {
            Match treffer = EpisodePattern.Match(name);
            if (!treffer.Success)
            {
                treffer = CrossPattern.Match(name);
            }

            if (treffer.Success)
            {
                int s = int.Parse(treffer.Groups["s"].Value, CultureInfo.InvariantCulture);
                int e = int.Parse(treffer.Groups["e"].Value, CultureInfo.InvariantCulture);
                if (e > 0)
                {
                    return (s, e, false);
                }
            }
        }

        // Keine ausdrückliche Folge: die führende Nummer mit Null ist die Folge.
        foreach (string name in releaseInfo)
        {
            Match treffer = LeadingEpisodePattern.Match(name.Trim());
            if (treffer.Success
                && int.TryParse(treffer.Groups["e"].Value, CultureInfo.InvariantCulture, out int e)
                && e > 0)
            {
                return (StaffelIn(releaseInfo), e, false);
            }
        }

        staffel = StaffelIn(releaseInfo);

        // Eine Staffel ohne Folge ist ein Behälter über die ganze Staffel.
        return (staffel, 0, staffel > 0);
    }

    /// <summary>Die Staffel aus den Releasenamen, oder 0.</summary>
    /// <param name="releaseInfo">Die Releasenamen.</param>
    /// <returns>Die Staffel.</returns>
    private static int StaffelIn(IReadOnlyList<string> releaseInfo)
    {
        foreach (string name in releaseInfo)
        {
            Match treffer = SeasonPattern.Match(name);
            if (!treffer.Success)
            {
                continue;
            }

            string zahl = treffer.Groups["s"].Success ? treffer.Groups["s"].Value : treffer.Groups["t"].Value;
            if (int.TryParse(zahl, CultureInfo.InvariantCulture, out int staffel) && staffel > 0)
            {
                return staffel;
            }
        }

        return 0;
    }

    /// <inheritdoc />
    public async Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        (int id, int folge, bool behaelter) = ParseHandle(request.Handle);
        int gewuenscht = request.Episode is > 0 ? request.Episode.Value : folge;

        if (id <= 0)
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("no usable handle of this source"));
        }

        if (_client.ApiKey.Length == 0)
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.AuthFailed(
                "subsource.net needs an API key — the source carries none"));
        }

        // F-M845: der Schluessel nennt die QUELLE und den Eintrag — der Griff allein ist nicht eindeutig.
        string ablageSchluessel = "subsource-" + id.ToString(CultureInfo.InvariantCulture) + ".zip";
        bool ausDerAblage = false;
        byte[]? zip = null;
        if (_ablage is { Enabled: true } && _ablage.TryGet(ablageSchluessel, out byte[]? abgelegt) && abgelegt is { Length: > 0 })
        {
            zip = abgelegt;
            ausDerAblage = true;
        }

        try
        {
            if (zip is null)
            {
                SubsourceFile datei = await _client.DownloadAsync(id, ct).ConfigureAwait(false);
                if (!datei.Ok)
                {
                    return SourceFetchAnswer.Because(Fault(datei.Status, datei.Reason)) with { Status = datei.Status };
                }

                zip = datei.Bytes;

                // Abgelegt wird nur ein echter Behälter (ZIP). Eine einzelne SRT ist billig und
                // ohnehin folgenspezifisch — sie in die Ablage zu legen, würde nur Platz kosten.
                if (_ablage is { Enabled: true } && IstBehaelter(zip))
                {
                    _ablage.Put(ablageSchluessel, zip);
                }
            }

            SourceFetchAnswer antwort = Unpack(zip, id, gewuenscht, behaelter, request.MemberName);
            return ausDerAblage ? antwort with { ServedFromCache = true } : antwort;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
        }
    }

    /// <summary>
    /// F-M845: Ist das ein Archiv (ZIP)? Nur ein Behälter gehört in die Ablage — eine einzelne SRT
    /// würde dort nur Platz kosten. Erkannt wird das an der Signatur <c>PK\u0003\u0004</c>.
    /// </summary>
    /// <param name="bytes">Die geholten Bytes.</param>
    /// <returns>Wahr, wenn es ein ZIP ist.</returns>
    private static bool IstBehaelter(byte[] bytes)
        => bytes.Length > 4 && bytes[0] == 0x50 && bytes[1] == 0x4B && bytes[2] == 0x03 && bytes[3] == 0x04;

    /// <summary>
    /// Entpackt das ZIP und wählt die gewünschte Datei. Die Reihenfolge ist die der Grenze: ein
    /// genannter Mitgliedsname schlägt alles, dann die Folge (aus dem Griff oder dem Auftrag), dann —
    /// wenn das Archiv genau EINE Datei führt — diese. Mehrere Dateien ohne Folge ergeben NICHTS: die
    /// erste zu nehmen hieße, die falsche Folge neben die Videodatei zu legen (F-M215).
    /// </summary>
    /// <param name="bytes">Das ZIP.</param>
    /// <param name="id">Die Kennung des Eintrags (für die Antwort).</param>
    /// <param name="folge">Die gewünschte Folge (0 = keine).</param>
    /// <param name="behaelter">Wahr, wenn der Griff einen Behälter nennt (nur für das Protokoll).</param>
    /// <param name="member">Der Mitgliedsname aus dem Auftrag, wenn einer genannt ist.</param>
    /// <returns>Die Bytes der gewählten Datei, ihr Name, die Kennung und der Inhalts-Hash.</returns>
    private SourceFetchAnswer Unpack(byte[] bytes, int id, int folge, bool behaelter, string? member)
    {
        try
        {
            using var archiv = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            var dateien = archiv.Entries
                .Where(e => e.Length > 0 && !string.IsNullOrEmpty(e.Name))
                .ToList();

            if (dateien.Count == 0)
            {
                return SourceFetchAnswer.Because(SourceFaultInfo.NotFound(
                    "the container of subsource.net holds no file")) with { Status = 200 };
            }

            ZipArchiveEntry? gewaehlt = null;

            if (!string.IsNullOrWhiteSpace(member))
            {
                gewaehlt = dateien.FirstOrDefault(e =>
                    string.Equals(e.FullName, member, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.Name, member, StringComparison.OrdinalIgnoreCase));
            }

            gewaehlt ??= folge > 0 ? NachFolge(dateien, folge) : null;

            if (gewaehlt is null && dateien.Count == 1)
            {
                gewaehlt = dateien[0];
            }

            if (gewaehlt is null)
            {
                _context.Trace?.Invoke(
                    "subsource.net: entry " + id.ToString(CultureInfo.InvariantCulture) + " holds "
                    + dateien.Count.ToString(CultureInfo.InvariantCulture) + " file(s) and none matches episode "
                    + folge.ToString(CultureInfo.InvariantCulture) + (behaelter ? " (pack)" : string.Empty));

                return SourceFetchAnswer.Because(SourceFaultInfo.NotFound(
                    "the container holds " + dateien.Count.ToString(CultureInfo.InvariantCulture)
                    + " file(s) and none matches the requested episode")) with { Status = 200 };
            }

            using Stream strom = gewaehlt.Open();
            using var puffer = new MemoryStream();
            strom.CopyTo(puffer);
            byte[] inhalt = puffer.ToArray();

            if (inhalt.Length == 0)
            {
                return SourceFetchAnswer.Because(SourceFaultInfo.NotFound(
                    "the chosen file is empty")) with { Status = 200 };
            }

            return new SourceFetchAnswer(
                inhalt, gewaehlt.Name, id.ToString(CultureInfo.InvariantCulture), SourceNeutral.ContentHash(inhalt))
            {
                Status = 200,
            };
        }
        catch (InvalidDataException ex)
        {
            // Kein ZIP: die Quelle hat etwas anderes geschickt, als ihre Kopfzeile behauptet.
            return SourceFetchAnswer.Because(SourceFaultInfo.Transient("not a container: " + ex.Message));
        }
    }

    /// <summary>
    /// Die Datei zu einer Folge: erst nach dem ausdrücklichen Muster im Dateinamen (<c>S01E04</c>,
    /// <c>1x04</c>), dann nach der führenden Nummer (<c>06 …</c>). Untertitel-Erweiterungen werden
    /// bevorzugt, damit eine beiliegende <c>.nfo</c> nie gewinnt.
    /// </summary>
    /// <param name="dateien">Die Dateien des Archivs.</param>
    /// <param name="folge">Die gewünschte Folge.</param>
    /// <returns>Die Datei, oder null.</returns>
    private static ZipArchiveEntry? NachFolge(IReadOnlyList<ZipArchiveEntry> dateien, int folge)
    {
        var untertitel = dateien
            .Where(e => SubtitleExtensions.Contains(Path.GetExtension(e.Name), StringComparer.OrdinalIgnoreCase))
            .ToList();
        var kandidaten = untertitel.Count > 0 ? untertitel : dateien.ToList();

        foreach (ZipArchiveEntry datei in kandidaten)
        {
            Match treffer = EpisodePattern.Match(datei.Name);
            if (!treffer.Success)
            {
                treffer = CrossPattern.Match(datei.Name);
            }

            if (treffer.Success
                && int.TryParse(treffer.Groups["e"].Value, CultureInfo.InvariantCulture, out int e)
                && e == folge)
            {
                return datei;
            }
        }

        foreach (ZipArchiveEntry datei in kandidaten)
        {
            Match treffer = LeadingEpisodePattern.Match(datei.Name);
            if (treffer.Success
                && int.TryParse(treffer.Groups["e"].Value, CultureInfo.InvariantCulture, out int e)
                && e == folge)
            {
                return datei;
            }
        }

        // Gemessen 30.11.2026: manche Behälter der Seite benennen ihre Mitglieder NUR mit der Folge —
        // „1.srt" bis „20.srt" (The.Rookie.S01.1080p.AMZN.WEB-DL.DDP5.1.H.264-NTb, 20 Dateien,
        // 405.428 Bytes). Ohne diesen Durchgang fand der Abruf keine Datei und meldete „the container
        // holds 20 file(s) and none matches the requested episode" — gemessen im Lauf 16:11.
        foreach (ZipArchiveEntry datei in kandidaten)
        {
            string ohneEndung = Path.GetFileNameWithoutExtension(datei.Name).Trim();
            if (ohneEndung.Length > 0
                && ohneEndung.All(char.IsDigit)
                && int.TryParse(ohneEndung, NumberStyles.Integer, CultureInfo.InvariantCulture, out int nurFolge)
                && nurFolge == folge)
            {
                return datei;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await Task.CompletedTask.ConfigureAwait(false);

        // Kein Abgabe-Weg: die Schnittstelle führt keine Route dafür (gemessen 30.11.2026). Es gibt
        // also keine Antwort, die ein Urteil wäre — Failed, wie bei einem fehlenden Meldeweg.
        SourceTitleAnswer titel = request.EnsureTitle
            ? new SourceTitleAnswer(
                SourceTitleState.NotAskable, null,
                "subsource.net has no route to create a title")
            : SourceTitleAnswer.NotAsked;

        return SourceSendAnswer.Failed(
            "subsource.net offers no upload route — this source only downloads") with { Title = titel };
    }

    /// <inheritdoc />
    public async Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);

        // Kein Meldeweg: es gibt keine Antwort, also kein Urteil — Failed.
        return SourceReportAnswer.Failed("subsource.net has no reporting channel");
    }

    /// <summary>
    /// Der normalisierte Fehler zu einem Status der Quelle. 429 ist die Bremse: die Frist aus
    /// <c>x-ratelimit-reset</c> ist die Wartezeit, die der Lauf bekommt (F-M821 delegiert sie an das
    /// Recovery-Feuer). 401/403 ist der Zugang, 404 der fehlende Eintrag.
    /// </summary>
    /// <param name="status">Der HTTP-Status.</param>
    /// <param name="reason">Der Klartext der Quelle, wenn sie einen mitgibt.</param>
    /// <returns>Der Fehler.</returns>
    private SourceFaultInfo Fault(int status, string? reason)
    {
        if (status == 429)
        {
            return SourceFaultInfo.RateLimited(
                SourceNeutral.SecondsUntil(_client.LastResetUtc, _context.Clock),
                reason ?? "HTTP 429");
        }

        return SourceNeutral.FaultForStatus(status, _client.LastResetUtc, _context.Clock)
               ?? SourceFaultInfo.Rejected(reason);
    }

    /// <summary>
    /// Zerlegt den Griff <c>s:&lt;id&gt;:&lt;folge&gt;</c> beziehungsweise
    /// <c>p:&lt;id&gt;:&lt;folge&gt;</c>. Ein Griff ohne Präfix (nur Ziffern) wird als Einzelfolge
    /// gelesen — dieselbe Kennung, dieselbe Datei.
    /// </summary>
    /// <param name="handle">Der Griff der Suche.</param>
    /// <returns>Kennung, Folge und ob der Griff einen Behälter nennt.</returns>
    private static (int Id, int Folge, bool Behaelter) ParseHandle(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            return (0, 0, false);
        }

        string rest = handle.Trim();
        bool behaelter = rest.StartsWith(PackPrefix, StringComparison.Ordinal);
        if (behaelter || rest.StartsWith(SinglePrefix, StringComparison.Ordinal))
        {
            rest = rest[2..];
        }

        string[] teile = rest.Split(':');
        int id = int.TryParse(teile[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int kennung)
            ? kennung
            : 0;
        int folge = teile.Length > 1
            && int.TryParse(teile[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int nummer)
            ? nummer
            : 0;

        return (id, folge, behaelter);
    }

    /// <summary>Die Einträge EINES Titels für EINE Sprache, oder der Grund.</summary>
    /// <param name="Entries">Die Einträge.</param>
    /// <param name="Fault">Der Grund, oder null.</param>
    private sealed record Sammlung(IReadOnlyList<SubsourceEntry> Entries, SourceFaultInfo? Fault);
}
