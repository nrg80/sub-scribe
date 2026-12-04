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
using System.Globalization;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Subsource;

/// <summary>
/// F-M830 — die Sonderlocke dieser einen Quelle: sie nennt ihre Grenze in jeder Antwort selbst
/// (<c>x-ratelimit-window</c> und <c>x-ratelimit-reset</c>), also lässt sie sich aussitzen statt
/// weggeworfen zu werden. Betreiber-Anweisung 30.11.2026: „per minute abwarten plus 0.1 bis 0.25
/// Sekunden, per hour abwarten plus 30 bis 90 Sekunden, daily abwarten plus 30..300 minuten" und
/// „Ist ne sonderlocke für subsource".
/// <para>
/// Je Fenster gilt: bis zum Reset warten, dann eine <b>frisch gewürfelte</b> Zugabe anhängen. Die
/// Zugabe wird nie gespeichert und bei jedem Ereignis neu gezogen (kryptografisch, wie das Feuer der
/// Sammelstelle) — sie ist der Puffer gegen die gemeinsame Uhr aller Nutzer, kein zweites Limit.
/// </para>
/// <para>
/// Kein Widerspruch zu F-M829: ein erschöpftes Abruf-Kontingent wirft diese Engine weiter aus der
/// Kette. Gewartet wird ausschließlich auf eine <i>Fenster-Grenze</i> der Schnittstelle.
/// </para>
/// </summary>
public static class SubsourceBackoff
{
    /// <summary>Fenster der Minute, in Sekunden (gemessen: <c>window: 60</c>).</summary>
    public const int MinuteWindowSeconds = 60;

    /// <summary>Fenster der Stunde, in Sekunden (Doku: 1.800 Anfragen je Stunde).</summary>
    public const int HourWindowSeconds = 3600;

    /// <summary>Fenster des Tages, in Sekunden (Doku: 7.200 Anfragen je Tag).</summary>
    public const int DayWindowSeconds = 86_400;

    /// <summary>
    /// Untere Zugabe im Minutenfenster (3 s). Betreiberansage 01.12.2026: „Minute quota exceeded: wait
    /// until reset plus 3 plus 5 seconds".
    /// </summary>
    public static readonly TimeSpan MinuteLow = TimeSpan.FromSeconds(3);

    /// <summary>Obere Zugabe im Minutenfenster (0,25 s).</summary>
    public static readonly TimeSpan MinuteHigh = TimeSpan.FromSeconds(5);

    /// <summary>
    /// F-M898 (Betreiberanweisung 04.12.2026: „Ins Stunden limit um 14:38 gelaufen -&gt; recovery um 16:05
    /// bis 16:35… Pauschal nach dieser Politik, ohne auswerten der gemeldeten zeit beim stunden quota"):
    /// untere Zugabe im Stundenfenster — die festen 5 Minuten, gerechnet ab der ÜBERNÄCHSTEN vollen Stunde.
    /// Das Minutenfenster wird weiter ausgesessen (3..5 s, F-M830).
    /// </summary>
    public static readonly TimeSpan HourLow = TimeSpan.FromMinutes(5);

    /// <summary>F-M898: obere Zugabe im Stundenfenster — 5 Minuten plus bis zu 30 Minuten Jitter = 35.</summary>
    public static readonly TimeSpan HourHigh = TimeSpan.FromMinutes(35);

    /// <summary>
    /// F-M880 (Betreiberanweisung 02.12.2026: „Jitter für ss bitte ausreichend auf 15 bis 45 Minuten
    /// wählen. Jitter für os und subdl bleibt bei 30..300 Minuten"): untere Zugabe der fünften Quelle.
    /// </summary>
    public static readonly TimeSpan DayLow = TimeSpan.FromMinutes(15);

    /// <summary>F-M880: obere Zugabe der fünften Quelle (45 min) — os und subdl behalten 30..300.</summary>
    public static readonly TimeSpan DayHigh = TimeSpan.FromMinutes(45);

    /// <summary>
    /// Die Zugabe zu einem Fenster. Reine Rechnung, damit sie prüfbar bleibt: <paramref name="dice"/>
    /// ist eine Zahl aus <c>[0,1)</c>, wie sie <see cref="Dice"/> liefert.
    /// </summary>
    /// <param name="windowSeconds">Das Fenster aus <c>x-ratelimit-window</c>, in Sekunden.</param>
    /// <param name="dice">Eine Zufallszahl aus <c>[0,1)</c>.</param>
    /// <returns>Die Zugabe; bei einem unbekannten Fenster die des Tages (der längste Fall).</returns>
    public static TimeSpan OffsetFor(int windowSeconds, double dice)
    {
        double anteil = Math.Clamp(dice, 0d, 0.999_999_9d);

        // Ein Fenster, das die Quelle nicht nennt, ist der längste Fall — nicht der kürzeste. Wer hier
        // rät, kommt zwanzig Sekunden später wieder und bekommt dieselbe 429.
        if (windowSeconds > 0 && windowSeconds <= MinuteWindowSeconds)
        {
            return Zugabe(MinuteLow, MinuteHigh, anteil);
        }

        // Betreiberansage 01.12.2026: nur das Minutenfenster wird ausgesessen („wait until reset plus 3
        // plus 5 seconds"). Ein Stunden- oder Tagesfenster wartet niemand ab — die Quelle geht für den
        // Rest des Laufs aus der Kette; das Tages-Budget stellt sein Feuer aus DayRecoveryOffset.
        return TimeSpan.Zero;
    }

    // Bis zum 04.12.2026 galt (F-M835): „Subsource hourly quota exceeded: does not participate in run, no
    // recovery fire." Seit F-M898 stellt die leere Stunde ein Feuer — pauschal auf die ÜBERNÄCHSTE volle
    // Stunde plus 5 Minuten plus bis zu 30 Minuten Jitter, ohne die gemeldete Zeit zu lesen. Das Verbot
    // der Teilnahme bleibt: die Quelle fehlt für den Rest des Laufs.

    /// <summary>
    /// F-M898: die gewürfelte Zugabe für das Feuer nach einem erschöpften STUNDEN-Budget (5 bis 35 min:
    /// die festen 5 Minuten plus bis zu 30 Minuten Jitter), gerechnet ab der übernächsten vollen Stunde.
    /// </summary>
    /// <param name="dice">Eine Zufallszahl aus <c>[0,1)</c>.</param>
    /// <returns>Die Zugabe.</returns>
    public static TimeSpan HourRecoveryOffset(double dice)
        => Zugabe(HourLow, HourHigh, Math.Clamp(dice, 0d, 0.999_999_9d));

    /// <summary>
    /// F-M898: der Anker des Stundenfeuers — die ÜBERNÄCHSTE volle Stunde in UTC. Betreiberanweisung
    /// 04.12.2026: „Ins Stunden limit um 14:38 gelaufen -&gt; recovery um 16:05 bis 16:35… Pauschal nach
    /// dieser Politik, ohne auswerten der gemeldeten zeit beim stunden quota" und vorher „Nächste volle
    /// Stunde ist zu eng". Beispiel: 14:38 → nächste volle Stunde 15:00 wäre zu eng, also 16:00 als Anker,
    /// plus 5 bis 35 Minuten = 16:05 bis 16:35. Die gemeldete Zeit wird hier bewusst NICHT ausgewertet.
    /// </summary>
    /// <param name="clock">Die Uhr des Plugins.</param>
    /// <returns>Der Zeitpunkt in UTC.</returns>
    public static DateTime HourRecoveryAnchor(TimeProvider clock) => NextFullHour(clock).AddHours(1);

    /// <summary>
    /// F-M898: die nächste volle Stunde in UTC — Baustein des Stundenankers und Notanker für jede
    /// Auskunft, die gar keine Zeit nennt.
    /// </summary>
    /// <param name="clock">Die Uhr des Plugins.</param>
    /// <returns>Der Zeitpunkt in UTC.</returns>
    public static DateTime NextFullHour(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        DateTime jetzt = clock.GetUtcNow().UtcDateTime;
        return jetzt.Date.AddHours(jetzt.Hour + 1);
    }

    /// <summary>
    /// F-M898: die Zugabe, die zu einem erschöpften Topf dieser Quelle gehört — 5..35 min für die
    /// STUNDE (5 fest + bis 30 Jitter), 15..45 min für den TAG (F-M880). <c>null</c> heißt: die allgemeine Zugabe des
    /// Planers gilt (30..300 min, F-M874) — für jede andere Quelle und jedes andere Fenster.
    /// </summary>
    /// <param name="key">Der Schlüssel der Quelle.</param>
    /// <param name="window">Das Fenster aus der Auskunft (<c>hour</c>/<c>day</c>).</param>
    /// <returns>Die Grenzen in Minuten oder <c>null</c>.</returns>
    public static (int Low, int High)? QuotaJitterMinutes(string? key, string? window)
    {
        if (!string.Equals(key, "subsource", StringComparison.Ordinal))
        {
            return null;
        }

        return string.Equals(window, "hour", StringComparison.Ordinal)
            ? ((int)HourLow.TotalMinutes, (int)HourHigh.TotalMinutes)
            : ((int)DayLow.TotalMinutes, (int)DayHigh.TotalMinutes);
    }

    /// <summary>
    /// F-M835/F-M880: die gewürfelte Zugabe für das Feuer nach einem erschöpften TAGES-Budget der
    /// fünften Quelle — 15 bis 45 Minuten (Betreiberansage 02.12.2026: „Jitter für ss bitte ausreichend
    /// auf 15 bis 45 Minuten wählen. Jitter für os und subdl bleibt bei 30..300 Minuten").
    /// </summary>
    /// <param name="dice">Eine Zufallszahl aus <c>[0,1)</c>.</param>
    /// <returns>Die Zugabe.</returns>
    public static TimeSpan DayRecoveryOffset(double dice)
        => Zugabe(DayLow, DayHigh, Math.Clamp(dice, 0d, 0.999_999_9d));

    /// <summary>
    /// F-M835: der Termin des Feuers nach einem erschöpften TAGES-Budget. Die Quelle nennt für den Tag
    /// keine Frist (nur <c>x-ratelimit-reset</c> des Minutenfensters), also gilt die nächste
    /// UTC-Mitternacht plus die gewürfelte Zugabe von 30 bis 300 Minuten.
    /// </summary>
    /// <param name="clock">Die Uhr des Plugins.</param>
    /// <param name="dice">Eine Zufallszahl aus <c>[0,1)</c>.</param>
    /// <returns>Der Zeitpunkt in UTC.</returns>
    public static DateTime DayFireAt(TimeProvider clock, double dice)
    {
        ArgumentNullException.ThrowIfNull(clock);
        DateTime jetzt = clock.GetUtcNow().UtcDateTime;
        return jetzt.Date.AddDays(1) + DayRecoveryOffset(dice);
    }

    /// <summary>
    /// F-M835: Wird dieses Fenster ausgesessen? Nur das Minutenfenster. Ein Stunden- oder Tagesfenster
    /// wartet niemand ab — die Quelle pausiert für den Rest des Laufs, und der nächste Anker holt sie
    /// wieder (Betreiberansage 30.11.2026).
    /// </summary>
    /// <param name="windowSeconds">Das Fenster aus <c>x-ratelimit-window</c>, in Sekunden.</param>
    /// <returns>Wahr, wenn gewartet wird — also nur bei einem Minutenfenster.</returns>
    public static bool WirdAusgesessen(int windowSeconds)
        => windowSeconds > 0 && windowSeconds <= MinuteWindowSeconds;

    /// <summary>
    /// Die Wartezeit zu einem Ereignis: bis zum Reset (oder bis zur UTC-Mitternacht, wenn die Antwort
    /// keine Frist nannte) plus die gewürfelte Zugabe des Fensters.
    /// </summary>
    /// <param name="windowSeconds">Das Fenster der Antwort, in Sekunden.</param>
    /// <param name="resetUtc">Die Frist aus <c>x-ratelimit-reset</c>, wenn die Antwort eine nannte.</param>
    /// <param name="clock">Die Uhr des Plugins.</param>
    /// <param name="dice">Eine Zufallszahl aus <c>[0,1)</c>.</param>
    /// <returns>Die Wartezeit, nie negativ.</returns>
    public static TimeSpan DelayFor(int windowSeconds, DateTime? resetUtc, TimeProvider clock, double dice)
    {
        ArgumentNullException.ThrowIfNull(clock);

        DateTime jetzt = clock.GetUtcNow().UtcDateTime;
        DateTime frist = resetUtc is { } genannt && genannt > jetzt
            ? genannt.ToUniversalTime()
            : jetzt.Date.AddDays(1); // Notanker: die nächste UTC-Mitternacht

        TimeSpan wartezeit = frist - jetzt + OffsetFor(windowSeconds, dice);
        return wartezeit < TimeSpan.Zero ? TimeSpan.Zero : wartezeit;
    }

    /// <summary>
    /// Würfelt eine Zahl aus <c>[0,1)</c> — kryptografisch, nicht aus einem geteilten Generator: die
    /// Zugabe soll bei zwei gleichzeitigen Aufrufen nicht dieselbe sein.
    /// </summary>
    /// <returns>Die Zufallszahl.</returns>
    // F-M875 (Betreiber-Frage 01.12.2026: „Wieso steht der hourly Zähler auf null aber recovery at
    // 4am?"): die Zugabe wurde bei JEDER Auskunft neu gewürfelt, sodass ein und dieselbe Quelle je
    // Abfrage einen anderen Termin nannte (gemessen: 00:32:08, 01:10:56, 04:26 — alle aus derselben
    // Lage). Sie wird jetzt EINMAL je Installation gewürfelt und behalten; der Anker pro Installation
    // ist dieselbe Regel wie beim Wartungsanker.
    private static TimeSpan? _dayOffsetOnce;

    /// <summary>
    /// F-M875: die Zugabe des Tagesfeuers — einmal je Installation gewürfelt, danach fest.
    /// </summary>
    /// <returns>Die Zugabe von 30 bis 300 Minuten.</returns>
    public static TimeSpan DayRecoveryOffsetOnce()
        => _dayOffsetOnce ??= DayRecoveryOffset(Dice());

    public static double Dice()
    {
        Span<byte> puffer = stackalloc byte[4];
        RandomNumberGenerator.Fill(puffer);
        uint wert = BitConverter.ToUInt32(puffer);
        return wert / 4_294_967_296d;
    }

    /// <summary>
    /// Liest das Fenster aus der Kopfzeile <c>x-ratelimit-window</c> — Sekunden, wie die Quelle sie
    /// schreibt. Ein fehlender oder unlesbarer Wert gilt als Tagesfenster (F-M830: der längste Fall).
    /// </summary>
    /// <param name="windowHeader">Der Wert der Kopfzeile, oder null.</param>
    /// <returns>Das Fenster in Sekunden.</returns>
    public static int WindowOf(string? windowHeader)
        => int.TryParse(windowHeader, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sekunden)
           && sekunden > 0
            ? sekunden
            : DayWindowSeconds;

    /// <summary>
    /// Sitzt eine Fenster-Grenze aus: wartet bis zum Reset plus Zugabe und meldet, was sie tut. Eine
    /// abgebrochene Wartezeit wird nicht verschluckt — der Aufrufer entscheidet, was mit dem Lauf
    /// geschieht.
    /// </summary>
    /// <param name="quelle">Der Name der Quelle für das Protokoll.</param>
    /// <param name="windowSeconds">Das Fenster der Antwort, in Sekunden.</param>
    /// <param name="resetUtc">Die Frist der Antwort, wenn sie eine nannte.</param>
    /// <param name="clock">Die Uhr des Plugins.</param>
    /// <param name="logger">Der Logger, oder null.</param>
    /// <param name="dice">Die Zufallszahl; null heißt: frisch würfeln.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die tatsächlich gewartete Zeit.</returns>
    public static async Task<TimeSpan> WaitAsync(
        string quelle,
        int windowSeconds,
        DateTime? resetUtc,
        TimeProvider clock,
        ILogger? logger,
        double? dice,
        CancellationToken ct)
    {
        TimeSpan wartezeit = DelayFor(windowSeconds, resetUtc, clock, dice ?? Dice());
        logger?.LogWarning(
            "[Sub Scribe-Q] {Source} — Fenstergrenze {Window} s: {Minutes} min warten (Frist {Reset} UTC, F-M830).",
            quelle,
            windowSeconds.ToString(CultureInfo.InvariantCulture),
            Math.Round(wartezeit.TotalMinutes, 1).ToString("0.0", CultureInfo.InvariantCulture),
            (resetUtc ?? clock.GetUtcNow().UtcDateTime.Date.AddDays(1))
                .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));

        await Task.Delay(wartezeit, clock, ct).ConfigureAwait(false);
        return wartezeit;
    }

    /// <summary>Die Zugabe zwischen zwei Grenzen, linear gezogen.</summary>
    /// <param name="low">Die untere Grenze.</param>
    /// <param name="high">Die obere Grenze.</param>
    /// <param name="anteil">Eine Zahl aus <c>[0,1)</c>.</param>
    /// <returns>Die Zugabe.</returns>
    private static TimeSpan Zugabe(TimeSpan low, TimeSpan high, double anteil)
        => low + TimeSpan.FromTicks((long)Math.Round((high - low).Ticks * anteil));
}
