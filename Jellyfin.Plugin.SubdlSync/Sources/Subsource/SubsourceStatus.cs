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
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Subsource;

/// <summary>
/// F-M730: die Selbstauskunft dieser Quelle — EIN Licht, weil sie ein Konto nur über ihren Schlüssel
/// führt und ihr Kontingent NICHT nennt (die Schnittstelle hat keinen Konto-Endpunkt; gemessen
/// 30.11.2026: <c>/user</c>, <c>/account</c> und <c>/me</c> antworten 404).
/// <para>
/// DIE FRAGE IST EINE ANFRAGE: <c>GET /subtitles/recent?limit=1</c> mit dem Schlüssel (gemessen: 200 mit
/// gültigem, 401 mit falschem). Sie wird bei JEDEM Aufruf gestellt und NICHTS wird gemerkt (F-M828) —
/// ein gemerktes „grün" wäre eine Auskunft über gestern.
/// </para>
/// <para>
/// OHNE SCHLÜSSEL ist die Ampel GELB und nicht rot: die Adresse ist erreichbar, nur eingerichtet ist
/// nichts — und der Satz sagt genau das („No key").
/// </para>
/// </summary>
public sealed class SubsourceStatus : ISourceStatus
{
    /// <summary>Der Satz, der auf der Karte steht, wenn kein Schlüssel hinterlegt ist.</summary>
    public const string NoKeyMessage = "No key";

    /// <summary>Woran die Statusseite die Kachel hängt — derselbe Wert wie der Quellenschlüssel.</summary>
    private const string LightKey = SubsourceEngine.SourceKey;

    /// <summary>Die Beschriftung der Kachel.</summary>
    private const string LightLabel = "subsource.net API";

    private readonly SourceEngineContext _context;
    private readonly SourceSettings _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="SubsourceStatus"/> class.
    /// </summary>
    /// <param name="context">Was das Plugin reicht (HttpClient, Logger, Zeitgeber).</param>
    /// <param name="settings">Die Einstellungen dieser Quelle (der Schlüssel).</param>
    public SubsourceStatus(SourceEngineContext context, SourceSettings? settings = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _settings = settings ?? SourceSettings.Empty(SubsourceEngine.SourceKey, SubsourceEngine.Declared);
    }

    /// <inheritdoc />
    public string Key => SubsourceEngine.SourceKey;

    /// <inheritdoc />
    public string Name => LightLabel;

    /// <inheritdoc />
    public async Task<SourceStatusAnswer> StatusAsync(CancellationToken ct)
    {
        var uhr = Stopwatch.StartNew();
        SourceStatusLight licht;

        string schluessel = _settings.Secret(SubsourceEngine.FieldApiKey);
        if (schluessel.Length == 0)
        {
            licht = new SourceStatusLight(LightKey, LightLabel, SourceHealth.Warn,
                Configured: false, Message: NoKeyMessage);
        }
        else
        {
            int status;
            try
            {
                SubsourceClient client = Client(schluessel);
                status = await client.ProbeAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _context.Logger?.LogDebug("[Sub Scribe-Q] {Source} status: {Msg}", Key, ex.Message);
                status = 0;
            }

            licht = new SourceStatusLight(
                LightKey,
                LightLabel,
                status is >= 200 and < 300 ? SourceHealth.Good : SourceHealth.Bad,
                Configured: true,
                Message: status is >= 200 and < 300
                    ? "reachable"
                    : status == 401
                        ? "sign in failed (HTTP 401)"
                        : status == 0
                            ? "not reachable"
                            : "HTTP " + status.ToString(CultureInfo.InvariantCulture));
        }

        uhr.Stop();
        return new SourceStatusAnswer(
            Key,
            new List<SourceStatusLight> { licht },
            LatencyMs: uhr.ElapsedMilliseconds);
    }

    /// <inheritdoc />
    public async Task<SourceQuotaAnswer> QuotaAsync(bool forDownload, CancellationToken ct)
    {
        var antwort = await QuotaCoreAsync(forDownload, ct).ConfigureAwait(false);

        // F-M902 (Betreiberanweisung 04.12.2026: „Ja loggen" — auf die Frage, ob die Stunden-Zahlen bei
        // jeder Kontingent-Lesung ins Log sollen): die Anzeige zeigte „4 von 1.800" in der Stunde,
        // während der Lauf Minuten vorher genau dort in die Wand gelaufen war. Ohne Verlauf war nicht
        // zu sagen, welches Fenster wann mit welchen Zahlen geantwortet hat. Jetzt steht jede Lesung
        // im Log — Fenster, Urteil, Zahlen, Termin und der Grund (der die Stunde mitnennt).
        _context.Logger?.LogInformation(
            "[Sub Scribe] quota read: {Source} ({Direction}) — window {Window}, state {State}, {Remaining}/{Limit} left, next {Reset} UTC. {Reason}",
            Key,
            forDownload ? "downloads" : "search",
            string.IsNullOrEmpty(antwort.Window) ? "?" : antwort.Window,
            antwort.State,
            antwort.Remaining,
            antwort.Limit,
            antwort.ResetAtUtc is { } frist
                ? frist.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : "none",
            antwort.Reason ?? string.Empty);

        return antwort;
    }

    /// <summary>F-M902: die eigentliche Lesung — unverändert, nur nicht mehr der öffentliche Einstieg.</summary>
    private async Task<SourceQuotaAnswer> QuotaCoreAsync(bool forDownload, CancellationToken ct)
    {
        // F-M835 (Betreiberansage 30.11.2026): die Quelle nennt ihre Töpfe sehr wohl — in jeder Antwort
        // stehen x-ratelimit-remaining-hour und -day (gemessen: 1798/1800 und 6730/7200). Stunde oder Tag
        // auf 0 heißt: die Quelle pausiert für den Rest des Laufs, statt zu warten. Das Minutenfenster
        // zählt hier NICHT als erschöpft — es wird ausgesessen (plus 2 bis 5 Sekunden Jitter).
        // Die Zähler gelten global für alle Endpunkte (Betreiberregel), also ist die Richtung egal.
        _ = forDownload;
        string schluessel = _settings.Secret(SubsourceEngine.FieldApiKey);
        if (schluessel.Length == 0)
        {
            return new SourceQuotaAnswer(SourceQuotaState.Unreadable, Reason: "no API key stored");
        }

        SubsourceClient.SubsourceQuota topf = await Client(schluessel).CountersAsync(ct).ConfigureAwait(false);

        // F-M872 (Betreiberansage 01.12.2026: „Quota ist erschöpft wieso steht das da nicht 1800/1800"):
        // Die drei Töpfe stehen in JEDER Antwort dieses Clients — die Kopfzeilen werden in AttemptAsync
        // unabhängig vom Statuscode gelesen (gemessen an einer 429: remaining-hour 0, limit-hour 1800,
        // remaining-day 3592, limit-day 7200). Deshalb wird hier NICHT nach dem Statuscode gefiltert:
        // nur eine Antwort, die wirklich keinen Topf nennt, ist „nicht lesbar". Vorher warf der
        // Statusfilter die Zahlen weg, der Balken verschwand — und der Lauf erfuhr nie, dass die Stunde
        // leer ist, sondern fragte weiter und kassierte 429 um 429 (gemessen: 298 Titel mit „did not
        // answer", 0 gespeichert).
        if (topf.HourRemaining is null && topf.DayRemaining is null)
        {
            // Ohne lesbare Zahl keine Null, sondern eine Auskunft (F-M733) — und die Zeile bleibt
            // stehen (KeepsQuota), statt mit der Antwort zu verschwinden.
            return new SourceQuotaAnswer(
                SourceQuotaState.Unreadable,
                Reason: "no hour or day counter in this answer (HTTP "
                        + topf.Status.ToString(CultureInfo.InvariantCulture) + ")")
            {
                KeepsQuota = true,
                Plan = "Free",
                Window = forDownload ? "day" : "hour",
            };
        }

        DateTimeOffset? fristOffset = topf.ResetUtc is { } fristUtc ? new DateTimeOffset(fristUtc, TimeSpan.Zero) : null;

        // F-M839: der Balken braucht Zähler UND Grenze aus DEMSELBEN Topf. Die Quelle führt drei
        // (Minute 60, Stunde 1800, Tag 7200, gemessen 30.11.2026). Die Seite fragt je Quelle zwei
        // Richtungen, also bekommt jede ihren Topf: der Abruf den TAGES-Topf, die Suche den STUNDEN-Topf.
        // Vorher trug die Auskunft den Rest des einen und die Grenze des anderen Topfes — der Balken
        // rechnete daraus "used = Grenze - Rest" und zeigte auf prod -4.932 / 1.791.
        int? rest = forDownload ? topf.DayRemaining : topf.HourRemaining;
        int? grenze = forDownload ? topf.DayLimit : topf.HourLimit;
        int zahlRest = rest ?? 0;
        int zahlGrenze = grenze ?? 0;

        if (topf.HourRemaining is 0 && topf.DayRemaining is not 0)
        {
            // F-M835 galt bis zum 04.12.2026: „Subsource hourly quota exceeded: does not participate in
            // run, no recovery fire." Das TEILNAHME-Verbot bleibt (die Quelle fällt für diesen Lauf aus
            // der Kette), das FEUER-Verbot ist mit F-M898 gefallen. Die Quelle nennt für die Stunde
            // weiterhin keinen Termin (F-M840) — der Termin „nächste volle Stunde" ist unsere Setzung.
            // F-M872: die ZAHLEN gehören trotzdem dem Topf der angefragten Richtung (F-M839) — die Zeile
            // des Tages zeigt 3.608/7.200, die der Stunde 1.800/1.800. Das Urteil „Spent" gilt der
            // Quelle, nicht dem einzelnen Topf; es entscheidet den Lauf, nicht die Zahl am Balken.
            //
            // F-M898 (Betreiberanweisung 04.12.2026: „Und das laufen ins Stundenkontingent subsource kann
            // jetzt auch ins recovery fire delegiert werden. Plus 5 plus 15 Minuten jitter", und nach
            // dem Einbau: „Und pause ist verkehrt. Ich will ein Recovery fire, wie für das tageslimit
            // auch"): kein Sonderzustand mehr. Die leere Stunde meldet „Spent" und trägt einen Termin wie
            // das Tageslimit — die nächste volle Stunde; die Zugabe von 5..15 Minuten gibt der Planer
            // aus `SubsourceBackoff.QuotaJitterMinutes("subsource", "hour")` hinzu, genau wie beim Tag.
            return new SourceQuotaAnswer(
                // F-M898: dieselbe Auskunft wie beim TAGES-Budget — „Spent" und ein Feuer. Betreiber:
                // „Und pause ist verkehrt. Ich will ein Recovery fire, wie für das tageslimit auch."
                SourceQuotaState.Spent,
                Limit: (forDownload ? topf.DayLimit : topf.HourLimit) ?? 0,
                Remaining: (forDownload ? topf.DayRemaining : topf.HourRemaining) ?? 0,
                // F-M898 (Betreiberanweisung 04.12.2026: „Ins Stunden limit um 14:38 gelaufen -> recovery
                // um 16:05 bis 16:35… Pauschal nach dieser Politik, ohne auswerten der gemeldeten zeit beim
                // stunden quota"): der Anker ist die ÜBERNÄCHSTE volle Stunde — pauschal, ohne Blick auf
                // die gemeldete Zeit. Die Zugabe (5 fest + bis 30 Jitter) gibt der Planer aus
                // `QuotaJitterMinutes("subsource", "hour")` hinzu, genau wie beim Tag.
                ResetAtUtc: new DateTimeOffset(
                    Sources.Subsource.SubsourceBackoff.HourRecoveryAnchor(_context.Clock),
                    TimeSpan.Zero),
                Reason: "hour budget spent (0 of " + (topf.HourLimit?.ToString(CultureInfo.InvariantCulture) ?? "?")
                        + " left) — out for this run, one recovery fire after the full hour that follows")
            {
                KeepsQuota = true,
                Plan = "Free",
                Window = forDownload ? "day" : "hour",
            };
        }

        if (!forDownload && topf.HourRemaining is not 0)
        {
            // F-M875: die STUNDEN-Zeile urteilte bisher mit dem Tag. Ist nur der Tag leer, hat die
            // Stunde nichts verbrochen — sie zeigt ihre eigenen 1.800/1.800, ihr Zustand ist „Available"
            // und sie trägt KEIN Feuer (F-M835: das Stundenfenster stellt keines). Vorher stand dort
            // „Spent" samt einem aus der Mitternacht gewürfelten Termin — der Zähler auf null und ein
            // Feuer um vier Uhr, obwohl die Stunde voll war.
            return new SourceQuotaAnswer(
                SourceQuotaState.Available,
                Limit: topf.HourLimit ?? 0,
                Remaining: topf.HourRemaining ?? 0,
                ResetAtUtc: null,
                Reason: "hour " + (topf.HourRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?")
                        + " of " + (topf.HourLimit?.ToString(CultureInfo.InvariantCulture) ?? "?") + " left")
            {
                KeepsQuota = true,
                Plan = "Free",
                Window = "hour",
            };
        }

        if (topf.HourRemaining is 0 || topf.DayRemaining is 0)
        {
            return new SourceQuotaAnswer(
                SourceQuotaState.Spent,
                // F-M872: auch hier die Zahl des angefragten Topfes — ist nur der Tag leer, zeigt die
                // Stundenzeile ihren echten Rest (F-M839: Rest und Grenze aus demselben Topf).
                Limit: forDownload ? (topf.DayLimit ?? 0) : (topf.HourLimit ?? 0),
                Remaining: (forDownload ? topf.DayRemaining : topf.HourRemaining) ?? 0,
                // F-M875 (Betreiber-Korrektur 01.12.2026: „Aber ss resets later actually"): subsource
                // NENNT seinen Tages-Termin — er steht in `x-ratelimit-reset`. Gemessen 01.12.2026
                // 18:39 UTC bei Tag 0/7200: „2026-12-02T06:23:48Z", über 75 s unverändert, also das
                // TAGES-Fenster und nicht die Minute. Die Annahme aus F-M840 („die Quelle nennt keinen
                // Tages-Termin") war falsch. Reihenfolge wie bei os (F-M817): Selbstauskunft der Quelle,
                // dann UTC-Mitternacht als Notanker; die Zugabe von 30..300 min kommt nach der
                // Betreiberregel (F-M874) obendrauf und wird einmal je Installation gewürfelt (F-M875).
                // F-M879 (Betreiberanweisung 02.12.2026: „Balkendiagramm netto jeweils was für das limit
                // gemeldet wurde"): der Balken zeigt, was die Quelle SELBST meldet — ihren Termin aus
                // `x-ratelimit-reset`, und sonst keinen. Die gewürfelte Zugabe (30..300 min) gehört nicht
                // an den Balken, sondern an die eine Zeile „Recovery fire" (spätester der drei
                // Tagesfeuer, inklusive Jitter).
                ResetAtUtc: topf.ResetUtc is { } frist
                    ? new DateTimeOffset(frist, TimeSpan.Zero)
                    : null,
                Reason: "hour " + (topf.HourRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?")
                        + " of " + (topf.HourLimit?.ToString(CultureInfo.InvariantCulture) ?? "?")
                        + ", day " + (topf.DayRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?")
                        + " of " + (topf.DayLimit?.ToString(CultureInfo.InvariantCulture) ?? "?") + " left")
            {
                KeepsQuota = true,
                Plan = "Free",
                Window = forDownload ? "day" : "hour",
            };
        }

        return new SourceQuotaAnswer(
            SourceQuotaState.Available,
            Limit: zahlGrenze,
            Remaining: zahlRest,
            // F-M840: KEINE Frist. Die einzige, die die Quelle nennt (x-ratelimit-reset), gehört dem
            // Minutentopf — als „resets" an einer Tages- oder Stundenzahl war sie schlicht falsch.
            ResetAtUtc: null,
            Reason: (forDownload ? "day " : "hour ") + zahlRest.ToString(CultureInfo.InvariantCulture)
                    + " of " + zahlGrenze.ToString(CultureInfo.InvariantCulture) + " left"
                    + (forDownload
                        ? " · hour " + (topf.HourRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?") + " left"
                        : " · day " + (topf.DayRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?") + " left"))
        {
            KeepsQuota = true,
            Plan = "Free",
            Window = forDownload ? "day" : "hour",
        };
    }

    /// <summary>
    /// Der Client dieser Auskunft — mit dem gereichten HttpClient, dem Schlüssel aus der eigenen Datei
    /// und demselben Debug-Kanal wie die Engine (sonst schreibt die Sonde ins Leere, F-M816).
    /// </summary>
    /// <param name="apiKey">Der Schlüssel aus der eigenen Datei.</param>
    /// <returns>Der Client.</returns>
    private SubsourceClient Client(string apiKey)
    {
        var client = new SubsourceClient(_context.Http, _context.Clock, _context.Logger)
        {
            ApiKey = apiKey,
        };

        if (_context.Trace is not null)
        {
            client.DebugTrace += _context.Trace;
        }

        return client;
    }
}
