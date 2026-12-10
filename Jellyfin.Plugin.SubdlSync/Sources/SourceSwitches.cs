// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
//
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Sources.Msub;
using Jellyfin.Plugin.SubScribe.Sources.Subdl;
using Jellyfin.Plugin.SubScribe.Sources.Subf2m;
using Jellyfin.Plugin.SubScribe.Sources.Subsource;
using Jellyfin.Plugin.SubScribe.Sources.Tvst;

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// F-M691: die beiden Richtungsschalter einer Quelle — <c>uploadEnabled</c> und
/// <c>downloadEnabled</c> —, gelesen aus der EIGENEN Datei dieser Quelle.
/// <para>
/// Betreiberansage 22.11.2026: „Enable upload/download pro source dann bitte auch ins source feld".
/// Bis dahin standen sie als <c>SubdlUploadEnabled</c>/<c>TvSubtitlesUploadEnabled</c>/… in der
/// Plugin-Konfiguration — also an einem Ort, der keiner Quelle gehört. Jetzt erklärt jede Engine die
/// beiden Schalter selbst (<see cref="UploadField"/>, <see cref="DownloadField"/>), und die Karte in der
/// Oberfläche zeigt sie wie jedes andere Feld.
/// </para>
/// <para>
/// DIESE KLASSE ANTWORTET NUR, WAS IN DER DATEI STEHT: <c>null</c> heißt „die Datei sagt nichts", nicht
/// „aus". Was dann gilt, entscheidet <see cref="PluginConfiguration.IsUploadEnabled"/> — dort steht der
/// Alt-Wert als Rückfall, damit eine Datei ohne diese Felder (Bestand von vor F-M691) weiter genau das
/// tut, was sie vorher getan hat.
/// </para>
/// </summary>
public static class SourceSwitches
{
    /// <summary>Der Feldname des Upload-Schalters in der Datei einer Quelle.</summary>
    public const string UploadField = "uploadEnabled";

    /// <summary>Der Feldname des Download-Schalters in der Datei einer Quelle.</summary>
    public const string DownloadField = "downloadEnabled";

    /// <summary>F-M693: der Feldname des Staffelpack-Schalters in der Datei einer Quelle.</summary>
    public const string PacksField = "packsEnabled";

    /// <summary>F-M693: der Feldname des Melde-Schalters in der Datei einer Quelle.</summary>
    public const string ReportField = "reportEnabled";

    /// <summary>
    /// Gets or sets wo die Dateien der Quellen liegen. Vorbelegt mit dem Datenordner der laufenden
    /// Plugin-Instanz; die Prüfungen setzen hier ein temporäres Verzeichnis.
    /// </summary>
    public static Func<string?> DataFolder { get; set; } = () => Plugin.Instance?.DataFolderPath;

    /// <summary>
    /// F-M768: ist die DOWNLOAD-Richtung dieser Quelle an? Gefragt wird mit dem Quellenschlüssel, nicht
    /// mit dem Aufzählungswert: der Ablauf kennt den Schlüssel aus der Registry und muss keine Quelle
    /// benennen. Reihenfolge der Antworten: die eigene Datei (<c>downloadEnabled</c>), dann der
    /// Alt-Wert aus der Plugin-Konfiguration (F-M477/F-M503/F-M507), dann die Vorgabe der Quelle.
    /// <para>
    /// Der Alt-Wert steht in <see cref="Legacy"/> — EINE Tabelle für alle vier Quellen. Bis hierher stand
    /// dieselbe Rangfolge als <c>switch</c> über <c>SubtitleProvider</c> in
    /// <see cref="PluginConfiguration.IsDownloadEnabled"/>; dort ist sie jetzt nur noch eine Fassade.
    /// </para>
    /// </summary>
    /// <param name="key">Der Quellenschlüssel (z. B. <c>subdl</c>).</param>
    /// <param name="config">Die Konfiguration mit den Alt-Werten, oder null.</param>
    /// <returns>Wahr, wenn diese Quelle in dieser Richtung arbeiten darf.</returns>
    public static bool DownloadOn(string key, PluginConfiguration? config)
        => Flag(key, DownloadField) ?? Legacy(config, key).Download ?? true;

    /// <summary>F-M768: ist die UPLOAD-Richtung dieser Quelle an? Dieselbe Rangfolge wie <see cref="DownloadOn"/>.</summary>
    /// <param name="key">Der Quellenschlüssel.</param>
    /// <param name="config">Die Konfiguration mit den Alt-Werten, oder null.</param>
    /// <returns>Wahr, wenn diese Quelle in dieser Richtung arbeiten darf.</returns>
    public static bool UploadOn(string key, PluginConfiguration? config)
        => Flag(key, UploadField) ?? Legacy(config, key).Upload ?? false;

    /// <summary>F-M768: dieselbe Frage ohne Konfiguration — für Aufrufer, die nur die laufende Instanz kennen.</summary>
    /// <param name="key">Der Quellenschlüssel.</param>
    /// <returns>Wahr, wenn die laufende Instanz diese Quelle in der Richtung freigibt.</returns>
    public static bool DownloadOn(string key) => DownloadOn(key, Plugin.Instance?.Configuration);

    /// <summary>F-M768: dieselbe Frage ohne Konfiguration.</summary>
    /// <param name="key">Der Quellenschlüssel.</param>
    /// <returns>Wahr, wenn die laufende Instanz diese Quelle in der Richtung freigibt.</returns>
    public static bool UploadOn(string key) => UploadOn(key, Plugin.Instance?.Configuration);

    /// <summary>
    /// F-M768: die ALT-WERTE der Plugin-Konfiguration je Quelle — die eine Tabelle, in der die früher
    /// getrennten Felder (<c>SubdlDownloadEnabled</c>, <c>TvSubtitlesUploadEnabled</c>, …) auf den
    /// Quellenschalter abgebildet werden. <c>null</c> heisst „diese Quelle hatte nie einen Alt-Wert".
    /// </summary>
    /// <param name="config">Die Konfiguration, oder null.</param>
    /// <param name="key">Der Quellenschlüssel.</param>
    /// <returns>Die Alt-Werte, soweit es sie gibt.</returns>
    private static (bool? Upload, bool? Download) Legacy(PluginConfiguration? config, string key)
    {
        if (config is null)
        {
            return (null, null);
        }

        return key switch
        {
            SubdlEngine.SourceKey => (config.SubdlUploadEnabled ?? config.UploadEnabled, config.SubdlDownloadEnabled ?? config.DownloadEnabled),
            TvstEngine.SourceKey => (config.TvSubtitlesUploadEnabled ?? false, config.TvSubtitlesDownloadEnabled ?? true),
            MsubEngine.SourceKey => (config.MovieSubtitlesUploadEnabled ?? false, config.MovieSubtitlesDownloadEnabled ?? true),

            // Die fünfte Quelle hatte nie einen Alt-Wert in der Plugin-Konfiguration: ihr Schalter stand
            // von Anfang an nur in ihrer eigenen Datei.
            SubsourceEngine.SourceKey => (false, true),

            // Die sechste Quelle hatte nie einen Alt-Wert: ihre Schalter stehen von Anfang an nur in
            // ihrer eigenen Datei.
            Subf2mEngine.SourceKey => (false, true),
            _ => (null, null),
        };
    }

    /// <summary>
    /// F-M768: liegt für den DOWNLOAD vor, was diese Quelle braucht? Gefragt wird mit dem Quellenschlüssel;
    /// die eine Ausnahme ist die Hauptsuche, deren Suche den API-Schlüssel der Plugin-Konfiguration trägt.
    /// Jede andere Quelle dieses Builds liest öffentlich oder führt ihren Zugang in ihrer eigenen Datei —
    /// dort prüft sie ihn selbst und antwortet mit einem Fehlschlag IHRER Quelle, nicht des Laufs.
    /// </summary>
    /// <param name="key">Der Quellenschlüssel.</param>
    /// <param name="config">Die Konfiguration, oder null.</param>
    /// <returns>Wahr, wenn der Download dieser Quelle antreten kann.</returns>
    public static bool ReadyForDownload(string key, PluginConfiguration? config) => key switch
    {
        SubdlEngine.SourceKey => config is not null && !string.IsNullOrWhiteSpace(config.ApiKey),
        _ => SourceRegistry.Seat(key) is not null,
    };

    /// <summary>
    /// F-M768: dieselbe Frage für den UPLOAD. Nur die Hauptsuche verlangt ein Login-Paar; alle übrigen
    /// Quellen nehmen ohne Zugang an oder prüfen ihren eigenen in ihrer eigenen Datei.
    /// </summary>
    /// <param name="key">Der Quellenschlüssel.</param>
    /// <param name="config">Die Konfiguration, oder null.</param>
    /// <returns>Wahr, wenn der Upload dieser Quelle antreten kann.</returns>
    public static bool ReadyForUpload(string key, PluginConfiguration? config) => key switch
    {
        SubdlEngine.SourceKey => config is not null
            && !string.IsNullOrWhiteSpace(config.Username)
            && !string.IsNullOrWhiteSpace(config.Password),
        _ => SourceRegistry.Seat(key) is not null,
    };

    /// <summary>
    /// F-M691: der Schlüssel, unter dem die Engine dieser Quelle ihre Datei führt. Die Zuordnung steht
    /// hier und nicht beim Aufrufer, damit die Konfiguration keinen Quellennamen aussprechen muss.
    /// </summary>
    /// <param name="provider">Die Quelle.</param>
    /// <returns>Der Quellenschlüssel.</returns>
    public static string KeyOf(SubtitleProvider provider) => provider switch
    {
        SubtitleProvider.TvSubtitles => TvstEngine.SourceKey,
        SubtitleProvider.MovieSubtitles => MsubEngine.SourceKey,
        SubtitleProvider.OpenSubtitles => Os.OsEngine.SourceKey,
        SubtitleProvider.Subsource => Subsource.SubsourceEngine.SourceKey,
        SubtitleProvider.Subf2m => Subf2m.Subf2mEngine.SourceKey,
        SubtitleProvider.Subdl => SubdlEngine.SourceKey,

        // F-M769: ein Wert, den dieser Build nicht kennt, bekommt KEINEN fremden Schlüssel geliehen —
        // sonst sähe er wie SubDL aus und HasProvider hielte ihn für eine echte Quelle.
        _ => provider.ToString(),
    };

    /// <summary>F-M691: der Upload-Schalter aus der Datei dieser Quelle, oder null.</summary>
    /// <param name="provider">Die Quelle.</param>
    /// <returns>Der gespeicherte Wert, oder null wenn die Datei nichts sagt.</returns>
    public static bool? Upload(SubtitleProvider provider) => Read(provider, UploadField);

    /// <summary>F-M691: der Download-Schalter aus der Datei dieser Quelle, oder null.</summary>
    /// <param name="provider">Die Quelle.</param>
    /// <returns>Der gespeicherte Wert, oder null wenn die Datei nichts sagt.</returns>
    public static bool? Download(SubtitleProvider provider) => Read(provider, DownloadField);

    /// <summary>F-M693: der Staffelpack-Schalter aus der Datei dieser Quelle, oder null.</summary>
    /// <param name="provider">Die Quelle.</param>
    /// <returns>Der gespeicherte Wert, oder null wenn die Datei nichts sagt.</returns>
    public static bool? Packs(SubtitleProvider provider) => Read(provider, PacksField);

    /// <summary>F-M693: der Melde-Schalter aus der Datei dieser Quelle, oder null.</summary>
    /// <param name="provider">Die Quelle.</param>
    /// <returns>Der gespeicherte Wert, oder null wenn die Datei nichts sagt.</returns>
    public static bool? Report(SubtitleProvider provider) => Read(provider, ReportField);

    /// <summary>
    /// F-M693: ein Wahrheitsfeld aus der Datei EINER Quelle, nach ihrem Schlüssel gefragt — für die
    /// Engines, die ihre eigene Fähigkeit aus ihrer eigenen Datei lesen. <c>null</c> heißt „die Datei
    /// sagt nichts"; was dann gilt, entscheidet die Engine mit ihrem Alt-Wert.
    /// </summary>
    /// <param name="providerKey">Der Quellenschlüssel, z. B. <c>subdl</c>.</param>
    /// <param name="fieldKey">Der Feldname in der Datei.</param>
    /// <returns>Der gespeicherte Wert, oder null.</returns>
    public static bool? Flag(string providerKey, string fieldKey)
        => string.IsNullOrWhiteSpace(providerKey)
            ? null
            : SourceSettingsFile.ReadFlag(DataFolder(), providerKey, fieldKey);

    /// <summary>
    /// F-M747: ob diese Quelle eine Meldung bekommen darf. Die Datei der Quelle antwortet; sagt sie
    /// nichts (Bestand von vor F-M693), gilt der alte Schalter aus der Konfiguration.
    /// </summary>
    /// <param name="provider">Die Quelle.</param>
    /// <param name="config">Die Konfiguration mit dem Alt-Wert.</param>
    /// <returns>True, wenn diese Quelle melden darf.</returns>
    public static bool ReportsBroken(SubtitleProvider provider, PluginConfiguration config)
        => Report(provider) ?? config.ReportBrokenSubtitles;

    /// <summary>
    /// F-M747: dasselbe für einen Quellenschlüssel, wie ihn eine Zeile im Store führt (<c>subdl</c>,
    /// <c>tvsubtitles</c>, …). Ein leerer Schlüssel fällt auf den Alt-Wert zurück.
    /// </summary>
    /// <param name="providerKey">Der Quellenschlüssel.</param>
    /// <param name="config">Die Konfiguration mit dem Alt-Wert.</param>
    /// <returns>True, wenn diese Quelle melden darf.</returns>
    public static bool ReportsBroken(string? providerKey, PluginConfiguration config)
        => Flag(providerKey ?? string.Empty, ReportField) ?? config.ReportBrokenSubtitles;

    private static bool? Read(SubtitleProvider provider, string fieldKey)
    {
        if (!PluginConfiguration.HasProvider(provider))
        {
            return null;
        }

        return SourceSettingsFile.ReadFlag(DataFolder(), KeyOf(provider), fieldKey);
    }
}
