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

using System.Threading;
using System.Threading.Tasks;
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Sources.Msub;
using Jellyfin.Plugin.SubScribe.Sources.Os;
using Jellyfin.Plugin.SubScribe.Sources.Subdl;
using Jellyfin.Plugin.SubScribe.Sources.Subf2m;
using Jellyfin.Plugin.SubScribe.Sources.Subsource;
using Jellyfin.Plugin.SubScribe.Sources.Tvst;

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// F-M682: die EINE Stelle, die die Engines baut. Kein Reflection-Scan, kein DI-Container, kein
/// Service-Locator — die Liste steht hier im Quelltext, damit ein Leser sie in einer Zeile sieht.
/// <para>
/// Die Registrierung ist die einzige Stelle, die Quellennamen kennen darf: jede Engine bekommt ihren
/// Schlüssel von ihrer eigenen Klasse, und der Ablauf fragt danach über
/// <see cref="PackSlot"/> beziehungsweise <see cref="With"/>. Eine neue Quelle anbinden heißt:
/// eine Engine schreiben und hier eine Zeile ergänzen.
/// </para>
/// <para>
/// Die Engines werden aus der Konfiguration gebaut, also MIT den Schaltern des Betreibers: sie
/// bekommen den <see cref="SourceEngineContext"/> (HttpClient, Archiv-Cache, Logger, Zeitgeber und die
/// bereits mit Zugang versehenen Clients) gereicht und legen sich nichts davon selbst an
/// (F-M682, Grenzregel b).
/// </para>
/// </summary>
public sealed class SourceRegistry
{
    private readonly IReadOnlyList<ISourceEngine> _engines;
    private readonly IReadOnlyList<ISourceMaintenance> _maintenance;
    private readonly IReadOnlyList<ISourceStatus> _status;

    /// <summary>
    /// F-M768: die SITZE aller Quellen dieser Fassung — EINE Zeile je Quelle, und die einzige Stelle, an
    /// der eine neue Quelle angemeldet wird. Ein Sitz sagt, was die Quelle ist und kann (Schlüssel,
    /// Familie, Medienarten, Hauptsuche, Besonderheiten); die Schalter eines Laufs kommen beim Bauen der
    /// Registry dazu.
    /// <para>
    /// Der Ablauf liest NUR noch hier: Reihenfolge, Aus-Gating, off-state, Herkunftsname und die
    /// Eigenheiten einer Quelle stehen damit an einem Ort statt als <c>case</c>-Zweig in zwei Dutzend
    /// Dateien.
    /// </para>
    /// </summary>
    public static IReadOnlyList<SourceCapabilities> Seats { get; } =
        // F-M833 (Betreiberansage 30.11.2026: „Standardmäßig subsource bitte auf pos 3 in der
        // Reihenfolge einsortieren."): subsource.net steht auf dem dritten Sitz, hinter SubDL und
        // tvsubtitles, vor moviesubtitles und opensubtitles. Die Zeile hier ist die Reihenfolge —
        // Karten, Register und der Rückfall der Abfrage lesen sie (F-M767/F-M768).
        // F-M836 (Betreiberansage 30.11.2026: „Ss ist no.1. subdl ist no. 2. Tvst ist no. 3. Mst ist no.4.
        // os ist no. 5"): die Standardreihenfolge ist neu gesetzt — die fuenfte Quelle fuehrt.
        // F-M933 (Betreiberansage 09.12.2026: „oder: right above tvst"): subf2m.co steht direkt UEBER
        // tvsubtitles.net, also auf Platz 3 — subsource.net, SubDL.com, subf2m.co, tvsubtitles.net,
        // moviesubtitles.org, opensubtitles.com.
        new[] { SubsourceEngine.Seat, SubdlEngine.Seat, Subf2mEngine.Seat, TvstEngine.Seat, MsubEngine.Seat, OsEngine.Seat };

    /// <summary>F-M768: der Sitz einer Quelle, oder null für einen Namen, diesen Build nicht kennt.</summary>
    /// <param name="key">Der Quellenschlüssel.</param>
    /// <returns>Der Sitz, oder null.</returns>
    public static SourceCapabilities? Seat(string? key) =>
        string.IsNullOrWhiteSpace(key)
            ? null
            : Seats.FirstOrDefault(s => string.Equals(s.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// F-M768: der Sitz der HAUPTSUCHE — die Quelle, deren Abfrage die Id-Prüfung, den Backfill, den
    /// HI-Pool und die Kontingent-Pfade fährt. Genau eine Quelle meldet die Fähigkeit.
    /// </summary>
    /// <returns>Der Sitz der Hauptsuche, oder null wenn keine Quelle sie führt.</returns>
    public static SourceCapabilities? MainSearchSeat => Seats.FirstOrDefault(s => s.IsMainSearch);

    /// <summary>
    /// F-M768: ist die DOWNLOAD-Richtung der Hauptsuche an? Die Frage stand als
    /// <c>config.IsDownloadEnabled(SubtitleProvider.Subdl)</c> im Ablauf; jetzt wählt die Fähigkeit
    /// (<see cref="SourceCapabilities.IsMainSearch"/>) die Quelle, und ihr Schalter antwortet.
    /// </summary>
    /// <param name="config">Die Konfiguration, oder null.</param>
    /// <returns>Wahr, wenn die Hauptsuche herunterladen darf.</returns>
    public static bool MainSearchDownloadOn(PluginConfiguration? config)
        => SourceSwitches.DownloadOn(MainSearchSeat?.Key ?? string.Empty, config);

    /// <summary>F-M768: ist die UPLOAD-Richtung der Hauptsuche an?</summary>
    /// <param name="config">Die Konfiguration, oder null.</param>
    /// <returns>Wahr, wenn die Hauptsuche hochladen darf.</returns>
    public static bool MainSearchUploadOn(PluginConfiguration? config)
        => SourceSwitches.UploadOn(MainSearchSeat?.Key ?? string.Empty, config);

    /// <summary>
    /// F-M768: läuft die Serien-Adresse der Familie in dieser Richtung? Die Kontingent-Sonde und das
    /// Einreihen fragten bisher genau diese eine Adresse (<c>IsDownloadEnabled(SubtitleProvider.TvSubtitles)</c>);
    /// die Antwort bleibt dieselbe, die Quelle wird nur über ihre Fähigkeiten gewählt.
    /// </summary>
    /// <param name="config">Die Konfiguration, oder null.</param>
    /// <returns>Wahr, wenn die Serien-Adresse der Familie herunterladen darf.</returns>
    public static bool FamilySeriesDownloadOn(PluginConfiguration? config)
        => Seats.Any(seat => seat.Family.Length > 0
            && seat.ServesSeries
            && SourceSwitches.DownloadOn(seat.Key, config));

    private SourceRegistry(
        IReadOnlyList<ISourceEngine> engines,
        IReadOnlyList<ISourceMaintenance> maintenance,
        IReadOnlyList<ISourceStatus> status)
    {
        _engines = engines;
        _maintenance = maintenance;
        _status = status;
    }

    /// <summary>Gets die Engines in der Reihenfolge, in der gefragt wird.</summary>
    public IReadOnlyList<ISourceEngine> Engines => _engines;

    /// <summary>
    /// F-M729: die Quellen, die ihre Konto-Pflege anbieten (Einsendungen auflisten, zurückziehen) — ein
    /// ZWEITER, optionaler Vertrag neben den vier Aufträgen. Wer ihn nicht implementiert, fehlt hier
    /// einfach; der Ablauf fragt keine Quelle nach ihrem Namen.
    /// </summary>
    public IReadOnlyList<ISourceMaintenance> Maintenance => _maintenance;

    /// <summary>
    /// F-M730: die Selbstauskunft jeder Quelle — der DRITTE, schmale Vertrag. Jede Quelle kann ihn
    /// erfüllen (auch eine ohne Konto), und die Statusseite malt nur noch, was hier zurückkommt.
    /// </summary>
    public IReadOnlyList<ISourceStatus> Status => _status;

    /// <summary>Gets die Schlüssel der Engines, in derselben Reihenfolge.</summary>
    public IReadOnlyList<string> Keys
        => _engines.Select(e => e.Capabilities.Key).ToList();

    /// <summary>
    /// F-M682: baut die Engines dieser Fassung aus der Konfiguration.
    /// <para>
    /// Der SubDL-Client kommt vom Plugin und trägt seinen Zugang bereits; fehlt er, wird einer über den
    /// gereichten HttpClient gebaut. tvst und die Film-Adresse ebenso — der gereichte Client, wenn es
    /// ihn gibt, sonst einer über denselben HttpClient und denselben Archiv-Cache.
    /// </para>
    /// </summary>
    /// <param name="context">Was das Plugin der Engine reicht.</param>
    /// <param name="config">Die Einstellungen dieses Laufs (Schalter des Betreibers).</param>
    /// <returns>Die Registrierung.</returns>
    public static SourceRegistry Build(SourceEngineContext context, PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(config);

        // F-M683: die Übernahme läuft EINMAL (Marke in `sources/`), danach lesen die Engines aus ihren
        // eigenen Dateien. Sie steht hier, weil hier ohnehin jede Quelle genau einmal gebaut wird —
        // ein zweiter Ort, an dem jemand daran denken müsste, wäre ein Ort, an dem es vergessen wird.
        SourceSettingsSeed.Ensure(context.DataFolder, config);

        // F-M691: die Richtungsschalter nachtragen, wo sie noch in der Plugin-Konfiguration stehen.
        // Eine eigene Marke, damit der Nachtrag auch auf einer Instanz ankommt, deren Übernahme
        // (F-M683) längst gelaufen ist.
        var richtungen = SourceSettingsSeed.EnsureDirectionSwitches(context.DataFolder, config);
        _ = SourceSettingsSeed.EnsureSubdlSwitches(context.DataFolder, config);   // F-M711
        if (richtungen.Count > 0)
        {
            context.Logger?.LogInformation(
                "[Sub Scribe] the upload/download switch of {Count} source(s) now lives in their own file "
                + "(F-M691): {Keys}",
                richtungen.Count,
                string.Join(", ", richtungen));
        }

        // F-M694: das Kontopasswort nachtragen (Alt-Wert aus der Plugin-Konfiguration), eigene Marke.
        var zugang = SourceSettingsSeed.EnsureCredentials(context.DataFolder, config);
        if (zugang.Count > 0)
        {
            context.Logger?.LogInformation(
                "[Sub Scribe] the account password of {Count} source(s) now lives in their own file "
                + "(F-M694): {Keys}",
                zugang.Count,
                string.Join(", ", zugang));
        }

        // F-M693: derselbe Nachtrag für Packs und Meldung, eigene Marke.
        var faehigkeiten = SourceSettingsSeed.EnsureCapabilitySwitches(context.DataFolder, config);
        if (faehigkeiten.Count > 0)
        {
            context.Logger?.LogInformation(
                "[Sub Scribe] the packs and report switch of {Count} source(s) now lives in their own file "
                + "(F-M693): {Keys}",
                faehigkeiten.Count,
                string.Join(", ", faehigkeiten));
        }

        // F-M654: SubDL steht immer im Pack-Slot — der Schalter dieser Quelle entscheidet eine Etage
        // höher, ob der Lauf überhaupt packt, nicht diese Liste. Das ist der Stand vor F-M682 und bleibt
        // er: die Umstellung ändert die Antwort, nicht den Umfang.
        // F-M683/F-M729: die Datei dieser Quelle wird EINMAL gelesen und von beiden Vertraegen benutzt —
        // die vier Auftraege und die Konto-Pflege sehen damit dieselben Zugangsdaten.
        var subdlSettings = Settings(context, SubdlEngine.SourceKey, SubdlEngine.Declared);
        var subdlClient = context.Subdl ?? new Api.ScribeApiClient(context.Http);

        var subdl = new SubdlEngine(subdlClient, context, seasonPacks: true, subdlSettings);

        // F-M495: die zweite Quelle hängt an IHREM Upload-Schalter — die Frage wird hier aus der
        // Konfiguration beantwortet, nicht im Ablauf am Namen.
        var tvst = new TvstEngine(
            context.Tvst,
            context,
            seasonPacks: config.IsUploadEnabled(SubtitleProvider.TvSubtitles),
            Settings(context, TvstEngine.SourceKey, TvstEngine.Declared));

        var msub = new MsubEngine(
            context.Msub, context, Settings(context, MsubEngine.SourceKey, MsubEngine.Declared));

        // Die vierte Quelle: sie liest ihren Zugang (Verbraucher-Schlüssel, Konto, Passwort) aus ihrer
        // eigenen Datei und bekommt den HttpClient des Laufs gereicht — sie baut weder Client noch
        // Verbindung selbst. Sie kennt keinen Upload-Schalter des Betreibers in der Plugin-Konfiguration;
        // ihr Schalter steht wie bei den anderen in ihrer eigenen Datei.
        var os = new OsEngine(context, Settings(context, OsEngine.SourceKey, OsEngine.Declared));

        // Die fünfte Quelle: sie liest ihren Schlüssel aus ihrer eigenen Datei und bekommt den HttpClient
        // des Laufs gereicht. Sie kennt keinen Upload-Schalter, weil sie keinen Upload-Weg hat.
        var subsource = new SubsourceEngine(
            context, Settings(context, SubsourceEngine.SourceKey, SubsourceEngine.Declared));

        // subf2m.co: kein Zugang, keine Schnittstelle — sie liest HTML. Sie hat wie subsource.net
        // keinen Upload-Weg; ihr Download-Schalter und ihre Pack-Schalter stehen in ihrer eigenen Datei.
        var subf2m = new Subf2mEngine(
            null,
            context,
            seasonPacks: config.IsUploadEnabled(SubtitleProvider.Subf2m),
            Settings(context, Subf2mEngine.SourceKey, Subf2mEngine.Declared));

        // F-M684: jede Engine geht EINMAL durch die sprechende Hülle — eine Debug-Zeile je Auftrag, eine
        // sichtbare Zeile je Fehlerfall, ein Zähler je Quelle. Die Hülle gibt Fähigkeiten und Felder
        // unverändert weiter; der Ablauf merkt nichts davon.
        // F-M769: und danach EINMAL durch die Schalter-Hülle — sie verrechnet die Richtungsschalter
        // dieses Laufs (eigene Datei, dann Alt-Wert) und die Frage „liegt vor, was diese Quelle braucht"
        // in die Fähigkeiten. Der Ablauf liest danach `Capabilities.DownloadEnabled`, nicht die
        // Konfiguration.
        // F-M994: die Zielsprachen des Laufs. Die Huelle fragt sie EINMAL bei der Quelle und siebt
        // danach fuer jede Anfrage das heraus, was bestellt ist — so trifft eine Frage mit weniger
        // Sprachen die Antwort der breiteren Frage.
        var ziele = (config.DownloadLanguages ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var gehoert = new ISourceEngine[]
        {
            // F-M833: die Reihenfolge, in der gefragt wird, ist die Sitzreihe — subsource.net steht auf
            // dem dritten Platz. Diese Liste ist die zweite Trägerin derselben Aussage: die SITZE sagen,
            // was eine Quelle ist, hier steht, in welcher Folge die Engines gebaut werden. Der Prüflauf
            // vergleicht beide Listen, damit sie nicht auseinanderlaufen (T476).
            Seal(new CachedSearchEngine(new AuditedSourceEngine(subsource, context.Logger, config.LogMode), context.Logger, ziele), config),
            Seal(new CachedSearchEngine(new AuditedSourceEngine(subdl, context.Logger, config.LogMode), context.Logger, ziele), config),
            Seal(new CachedSearchEngine(new AuditedSourceEngine(subf2m, context.Logger, config.LogMode), context.Logger, ziele), config),
            Seal(new CachedSearchEngine(new AuditedSourceEngine(tvst, context.Logger, config.LogMode), context.Logger, ziele), config),
            Seal(new CachedSearchEngine(new AuditedSourceEngine(msub, context.Logger, config.LogMode), context.Logger, ziele), config),
            Seal(new CachedSearchEngine(new AuditedSourceEngine(os, context.Logger, config.LogMode), context.Logger, ziele), config),
        };

        // F-M729: die Konto-Pflege steht neben den vier Auftraegen. Heute kann sie nur SubDL —
        // tvsubtitles fuehrt keine Einsendungsliste, moviesubtitles hat keinen Upload.
        var pflege = new ISourceMaintenance[]
        {
            new Subdl.SubdlMaintenance(context, subdlSettings),
        };

        return new SourceRegistry(gehoert, pflege, StatusEngines(context, subdlSettings));
    }

    /// <summary>
    /// F-M729: baut NUR die Konto-Pflege — für Aufrufer, die keinen Lauf fahren und deshalb weder die
    /// Suchclients der Quellen noch die vier Aufträge brauchen (der Upload-Nachlauf). Die Grenzregeln
    /// gelten unverändert: der HttpClient wird gereicht, nicht angelegt.
    /// </summary>
    /// <param name="context">Was das Plugin reicht (HttpClient, Logger, Zeitgeber).</param>
    /// <param name="config">Die Einstellungen (wird heute nicht gelesen, bleibt in der Signatur für den Ruf).</param>
    /// <returns>Die Registrierung mit leerer Auftragsliste.</returns>
    public static SourceRegistry BuildMaintenance(SourceEngineContext context, PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(context);

        var subdlSettings = Settings(context, SubdlEngine.SourceKey, SubdlEngine.Declared);
        var pflege = new ISourceMaintenance[]
        {
            new Subdl.SubdlMaintenance(context, subdlSettings),
        };

        _ = config;
        return new SourceRegistry(Array.Empty<ISourceEngine>(), pflege, StatusEngines(context, subdlSettings));
    }

    /// <summary>
    /// F-M733: das Kontingent, LIVE — die Antwort des Laufs. Sie ist die der ERSTEN Quelle in
    /// Registry-Reihenfolge, die ein Kontingent führt (<c>CanQuota</c>), und das ist SubDL.
    /// <para>
    /// WARUM DIE ERSTE UND NICHT IRGENDEINE. Seit die vierte Quelle da ist, führen ZWEI Quellen ein
    /// Kontingent, und beide Zahlen bedeuten etwas anderes: SubDL zählt Anfragen und Abrufe JE STUNDE
    /// (der Takt des Laufs, <c>UploadsPerHour</c>, hängt an diesen Zählern), opensubtitles.com zählt
    /// ABRUFE JE TAG (20 frei, VIP 1000). Eine Antwort, die mal die eine und mal die andere Zahl
    /// trägt, wäre nicht vergleichbar — und der Lauf, der sie liest, bremste sich mit einem
    /// Tagesbudget. Deshalb bleibt die eine Antwort des Laufs die von SubDL: dieselbe Quelle, dieselbe
    /// Zahl, dasselbe Verhalten wie vor der vierten Quelle. Wer das Kontingent EINER Quelle braucht,
    /// fragt sie über ihren Schlüssel (<see cref="QuotaAsync(string?, bool, CancellationToken)"/>).
    /// </para>
    /// </summary>
    /// <param name="forDownload">True für den Download-Zähler, false für Suche/Upload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Der Ausgang samt Zahlen, wenn die Quelle welche nennt.</returns>
    public Task<SourceQuotaAnswer> QuotaAsync(bool forDownload, CancellationToken ct)
        => QuotaAsync(null, forDownload, ct);

    /// <summary>
    /// F-M733: das Kontingent EINER Quelle, über ihren Schlüssel (<c>subdl</c>, <c>os</c>, …) — die
    /// eindeutige Antwort, seit zwei Quellen ein Kontingent führen. Ohne Schlüssel antwortet die erste
    /// Quelle der Registry, die eines führt (siehe <see cref="QuotaAsync(bool, CancellationToken)"/>).
    /// </summary>
    /// <param name="key">Der Quellenschlüssel, oder null für die Vorgabe des Laufs.</param>
    /// <param name="forDownload">True für den Download-Zähler, false für Suche/Upload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Der Ausgang samt Zahlen, wenn die Quelle welche nennt.</returns>
    public async Task<SourceQuotaAnswer> QuotaAsync(string? key, bool forDownload, CancellationToken ct)
    {
        foreach (var engine in _engines)
        {
            if (!engine.Capabilities.CanQuota)
            {
                continue;
            }

            if (key is { Length: > 0 }
                && !string.Equals(engine.Capabilities.Key, key, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var status in _status)
            {
                if (string.Equals(status.Key, engine.Capabilities.Key, StringComparison.Ordinal))
                {
                    return await status.QuotaAsync(forDownload, ct).ConfigureAwait(false);
                }
            }
        }

        return new SourceQuotaAnswer(
            SourceQuotaState.Unreadable,
            Reason: key is { Length: > 0 } ? "this source offers no quota" : "no source offers a quota");
    }

    /// <summary>
    /// F-M730: baut NUR die Selbstauskunft — für die Statusseite, die keinen Lauf fährt.
    /// </summary>
    /// <param name="context">Was das Plugin reicht (HttpClient, Logger, Zeitgeber).</param>
    /// <param name="config">Die Plugin-Einstellungen (heute nicht gelesen: der Zugang steht in den Quelldateien).</param>
    /// <returns>Die Registrierung mit leerer Auftragsliste.</returns>
    public static SourceRegistry BuildStatus(SourceEngineContext context, PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(context);

        var subdlSettings = Settings(context, SubdlEngine.SourceKey, SubdlEngine.Declared);
        _ = config;
        return new SourceRegistry(
            Array.Empty<ISourceEngine>(),
            Array.Empty<ISourceMaintenance>(),
            StatusEngines(context, subdlSettings));
    }

    /// <summary>
    /// F-M730: die Selbstauskunft aller drei Quellen. SubDL weiß am meisten (Konto und Kontingent), die
    /// beiden anderen beantworten nur die Frage nach der Erreichbarkeit — die einzige, die sie selbst
    /// beantworten können.
    /// </summary>
    /// <param name="context">Was das Plugin reicht.</param>
    /// <param name="subdlSettings">Die gelesenen Einstellungen von SubDL.</param>
    /// <returns>Die Liste in Anzeigereihenfolge.</returns>
    private static ISourceStatus[] StatusEngines(SourceEngineContext context, SourceSettings subdlSettings) =>
        new ISourceStatus[]
        {
            new Subdl.SubdlStatus(context, subdlSettings),
            // F-M1063: tvsubtitles.net braucht gemessen 11,9 s bis zur Startseite — mit den 20 s der
            // anderen Ampeln ist das zu knapp, also bekommt genau diese Ampel ihr eigenes Limit.
            new ReachabilityStatus(
                Tvst.TvstEngine.SourceKey, "tvst", "tvst (tvsubtitles.net)", Api.TvSubtitlesClient.BaseUrl, context,
                zeitlimit: TimeSpan.FromSeconds(40)),
            // F-M871: mst fuehrt nur Filme — die Zeile nennt deshalb, was die Quelle zuletzt geantwortet hat
            // („films only", ein Fehler der Seite, oder nichts).
            new ReachabilityStatus(
                Msub.MsubEngine.SourceKey,
                "mst",
                "mst (moviesubtitles.org)",
                Api.MovieSubtitlesClient.BaseUrl,
                context,
                zusatz: () => Msub.MsubEngine.LetzteAntwort,
                zeitlimit: TimeSpan.FromSeconds(25)),
            // Die vierte Quelle führt als einzige ein KONTO und kann ihr Kontingent selbst nennen; sie
            // liest ihren Zugang aus derselben Datei wie ihre vier Aufträge (F-M683), deshalb wird die
            // Datei hier ein zweites Mal gelesen und nicht durchgereicht.
            new Os.OsStatus(context, Settings(context, Os.OsEngine.SourceKey, Os.OsEngine.Declared)),

            // Die fünfte Quelle antwortet mit EINEM Licht: sie führt kein Konto, dessen Kontingent sie
            // nennen könnte (die Schnittstelle hat keinen Konto-Endpunkt) — sie prüft ihren Schlüssel.
            new Subsource.SubsourceStatus(
                context, Settings(context, Subsource.SubsourceEngine.SourceKey, Subsource.SubsourceEngine.Declared)),

            // Die sechste Quelle: kein Konto, kein Schlüssel — eine Ampel, die die Seite anklopft.
            new ReachabilityStatus(
                Subf2m.Subf2mEngine.SourceKey,
                "subf2m",
                "subf2m (subf2m.co)",
                Subf2m.Subf2mClient.BaseUrl,
                context,
                zeitlimit: TimeSpan.FromSeconds(25)),
        };

    /// <summary>
    /// F-M683: die Einstellungen EINER Quelle aus ihrer eigenen Datei. Kein Zwischenspeicher: die Datei
    /// ist klein, sie wird je Lauf einmal gelesen, und ein Zwischenspeicher wäre die Stelle, an der eine
    /// gerade gespeicherte Änderung erst beim nächsten Neustart ankäme.
    /// </summary>
    /// <param name="context">Der Kontext des Laufs (trägt den Datenordner).</param>
    /// <param name="key">Der Quellenschlüssel.</param>
    /// <param name="schema">Die Erklärung dieser Quelle.</param>
    /// <returns>Die Einstellungen; ohne Datenordner die Vorgaben.</returns>
    public static SourceSettings Settings(SourceEngineContext context, string key, IReadOnlyList<SourceField> schema)
        => SourceSettingsFile.Load(context.DataFolder, key, schema, context.Logger);

    /// <summary>
    /// F-M769: legt die Schalter DIESES Laufs in die Fähigkeiten der Engine. Damit beantwortet die
    /// Registry jede Schalterfrage mit demselben Objekt, das der Ablauf ohnehin in der Hand hat.
    /// </summary>
    /// <param name="inner">Die Engine (bereits hinter ihrer sprechenden Hülle).</param>
    /// <param name="config">Die Einstellungen dieses Laufs.</param>
    /// <returns>Die Engine mit verrechneten Schaltern.</returns>
    private static ISourceEngine Seal(ISourceEngine inner, PluginConfiguration config)
        => new SwitchedEngine(inner, config);

    // F-M993: die Antwort-Ablage sitzt INNEN (CachedSearchEngine um die Engine), der Schalter AUSSEN
    // (SwitchedEngine). So fragt der Ablauf wie bisher `SearchAsync` — und bekommt entweder die
    // abgelegte Antwort oder die der Quelle.

    /// <summary>
    /// F-M769: die Hülle, die den Richtungsschalter der Quelle (eigene Datei, dann Alt-Wert) und ihre
    /// Einsatzbereitschaft in die Fähigkeiten schreibt. Alles andere reicht sie unverändert durch.
    /// </summary>
    private sealed class SwitchedEngine : ISourceEngine
    {
        private readonly ISourceEngine _inner;

        public SwitchedEngine(ISourceEngine inner, PluginConfiguration config)
        {
            ArgumentNullException.ThrowIfNull(inner);
            ArgumentNullException.ThrowIfNull(config);
            _inner = inner;

            SourceCapabilities caps = inner.Capabilities;

            // F-M945 (Betreiber-Anweisung 09.12.2026: „Auch f2m Und mst brauchen keins"): „bereit" fragt
            // nach dem, was DIESE Quelle braucht — nicht danach, ob es für sie ein Konto gibt. Die Regel
            // steht in SourceSwitches seit F-M768: nur die Hauptsuche verlangt ihren Schlüssel, jede
            // andere liest öffentlich oder führt ihren Zugang in ihrer eigenen Datei. Über
            // `IsConfiguredForDownload(provider)` galten alle Quellen ohne Konto-Eintrag als „nicht
            // bereit" — gemessen am 09.12.2026 brauchten tvsubtitles, subf2m und moviesubtitles keines.
            Capabilities = caps with
            {
                DownloadEnabled = SourceSwitches.DownloadOn(caps.Key, config),
                UploadEnabled = SourceSwitches.UploadOn(caps.Key, config),
                ReadyForDownload = SourceSwitches.ReadyForDownload(caps.Key, config),
                ReadyForUpload = SourceSwitches.ReadyForUpload(caps.Key, config),
            };
        }

        public SourceCapabilities Capabilities { get; }

        /// <summary>Gets die Engine HINTER dieser Hülle — für Prüfungen, nicht für den Ablauf.</summary>
        public ISourceEngine Inner => _inner;

        public IReadOnlyList<SourceField> Fields => _inner.Fields;

        public Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
            => _inner.SearchAsync(request, ct);

        public Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
            => _inner.FetchAsync(request, ct);

        public Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
            => _inner.SendAsync(request, ct);

        public Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
            => _inner.ReportAsync(request, ct);
    }

    /// <summary>
    /// F-M769: die Fähigkeiten EINER Quelle, wie sie in DIESEM Lauf gelten (mit Schaltern) — oder null.
    /// </summary>
    /// <param name="key">Der Quellenschlüssel.</param>
    /// <returns>Die Fähigkeiten, oder null wenn diese Fassung die Quelle nicht baut.</returns>
    public SourceCapabilities? Capabilities(string? key)
        => ByKey(key)?.Capabilities;

    /// <summary>F-M769: ist der Download-Schalter dieser Quelle in DIESEM Lauf an?</summary>
    /// <param name="key">Der Quellenschlüssel.</param>
    /// <returns>Wahr, wenn sie herunterladen darf.</returns>
    public bool DownloadOn(string? key) => Capabilities(key)?.DownloadEnabled ?? false;

    /// <summary>F-M769: ist der Upload-Schalter dieser Quelle in DIESEM Lauf an?</summary>
    /// <param name="key">Der Quellenschlüssel.</param>
    /// <returns>Wahr, wenn sie hochladen darf.</returns>
    public bool UploadOn(string? key) => Capabilities(key)?.UploadEnabled ?? false;

    /// <summary>F-M769: die Engine der HAUPTSUCHE (Fähigkeit <see cref="SourceCapabilities.IsMainSearch"/>), oder null.</summary>
    public ISourceEngine? MainSearch => _engines.FirstOrDefault(e => e.Capabilities.IsMainSearch);

    /// <summary>
    /// F-M684: die Engine HINTER der Hülle, nach ihrem Typ — für Prüfungen und für Aufrufer, die die
    /// Eigenheiten einer Quelle brauchen. Der Ablauf benutzt sie nicht; er kennt nur den Kontrakt.
    /// </summary>
    /// <typeparam name="T">Der Typ der Engine.</typeparam>
    /// <returns>Die Engine, oder null wenn diese Fassung sie nicht baut.</returns>
    public T? Engine<T>()
        where T : class, ISourceEngine
        => _engines
            .Select(e => e switch
            {
                SwitchedEngine s => s.Inner,
                _ => e,
            })
            // F-M993: die Antwort-Ablage ist eine weitere Huelle — ohne diesen Schritt saehe
            // Engine<T>() durch sie hindurch ins Leere (gemessen am 12.12.2026: NullReferenceException
            // im sources-Lauf bei der ersten Zeile, die eine konkrete Engine erwartet).
            .Select(e => e is CachedSearchEngine cache ? cache.Inner : e)
            .Select(e => e is AuditedSourceEngine huelle ? huelle.Inner : e)
            .OfType<T>()
            .FirstOrDefault();

    /// <summary>F-M682: schlägt eine Engine nach.</summary>
    /// <param name="key">Der Quellenschlüssel.</param>
    /// <returns>Die Engine, oder null wenn die Quelle nicht angebunden ist.</returns>
    public ISourceEngine? ByKey(string? key)
        => string.IsNullOrWhiteSpace(key)
            ? null
            : _engines.FirstOrDefault(e => string.Equals(e.Capabilities.Key, key, StringComparison.Ordinal));

    /// F-M682: die Engines, die eine Fähigkeit melden — in Frage-Reihenfolge. Der Ablauf arbeitet diese
    /// Liste ab, statt je Quelle einen Zweig zu haben.
    /// </summary>
    /// <param name="capability">Die gefragte Fähigkeit.</param>
    /// <returns>Die Engines, die sie melden.</returns>
    public IReadOnlyList<ISourceEngine> With(Func<SourceCapabilities, bool> capability)
        => _engines.Where(e => capability(e.Capabilities)).ToList();

    /// <summary>
    /// F-M682: die Quellen, die in DIESEM Lauf in den Pack-Slot gehören — die Fähigkeit „Staffelpack"
    /// aus der Registry, nicht zwei fest verdrahtete Namen im Ablauf.
    /// <para>
    /// Die Antwort ist dieselbe wie vor der Umstellung: mit eingeschaltetem tvst-Upload-Schalter
    /// <c>subdl, tvsubtitles</c>, sonst <c>subdl</c> allein (F-M680 verlangt dieselbe Antwort für jeden
    /// Lauf, in dem überhaupt gepackt wird). Die Reihenfolge ist die Reihenfolge der Engines.
    /// </para>
    /// </summary>
    /// <returns>Die Schlüssel der Quellen des Slots, in Frage-Reihenfolge.</returns>
    public IReadOnlyList<string> PackSlot()
        => _engines.Where(e => e.Capabilities.CanSeasonPacks)
            .Select(e => e.Capabilities.Key)
            .ToList();

    /// <summary>
    /// F-M682: die Quellen, die Behälter annehmen KÖNNTEN, in diesem Lauf aber nicht im Slot stehen —
    /// weil ihr Schalter aus ist. Der Ablauf nennt damit den Grund, ohne einen Quellennamen zu kennen
    /// (vorher stand hier ein Vergleich auf <c>tvsubtitles</c>).
    /// </summary>
    /// <returns>Die Schlüssel der Quellen, die der Schalter aus dem Slot hält.</returns>
    public IReadOnlyList<string> PackSlotExcluded()
        => _engines.Where(e => e.Capabilities.CanOfferSeasonPacks && !e.Capabilities.CanSeasonPacks)
            .Select(e => e.Capabilities.Key)
            .ToList();
}
