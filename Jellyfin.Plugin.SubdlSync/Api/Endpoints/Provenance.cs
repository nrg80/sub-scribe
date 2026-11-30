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
using Jellyfin.Plugin.SubScribe.Configuration;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.SubScribe.Api.Endpoints;

/// <summary>
/// F-M486/F-M487 (operator order 15.11.2026: "Kreuzkontamination bitte verhindern — ein Download von
/// tvst soll nicht bei subdl hochgeladen werden und umgekehrt"): the provenance of a subtitle — which
/// source it came from — and the one rule that keeps the two sources apart.
/// <para>
/// The store carries the provenance per subtitle (<c>Origin</c>, <c>OriginId</c>, schema 10). It is the
/// only place the fact survives: the file on disk says nothing about where it came from, and a content
/// hash names the TEXT, not its origin.
/// </para>
/// </summary>
public static class Provenance
{
    /// <summary>The value written for SubDL.</summary>
    public const string Subdl = "subdl";

    /// <summary>The value written for tvsubtitles.net.</summary>
    public const string TvSubtitles = "tvsubtitles";

    /// <summary>
    /// F-M507: the value written for moviesubtitles.org — the third source, films only.
    /// </summary>
    public const string MovieSubtitles = "moviesubtitles";

    /// <summary>
    /// Die vierte Quelle: opensubtitles.com. Derselbe Wert wie ihr Engine-Schlüssel
    /// (<c>Sources.Os.OsEngine.SourceKey</c>) — die Registry wird über diesen Namen gefragt, und zwei
    /// Schreibweisen für eine Quelle wären ein Sonderfall an jeder Aufrufstelle.
    /// </summary>
    public const string OpenSubtitles = "os";

    /// <summary>
    /// Die fünfte Quelle: subsource.net. Derselbe Wert wie ihr Engine-Schlüssel
    /// (<c>Sources.Subsource.SubsourceEngine.SourceKey</c>) — die Registry wird über diesen Namen
    /// gefragt.
    /// <para>
    /// Sie braucht — anders als <see cref="OpenSubtitles"/> — KEINEN Sonderfall in
    /// <see cref="Parse"/>: ihr Aufzählungswert wird über <c>SourceSwitches.KeyOf</c> auf genau diesen
    /// Namen abgebildet und die Schleife findet sie damit von selbst.
    /// </para>
    /// </summary>
    public const string Subsource = "subsource";

    /// <summary>
    /// F-M486: the store value for a source.
    /// </summary>
    /// <param name="provider">The source.</param>
    /// <returns>The value the store keeps.</returns>
    public static string Name(SubtitleProvider provider)
    {
        // F-M769: der Wert ist der SITZ der Quelle — Schlüssel und gespeicherter Name sind derselbe.
        // Damit gibt es keine zweite Tabelle, die bei einer fünften Quelle nachgezogen werden müsste.
        // Der Rückfall bleibt SubDL: das war der erste Wert im Store, und ein Aufzählungswert, den
        // dieser Build nicht kennt, bekommt keinen fremden Namen geliehen.
        return Sources.SourceRegistry.Seat(Sources.SourceSwitches.KeyOf(provider))?.Key ?? Subdl;
    }

    /// <summary>
    /// F-M486: the source a stored value names, or null when the row does not say.
    /// </summary>
    /// <param name="origin">The stored value.</param>
    /// <returns>The source, or null.</returns>
    public static SubtitleProvider? Parse(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
        {
            return null;
        }

        string wert = origin.Trim();

        // F-M769: gesucht wird der Aufzählungswert, dessen SCHLÜSSEL dem gespeicherten Namen entspricht.
        // Die eine Ausnahme ist die vierte Quelle: ihr gespeicherter Name (<c>os</c>) ist nicht der Name
        // ihres Aufzählungswerts — sie steht deshalb als einziger Sonderfall hier, bis Schritt B die
        // Aufzählung ganz aus dem Bestand nimmt.
        if (string.Equals(wert, OpenSubtitles, StringComparison.OrdinalIgnoreCase))
        {
            return SubtitleProvider.OpenSubtitles;
        }

        foreach (SubtitleProvider kandidat in Enum.GetValues<SubtitleProvider>())
        {
            if (kandidat != SubtitleProvider.OpenSubtitles
                && string.Equals(Sources.SourceSwitches.KeyOf(kandidat), wert, StringComparison.OrdinalIgnoreCase))
            {
                return kandidat;
            }
        }

        // Unbekanntes wird übersprungen, nicht geraten.
        return null;
    }

    /// <summary>
    /// F-M487 (verschaerft durch Operator-Anweisung 15.11.2026: "Herkunft subdl: nie zurueck zu subdl, nie
    /// zu tvst"): darf dieser Untertitel zu jener Quelle?
    /// <para>
    /// UNBEKANNTE Herkunft ist ueberall erlaubt — eine Handkopie, eine eingebettete Spur oder eine alte
    /// Zeile sagt nichts darueber, woher der Text kommt, und sie abzuweisen hiesse, die eigenen Dateien des
    /// Operators nicht mehr zu veroeffentlichen. Eine BEKANNTE Herkunft ist NIRGENDS mehr erlaubt: was von
    /// SubDL heruntergeladen wurde, geht weder zurueck zu SubDL (Reup) noch zu tvsubtitles.net
    /// (Kreuzkontamination), und ein tvst-Download genauso wenig in die eine wie in die andere Richtung.
    /// Ein Download ist ein Fund, kein eigener Kandidat — er wird nicht veroeffentlicht.
    /// </para>
    /// <para>
    /// Der Parameter <paramref name="target"/> bleibt in der Signatur, weil jeder Aufrufer die Frage JE
    /// QUELLE stellt und der Grund im Log je Quelle genannt wird; die Antwort haengt seit der
    /// Verschaerfung nur noch an der Herkunft.
    /// </para>
    /// </summary>
    /// <param name="origin">The stored provenance (null/empty = not known).</param>
    /// <param name="target">The source that would take the upload.</param>
    /// <returns>True when the upload may go there.</returns>
    /// <summary>
    /// F-M721: die Quelle zu einem Schluessel — der Weg, den die Kette geht, wenn sie die Registry
    /// abarbeitet und nur den Schluessel hat. Unbekannt gibt null (dann fragt der Aufrufer weiter).
    /// </summary>
    /// <param name="key">Der Quellenschluessel.</param>
    /// <returns>Die Quelle, oder null.</returns>
    public static SubtitleProvider? Provider(string? key) => Parse(key);

    /// <summary>
    /// F-M722: die eine Frage — und sie hat KEINEN Zielparameter, weil die Antwort nicht vom Ziel
    /// abhaengt. Operator-Kritik 23.11.2026: „Genau das klingt falsch" — eine Funktion, die einen
    /// Quellenschluessel entgegennimmt und ihn mit <c>_ = target;</c> wegwirft, behauptet eine
    /// Zielabhaengigkeit, die es nicht gibt. Wer sie liest, sucht eine Quelle, die es nicht gibt.
    /// <para>
    /// Die Antwort haengt allein an der Herkunft: bekannt (der Text wurde bei irgendeiner Quelle
    /// heruntergeladen) heisst NEIN fuer jede Quelle — kein Reup, keine Kreuzkontamination. Unbekannt
    /// heisst JA; dann entscheiden je Ziel nur noch Schalter und Marke.
    /// </para>
    /// </summary>
    /// <param name="origin">The stored provenance (null/empty = not known).</param>
    /// <returns>True when a subtitle of unknown provenance may be uploaded at all.</returns>
    public static bool MayUpload(string? origin) => Parse(origin) is null;

    /// <summary>
    /// F-M500: der Satz, mit dem eine gesperrte Herkunft im Log steht — er nennt WOHER der Text kommt und
    /// warum er nirgends mehr hochgeht. <c>null</c>, wenn die Herkunft unbekannt ist (dann sperrt nichts).
    /// </summary>
    /// <param name="origin">The stored provenance (null/empty = not known).</param>
    /// <returns>The sentence for the log, or null.</returns>
    public static string? OriginBlockedReason(string? origin)
        => Parse(origin) is { } bekannt
            ? "origin:" + Name(bekannt) + " — downloaded there, never uploaded"
            : null;

    /// <summary>
    /// F-M488 (operator decision 15.11.2026: "aber dann vergeben wir eine upload id"): an upload always
    /// gets a mark. When the source reports its own id, that id is used. When it does not — tvsubtitles.net
    /// answers the upload without one — the plugin mints its own, prefixed <c>own:</c> so nobody ever
    /// mistakes it for an id of the site. That is the difference between "we uploaded it and know where"
    /// and "we uploaded it and only know that it happened": both are recorded, neither is guessed.
    /// </summary>
    /// <param name="provider">The source that took the upload.</param>
    /// <param name="contentHash">The subtitle's content hash — it names the text we sent.</param>
    /// <param name="release">The release name the upload used.</param>
    /// <param name="utcNow">The moment of the upload (passed in, so a test can pin it).</param>
    /// <returns>A minted id, always prefixed <c>own:</c>.</returns>
    public static string OwnUploadId(
        SubtitleProvider provider, string contentHash, string release, DateTime utcNow)
    {
        var seed = contentHash + "|" + release + "|" + utcNow.ToString("yyyyMMddTHHmmssZ", System.Globalization.CultureInfo.InvariantCulture);
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed));
        var hex = Convert.ToHexString(bytes, 0, 4).ToLowerInvariant();
        return string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "own:{0}:{1}:{2}",
            Name(provider),
            utcNow.ToString("yyyyMMddTHHmmssZ", System.Globalization.CultureInfo.InvariantCulture),
            hex);
    }

    /// <summary>
    /// F-M488: true when a stored upload id is one of ours (minted), not the site's.
    /// </summary>
    /// <param name="uploadId">The stored value.</param>
    /// <returns>True for a minted id.</returns>
    public static bool IsOwnUploadId(string? uploadId) =>
        uploadId is not null && uploadId.StartsWith("own:", StringComparison.Ordinal);

    /// <summary>
    /// F-M487: the sentence a refused cross-source upload is logged with — the same wording in the log
    /// and in the store's reason, so a looked-up row explains itself.
    /// </summary>
    /// <param name="origin">The stored provenance.</param>
    /// <param name="target">The source that was refused.</param>
    /// <returns>The reason line.</returns>
    public static string CrossSourceReason(string origin, SubtitleProvider target) =>
        "cross-source: subtitle came from " + origin + ", not uploading it to " + Name(target);
}
