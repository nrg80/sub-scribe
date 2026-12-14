// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the Free
// Software Foundation, either version 3 of the License, or (at your option)
// any later version.
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Subf2m;

/// <summary>
/// subf2m.co als Quelle: Filme UND Serien, ohne Zugang, ohne Schnittstelle — HTML, und das ist der
/// ganze Weg. Der Griff, den die Suche ausgibt, trägt alles, was der Abruf braucht:
/// <c>2m:&lt;slug&gt;:&lt;sprachkennung&gt;:&lt;eintrag&gt;:&lt;folge&gt;</c>. Der Ablauf reicht bei
/// Behältern KEINE Folge weiter (<see cref="SourceFetchRequest"/>), deshalb muss sie im Griff stehen.
/// <para>
/// Was diese Quelle NICHT kann, und zwar gemessen: keinen Upload (die Seite hat keinen; <c>/upload</c>,
/// <c>/login</c>, <c>/register</c> antworten 404 — sie ist reine Ausgabeseite) und keine Meldung. Beides
/// steht als <see cref="SourceSendAnswer.Failed"/> bzw. <see cref="SourceReportAnswer.Failed"/> und
/// nicht als Verweigerung des Laufs.
/// </para>
/// <para>
/// Ein Behälter ist hier, was das ZIP als mehr als eine Untertiteldatei hergibt — ein Name auf der
/// Seite ist nur ein Hinweis (gemessen: <c>S01.COMPLETE</c> nennt EINEN Namen und enthält ZEHN
/// Dateien, <c>s01e06</c> nennt zwei Namen für DIESELBE Datei). Der Hinweis entscheidet deshalb
/// nichts, er beschleunigt nur die Vorauswahl.
/// </para>
/// </summary>
public sealed class Subf2mEngine : ISourceEngine
{
    /// <summary>Der Schlüssel der Quelle.</summary>
    public const string SourceKey = "subf2m";

    /// <summary>Der Griff der Suche.</summary>
    public const string HandlePrefix = "2m:";

    /// <summary>Feld: Download-Richtung.</summary>
    public const string FieldDownloadEnabled = "downloadEnabled";

    /// <summary>Feld: Packs (Staffelarchive) anbieten und annehmen.</summary>
    public const string FieldPacksEnabled = "packsEnabled";

    /// <summary>Feld: Staffelpack statt Einzelfolgen (Stufe 1 der Suche).</summary>
    public const string FieldPreferSeasonZip = "preferSeasonZip";

    /// <summary>
    /// Feld: nur Einträge mit der Bewertung <c>good</c>. Aus ist die Vorgabe — der Betreiber will
    /// erst alle Einträge sehen und die Bewertung nur auf Wunsch als Filter (Ansage 09.12.2026).
    /// </summary>
    public const string FieldGoodOnly = "goodTagOnly";

    /// <summary>
    /// Die Selbstauskunft dieser Quelle. Der Sitz trägt die festen Fähigkeiten; der Schalter des
    /// Betreibers wird in der Instanz darübergelegt.
    /// </summary>
    public static SourceCapabilities Seat { get; } = new SourceCapabilities
    {
        Key = SourceKey,
        DisplayName = "subf2m.co",
        TabName = "subf2m",
        ShortName = "subf2m",
        CanUpload = false,
        CanReport = false,
        ServesSeries = true,
        ServesMovies = true,
        // Die Seite führt keine eigene Variante für Hörgeschädigte; das Feld gibt es dort nicht.
        CanHearingImpaired = false,

        // F-M997: seit die Seite HI gar nicht kennt, ist ihre Antwort für beide Seiten dieselbe —
        // eine Frage bedient beide, der Schlüssel trägt das Merkmal nicht mehr.
        SearchSweepsBothHiSides = true,

        // F-M997: `-season-N` listet die ganze Staffel; die Folge wählt der Aufrufer beim Lesen.
        SearchTakesSeasonAlone = true,
        CanOfferSeasonPacks = true,
        // F-M654: der Staffel-Slot des UPLOADS bleibt aus — diese Quelle lädt nichts hoch, und ein
        // wahres Feld hier würde die anderen Quellen dauerhaft blockieren.
        CanSeasonPacks = false,
        // F-M769: die Quelle holt ihre Behälter selbst.
        OwnsArchiveFetch = false,
        // F-M933 (k): OHNE diese Zeile fragt der Lauf die Quelle NIE. Der Ablauf filtert seine
        // Frage-Reihenfolge auf Quellen mit einem verdrahteten Download-Endpunkt
        // (`EndpointFor(...) is { Wired: true }`), und der Endpunkt-Katalog bekommt nur die Engines,
        // die `UsesEngineEndpoint` melden. Gemessen 09.12.2026 im Lauf auf prod: subf2m stand mit
        // Licht grün, Karte an und Schalter an in der Registry — und hatte nach 47 Artikeln
        // `Requests: 0`, weil es hier fehlte. subsource.net und opensubtitles.com melden es genauso.
        UsesEngineEndpoint = true,
        SearchesByImdb = true,
        SearchesByName = true,
        SearchesByTmdb = false,
        SearchesByHash = false,
        Pace = new SourcePace(),

        // F-M735: die Tafel der Seite steht im Client.
        Language = SourceLanguages.Voice(SourceKey) ?? new SourceLanguageVoice(
            Subf2mLanguages.ToSite, Subf2mLanguages.FromSite, Subf2mLanguages.Supported),
    };

    /// <summary>F-M683: die Felder, die diese Quelle erklärt — nur Schalter, kein Geheimnis.</summary>
    public static IReadOnlyList<SourceField> Declared { get; } = new SourceField[]
    {
        new(FieldDownloadEnabled, "Download", SourceFieldKind.Switch, Default: "true",
            Group: SourceField.Badges, Help: null),
        new(FieldPacksEnabled, "Packs", SourceFieldKind.Switch, Default: "true",
            Group: SourceField.Badges, Help: null),
        new(FieldPreferSeasonZip, "Prefer season pack", SourceFieldKind.Switch, Default: "true",
            Help: "Takes the season pack instead of single episodes."),
        new(FieldGoodOnly, "Good tag only", SourceFieldKind.Switch, Default: "false",
            Help: "Takes only entries the site rates good. Default: off."),
    };

    private readonly Subf2mClient _client;
    private readonly SourceEngineContext _context;
    private readonly SourceSettings _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="Subf2mEngine"/> class.
    /// </summary>
    /// <param name="client">Der Client, oder null — dann baut ihn die Engine über den gereichten HttpClient.</param>
    /// <param name="context">Was das Plugin reicht.</param>
    /// <param name="seasonPacks">Steht diese Quelle in diesem Lauf im Pack-Slot?</param>
    /// <param name="settings">Die Einstellungen aus der eigenen Datei dieser Quelle.</param>
    public Subf2mEngine(
        Subf2mClient? client, SourceEngineContext context, bool seasonPacks, SourceSettings? settings = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _client = client ?? new Subf2mClient(context.Http, context.Trace);
        _settings = settings ?? SourceSettings.Empty(SourceKey, Declared);

        // F-M719: der Schalter "Packs" gilt für beide Richtungen — steht er aus, wird auch beim Holen
        // kein Staffelarchiv verlangt; die Vorliebe ist zusätzlich ihr eigener Schalter.
        // F-M933 (i): der Rückfall ist die VORGABE der Datei (an), nicht der übergebene `seasonPacks`.
        // Der bezeichnet den Upload-Slot (F-M654) und steht bei dieser Quelle immer aus — als Rückfall
        // gelesen hätte er das Holen von Behältern dauerhaft abgeschaltet, obwohl der Schalter „an" zeigt.
        PreferSeasonZip = (SourceSwitches.Flag(SourceKey, FieldPacksEnabled) ?? Seat.CanOfferSeasonPacks)
            && Settings.Switch(FieldPreferSeasonZip);
        OnlyGood = Settings.Switch(FieldGoodOnly);

        Capabilities = Seat with
        {
            // F-M933 (i): hier antwortet der Schalter „Packs" dieser Quelle; ohne Eintrag gilt die
            // Vorgabe der Quelle (an). Der Upload-Slot bleibt unberührt — CanSeasonPacks bleibt aus (F-M654).
            CanOfferSeasonPacks = SourceSwitches.Flag(SourceKey, FieldPacksEnabled) ?? Seat.CanOfferSeasonPacks,
            Diagnostics = new Subf2mDiagnostics(_client),
        };
    }

    /// <summary>Gets was diese Engine kann.</summary>
    public SourceCapabilities Capabilities { get; }

    /// <summary>Gets die erklärten Felder.</summary>
    public IReadOnlyList<SourceField> Fields => Declared;

    /// <summary>Gets die gelesenen Einstellungen.</summary>
    public SourceSettings Settings => _settings;

    /// <summary>Gets Staffelarchive bevorzugen.</summary>
    public bool PreferSeasonZip { get; }

    /// <summary>Gets nur Einträge mit der Bewertung <c>good</c> nehmen.</summary>
    public bool OnlyGood { get; }

    /// <inheritdoc />
    /// <summary>
    /// Die Suchbegriffe für subf2m: die IMDb-Kennung, sonst nichts (F-M938). Eine Titelsuche findet
    /// auf dieser Seite nicht statt — sie liefert je nach Schreibweise fremde Filme derselben Reihe
    /// oder gleich ein Musikvideo, und ein falscher Untertitel ist schlimmer als keiner. Gemessen am
    /// 09.12.2026 löste die Kennung fünf von sechs Titeln sauber auf (Serie, Film, Staffeln);
    /// <c>tt0133093</c> (The Matrix) ist die Ausnahme und liefert Musik — dort bleibt es beim
    /// Nichts-Tun.
    /// </summary>
    /// <param name="imdbId">Die IMDb-Kennung, wenn bekannt.</param>
    /// <returns>Ein Begriff oder leer, wenn nicht zu fragen ist.</returns>
    public static IReadOnlyList<string> Suchbegriffe(string? imdbId)
        => string.IsNullOrWhiteSpace(imdbId) ? Array.Empty<string>() : new[] { imdbId.Trim() };

    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        _client.ResetStatus();

        // F-M938: gesucht wird NUR mit der IMDb-Kennung, nie mit dem Titel (Betreiber-Anweisung
        // 09.12.2026: „Wir machen keine titelsuche bei f2m."). „Matrix" nennt zehn fremde Titel, und
        // „Matrix 1999" trifft neben der richtigen Seite auch eine Fortsetzung mit ähnlichem Jahr —
        // das Laufzeittor trennt die beiden nicht. Der Name ordnet danach nur die gefundenen Seiten
        // (F-M937 d), er filtert nicht. Bei einer Serie ist die Kennung die der Serie: die Seite
        // liefert die Staffelseite, die Folge wählt `PasstZurFolge` lokal aus — eine Frage je Staffel,
        // nicht je Folge.
        IReadOnlyList<string> begriffe = Suchbegriffe(request.ImdbId);
        if (begriffe.Count == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "subf2m.co is searched by its IMDb id — the request carries none"));
        }

        string begriff = begriffe[0];

        IReadOnlyList<Subf2mTreffer> treffer;
        try
        {
            treffer = await _client.SearchAsync(begriff, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
        }

        // F-M937: der Begriff und die Zahl der Treffer gehören ins Protokoll — ohne sie ist "0
        // Kandidaten" nicht zu deuten (gemessen: derselbe Titel liefert je Begriff 10 Treffer oder 2).
        // F-M940: über den Trace-Kanal der Quellen, nicht über LogInformation. Die anderen Quellen
        // schreiben in denselben Kanal (F-M814), und der hängt am Protokoll-Modus „Debug" des Plugins.
        // Ein direkter Information-Aufruf umging diesen Modus und schrieb auch bei „Normal" — gemessen
        // am 09.12.2026: 59 Zeilen in vier Laufminuten, alle unterhalb des Detailpegels.
        _context.Trace?.Invoke($"subf2m Suche \"{begriff}\" — {treffer.Count} Treffer");

        IReadOnlyList<string> seiten = Subf2mClient.SeitenKandidaten(treffer, request.Season, request.Name);
        if (seiten.Count == 0)
        {
            // Kein Fehler: die Seite kennt den Titel nicht (oder diese Staffel nicht).
            return SourceSearchAnswer.Empty;
        }

        string slug = seiten[0];

        if (request.Languages.Count == 0)
        {
            // Die Seite wird je Sprache gefragt; ohne Sprache gibt es keine Frage.
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "subf2m.co is addressed per language; the request names none"));
        }

        var kandidaten = new List<SourceCandidate>();
        IReadOnlyList<string> sprachen = request.Languages;
        _context.Trace?.Invoke($"subf2m Seiten für \"{request.Name}\": {string.Join(" | ", seiten)}");

        foreach (string sprache in sprachen)
        {
            string? siteCode = Subf2mLanguages.ToSite(sprache);
            if (siteCode is null)
            {
                // Führt die Seite die Sprache nicht, ist das ein Ergebnis und kein Fehler — dieser
                // Satz ist die Antwort, nicht ein Abbruch der ganzen Suche.
                return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                    "subf2m.co has no language '" + sprache + "'"));
            }

            IReadOnlyList<Subf2mEintrag> eintraege;
            try
            {
                eintraege = await _client.EntriesAsync(slug, siteCode, ct).ConfigureAwait(false);

                // F-M937: führt der gewählte Slug für diese Sprache nichts, wird die nächste Seite
                // desselben Titels gefragt — die Suche listet die leere Hülle zuerst. Gemessen:
                // the-matrix-1999 trug 0 Einträge, the-matrix 47 arabische. Ein Slug allein hätte den
                // Film für jede Sprache als "nicht verfügbar" verbucht.
                if (eintraege.Count == 0 && seiten.Count > 1)
                {
                    foreach (string weitere in seiten.Skip(1))
                    {
                        IReadOnlyList<Subf2mEintrag> zweite =
                            await _client.EntriesAsync(weitere, siteCode, ct).ConfigureAwait(false);
                        if (zweite.Count > 0)
                        {
                            _context.Trace?.Invoke(
                                $"{request.Name} [{sprache}] — Seite {weitere}: {zweite.Count} Eintrag/Einträge (F-M937)");
                            slug = weitere;
                            eintraege = zweite;
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return SourceSearchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
            }

            if (!Subf2mClient.SprachePasst(eintraege, siteCode))
            {
                // Die Seite zeigte eine andere Sprache (unbekannte Kennung liefert die ganze Filmliste).
                continue;
            }

            foreach (Subf2mEintrag eintrag in eintraege)
            {
                if (OnlyGood && !string.Equals(eintrag.Bewertung, "good", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool behaelter = eintrag.PackHinweis;
                if (!PasstZurFolge(eintrag, request.Season, request.Episode))
                {
                    continue;
                }

                // Ein Behälter ist nur dann ein Angebot, wenn Pakete angeboten werden; ein Einzelner
                // ist es immer.
                if (behaelter && !Capabilities.CanOfferSeasonPacks)
                {
                    continue;
                }

                string release = eintrag.Releases.Count > 0
                    ? string.Join(" / ", eintrag.Releases.Take(2))
                    : eintrag.Labelfrei();

                kandidaten.Add(new SourceCandidate(
                    Griff(slug, siteCode, eintrag.Id, request.Episode ?? 0),
                    SourceNeutral.CandidateLanguage(eintrag.LanguageOf() ?? sprache),
                    false,
                    release,
                    behaelter)
                {
                    Season = request.Season ?? 0,
                    Episode = request.Episode ?? 0,
                    EntryId = eintrag.Id,
                    Address = Subf2mClient.BaseUrl + "/subtitles/" + slug + "/" + siteCode + "/" + eintrag.Id,
                    OriginalName = eintrag.Releases.Count > 0 ? eintrag.Releases[0] : null,
                });
            }
        }

        return new SourceSearchAnswer(kandidaten);
    }

    /// <inheritdoc />
    public async Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!TryParseGriff(request.Handle, out string slug, out string siteCode, out string id, out int folge))
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("no handle"));
        }

        // F-M845: der gemeinsame Archiv-Cache gilt für jede Quelle, die Behälter anbietet. Ein
        // Einzelabruf gehört NICHT hinein — er gilt genau einer Folge.
        string cacheSchluessel = "subf2m-" + slug + "-" + siteCode + "-" + id + ".zip";
        if (_context.ArchiveCache is { } cache && cache.TryGetBody(cacheSchluessel, out byte[]? ausCache, out _)
            && ausCache is { Length: > 0 })
        {
            (IReadOnlyList<Subf2mDatei>? gecacht, int imZipGecacht) = Entpacke(ausCache);
            if (WaehleDatei(gecacht, folge, request.MemberName) is null && imZipGecacht > 1)
            {
                // F-M1033: das ZIP liegt schon in der Ablage und trägt die Folge nicht — eine neue
                // Anfrage brächte dasselbe Archiv. Der Behälter ist geholt (und beim ersten Mal
                // gezählt), die Folge kommt aus einem anderen Kandidaten.
                return new SourceFetchAnswer(Array.Empty<byte>(), string.Empty, id, string.Empty)
                {
                    Status = 200,
                    ServedFromCache = true,
                    ContainerOnly = true,
                    ContainerSubtitles = imZipGecacht,
                };
            }

            if (WaehleDatei(gecacht, folge, request.MemberName) is { } dateiAusCache)
            {
                if (imZipGecacht > 1)
                {
                    _context.Trace?.Invoke(
                        $"[Sub Scribe-Cache] hit \"{cacheSchluessel}\" — {ausCache.Length} B, Archiv aus der Ablage");
                }

                return new SourceFetchAnswer(
                    dateiAusCache.Bytes,
                    dateiAusCache.Name,
                    id,
                    SourceNeutral.ContentHash(dateiAusCache.Bytes))
                {
                    Status = 200,
                    ServedFromCache = true,
                    // F-M1032: der Behälter, aus dem gelesen wurde, nennt seine Einträge — sonst
                    // weiß der Zähler von einem Staffel-ZIP mit 23 Folgen nichts.
                    ContainerSubtitles = imZipGecacht,
                };
            }
        }

        var eintrag = new Subf2mEintrag(id, slug, siteCode, Array.Empty<string>(), string.Empty, string.Empty);
        (IReadOnlyList<Subf2mDatei> dateien, int imZip, int status, byte[]? archiv) =
            await _client.DownloadAsync(eintrag, ct).ConfigureAwait(false);

        // F-M933 (l): der Behälter wandert in die gemeinsame Ablage — aber NUR ein echtes Archiv mit
        // mehreren Dateien. Ein Einzelabruf gilt genau einer Folge und würde unter demselben Schlüssel
        // der nächsten Folge vorgesetzt (dieselbe Grenze wie im Leseteil oben). Ohne diese Zeile war der
        // Leseteil toter Code: gemessen 09.12.2026 stand im ganzen Subf2m-Ordner kein einziges `Put`,
        // also wurde das Staffel-ZIP für jede Folge erneut geladen.
        // F-M980 (Betreiber-Anweisung 12.12.2026: „wir cachen alles"): auch der Einzelabruf wird
        // abgelegt. Der Schluessel nennt Slug, Seitenkennung und Eintragsnummer, also genau diese
        // Datei — die fruehere Grenze (nur Behälter) fällt damit; die Ablage packt Nicht-ZIPs selbst.
        if (archiv is { Length: > 0 } && _context.ArchiveCache is { } ablage)
        {
            ablage.PutBody(cacheSchluessel, archiv, dateien.Count == 1 ? dateien[0].Name : null);
        }

        if (dateien.Count == 0)
        {
            return new SourceFetchAnswer(Array.Empty<byte>(), string.Empty, id, string.Empty)
            {
                Status = status,
            };
        }

        Subf2mDatei? gewaehlt = WaehleDatei(dateien, folge, request.MemberName);
        if (gewaehlt is null)
        {
            // F-M1033 (Betreiber, 14.12.2026: „So war es von Anfang an gemeint"): der Behälter ist
            // GEHOLT — er hat Quota gekostet und liegt in der Ablage. Er zählt als eine Datei mit
            // seinen Einträgen, auch wenn die gewünschte Folge nicht darin war. Bis 12.4.2.146 stand
            // hier nur ein Fehler, und der Abruf verschwand spurlos aus der Statistik (gemessen:
            // 46 ZIPs, 515 solche Zeilen, SeasonPacks 0).
            _context.Trace?.Invoke(
                $"[Sub Scribe-Cache] container fetched \"{cacheSchluessel}\" — {imZip} file(s), "
                + "none matches episode " + folge.ToString(CultureInfo.InvariantCulture) + " (F-M1033)");
            return new SourceFetchAnswer(Array.Empty<byte>(), string.Empty, id, string.Empty)
            {
                Status = status,
                ContainerOnly = true,
                ContainerSubtitles = imZip,
            };
        }

        return new SourceFetchAnswer(
            gewaehlt.Bytes,
            gewaehlt.Name,
            id,
            SourceNeutral.ContentHash(gewaehlt.Bytes))
        {
            Status = status,
            // F-M1032 (Betreiber, 14.12.2026: „Die zip file Zählung klappt immer noch nicht"):
            // subf2m öffnet das Staffel-ZIP und liefert EINE Folge daraus. Der Körper sagt über den
            // Behälter damit nichts — diese Zahl ist die Messung. Gemessen 14.12.2026: ein
            // Staffel-ZIP mit 23 Einträgen, das als eine Datei mit einem Untertitel gezählt wurde.
            ContainerSubtitles = imZip,
        };
    }

    /// <inheritdoc />
    public Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Kein Abgabe-Weg: die Seite ist reine Ausgabeseite (gemessen: /upload, /subtitles/upload,
        // /login, /register antworten 404). Es gibt keine Antwort, die ein Urteil wäre.
        SourceTitleAnswer titel = request.EnsureTitle
            ? new SourceTitleAnswer(
                SourceTitleState.NotAskable, null, "subf2m.co has no route to create a title")
            : SourceTitleAnswer.NotAsked;

        return Task.FromResult(SourceSendAnswer.Failed(
            "subf2m.co offers no upload route — this source only downloads") with { Title = titel });
    }

    /// <inheritdoc />
    public Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
        => Task.FromResult(SourceReportAnswer.Failed("subf2m.co has no reporting channel"));

    /// <summary>Baut den Griff der Suche.</summary>
    /// <param name="slug">Der Slug der Zielseite.</param>
    /// <param name="siteCode">Die Sprachkennung im Pfad.</param>
    /// <param name="id">Die Eintragskennung.</param>
    /// <param name="folge">Die gewünschte Folge (0 = keine).</param>
    /// <returns>Der Griff.</returns>
    public static string Griff(string slug, string siteCode, string id, int folge)
        => HandlePrefix + slug + ":" + siteCode + ":" + id + ":"
            + folge.ToString(CultureInfo.InvariantCulture);

    /// <summary>Liest einen Griff.</summary>
    /// <param name="handle">Der Griff.</param>
    /// <param name="slug">Der Slug.</param>
    /// <param name="siteCode">Die Sprachkennung.</param>
    /// <param name="id">Die Eintragskennung.</param>
    /// <param name="folge">Die Folge (0 = keine).</param>
    /// <returns>Wahr, wenn der Griff lesbar ist.</returns>
    public static bool TryParseGriff(
        string? handle, out string slug, out string siteCode, out string id, out int folge)
    {
        slug = siteCode = id = string.Empty;
        folge = 0;
        if (string.IsNullOrWhiteSpace(handle) || !handle.StartsWith(HandlePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string[] teile = handle[HandlePrefix.Length..].Split(':');
        if (teile.Length < 3)
        {
            return false;
        }

        slug = teile[0];
        siteCode = teile[1];
        id = teile[2];
        if (teile.Length > 3)
        {
            _ = int.TryParse(teile[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out folge);
        }

        return slug.Length > 0 && siteCode.Length > 0 && id.Length > 0;
    }

    /// <summary>
    /// Passt der Eintrag zur gewünschten Folge? Ein Behälter ohne Folgenkennung passt immer (die Folge
    /// kann darin liegen — das ZIP entscheidet), ein Einzelner muss die Kennung tragen.
    /// </summary>
    private static bool PasstZurFolge(Subf2mEintrag eintrag, int? staffel, int? folge)
    {
        if (staffel is not { } s || folge is not { } f || s < 1 || f < 1)
        {
            return true;
        }

        string gesucht = "S" + s.ToString("00", CultureInfo.InvariantCulture)
            + "E" + f.ToString("00", CultureInfo.InvariantCulture);
        if (eintrag.Folgen.Contains(gesucht, StringComparer.Ordinal))
        {
            return true;
        }

        return eintrag.PackHinweis && eintrag.Folgen.Count == 0;
    }

    /// <summary>Entpackt ein ZIP; eine lose Datei kommt als ein Eintrag zurück.</summary>
    private static (IReadOnlyList<Subf2mDatei> Dateien, int ImZip) Entpacke(byte[] roh)
    {
        var dateien = new List<Subf2mDatei>();
        if (roh.Length < 2 || roh[0] != (byte)'P' || roh[1] != (byte)'K')
        {
            dateien.Add(new Subf2mDatei("download.srt", roh));
            return (dateien, 1);
        }

        try
        {
            using var archiv = new System.IO.Compression.ZipArchive(
                new MemoryStream(roh), System.IO.Compression.ZipArchiveMode.Read);
            int imZip = 0;
            foreach (System.IO.Compression.ZipArchiveEntry eintrag in archiv.Entries)
            {
                imZip++;
                if (eintrag.FullName.EndsWith('/') || !Subf2mClient.IstUntertitel(eintrag.Name))
                {
                    continue;
                }

                using Stream strom = eintrag.Open();
                using var puffer = new MemoryStream();
                strom.CopyTo(puffer);
                dateien.Add(new Subf2mDatei(eintrag.Name, puffer.ToArray()));
            }

            return (dateien, imZip);
        }
        catch (InvalidDataException)
        {
            dateien.Add(new Subf2mDatei("download.srt", roh));
            return (dateien, 1);
        }
    }

    /// <summary>
    /// Wählt aus einem Behälter die Datei der gewünschten Folge: erst über den Mitgliedsnamen, dann
    /// über die Folgenkennung im Namen, dann über eine reine Zahl (<c>3.srt</c>), sonst die einzige
    /// Datei.
    /// </summary>
    private static Subf2mDatei? WaehleDatei(
        IReadOnlyList<Subf2mDatei>? dateien, int folge, string? memberName)
    {
        if (dateien is null || dateien.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(memberName))
        {
            Subf2mDatei? genau = dateien.FirstOrDefault(
                d => string.Equals(d.Name, memberName, StringComparison.OrdinalIgnoreCase));
            if (genau is not null)
            {
                return genau;
            }
        }

        if (dateien.Count == 1)
        {
            return dateien[0];
        }

        if (folge > 0)
        {
            string gesucht = folge.ToString("00", CultureInfo.InvariantCulture);
            Subf2mDatei? perName = dateien.FirstOrDefault(d =>
                Subf2mClient.FolgenAus(d.Name).Any(k => k.EndsWith("E" + gesucht, StringComparison.Ordinal)));
            if (perName is not null)
            {
                return perName;
            }

            // Mitglieder, die NUR die Nummer tragen (gemessen bei einem anderen Behälter: 1.srt … 20.srt).
            string nackt = folge.ToString(CultureInfo.InvariantCulture);
            Subf2mDatei? perNummer = dateien.FirstOrDefault(d =>
                string.Equals(Path.GetFileNameWithoutExtension(d.Name), nackt, StringComparison.Ordinal));
            if (perNummer is not null)
            {
                return perNummer;
            }
        }

        return null;
    }

    /// <summary>
    /// Die Selbstauskunft dieser Quelle — sie liest den Client, den sie ohnehin hält.
    /// </summary>
    private sealed class Subf2mDiagnostics : ISourceDiagnostics
    {
        private readonly Subf2mClient _client;

        public Subf2mDiagnostics(Subf2mClient client) => _client = client;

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
