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
/// ST-28: the two direction switches of a source — <c>uploadEnabled</c> and
/// <c>downloadEnabled</c> —, read from this source's OWN file.
/// <para>
/// Operator statement 22.11.2026: "Enable upload/download per source then please also into the source field".
/// Until then they stood as <c>SubdlUploadEnabled</c>/<c>TvSubtitlesUploadEnabled</c>/… in the
/// plugin configuration — that is, in a place that belongs to no source. Now every engine declares the
/// two switches itself (<see cref="UploadField"/>, <see cref="DownloadField"/>), and the card in the
/// UI shows them like any other field.
/// </para>
/// <para>
/// THIS CLASS ONLY ANSWERS WHAT STANDS IN THE FILE: <c>null</c> means "the file says nothing", not
/// "off". What then applies is decided by <see cref="PluginConfiguration.IsUploadEnabled"/> — there the
/// legacy value stands as a fallback, so that a file without these fields (inventory from before ST-28) keeps doing exactly
/// what it did before.
/// </para>
/// </summary>
public static class SourceSwitches
{
    /// <summary>The field name of the upload switch in a source's file.</summary>
    public const string UploadField = "uploadEnabled";

    /// <summary>The field name of the download switch in a source's file.</summary>
    public const string DownloadField = "downloadEnabled";

    /// <summary>ST-29: the field name of the season pack switch in a source's file.</summary>
    public const string PacksField = "packsEnabled";

    /// <summary>ST-29: the field name of the report switch in a source's file.</summary>
    public const string ReportField = "reportEnabled";

    /// <summary>
    /// Gets or sets where the files of the sources live. Prefilled with the data folder of the running
    /// plugin instance; the tests set a temporary directory here.
    /// </summary>
    public static Func<string?> DataFolder { get; set; } = () => Plugin.Instance?.DataFolderPath;

    /// <summary>
    /// SR-05: is the DOWNLOAD direction of this source on? It is asked with the source key, not
    /// with the enum value: the flow knows the key from the registry and does not have to name a source.
    /// Order of the answers: the own file (<c>downloadEnabled</c>), then the
    /// legacy value from the plugin configuration (CF-13/CF-13/TM-14), then the source's default.
    /// <para>
    /// The legacy value stands in <see cref="Legacy"/> — ONE table for all four sources. Until here the
    /// same precedence stood as a <c>switch</c> over <c>SubtitleProvider</c> in
    /// <see cref="PluginConfiguration.IsDownloadEnabled"/>; there it is now only a facade.
    /// </para>
    /// </summary>
    /// <param name="key">The source key (e.g. <c>subdl</c>).</param>
    /// <param name="config">The configuration with the legacy values, or null.</param>
    /// <returns>True when this source may work in this direction.</returns>
    public static bool DownloadOn(string key, PluginConfiguration? config)
        => Flag(key, DownloadField) ?? Legacy(config, key).Download ?? true;

    /// <summary>SR-05: is the UPLOAD direction of this source on? The same precedence as <see cref="DownloadOn"/>.</summary>
    /// <param name="key">The source key.</param>
    /// <param name="config">The configuration with the legacy values, or null.</param>
    /// <returns>True when this source may work in this direction.</returns>
    public static bool UploadOn(string key, PluginConfiguration? config)
        => Flag(key, UploadField) ?? Legacy(config, key).Upload ?? false;

    /// <summary>SR-05: the same question without a configuration — for callers that know only the running instance.</summary>
    /// <param name="key">The source key.</param>
    /// <returns>True when the running instance releases this source in that direction.</returns>
    public static bool DownloadOn(string key) => DownloadOn(key, Plugin.Instance?.Configuration);

    /// <summary>SR-05: the same question without a configuration.</summary>
    /// <param name="key">The source key.</param>
    /// <returns>True when the running instance releases this source in that direction.</returns>
    public static bool UploadOn(string key) => UploadOn(key, Plugin.Instance?.Configuration);

    /// <summary>
    /// SR-05: the LEGACY VALUES of the plugin configuration per source — the one table in which the formerly
    /// separate fields (<c>SubdlDownloadEnabled</c>, <c>TvSubtitlesUploadEnabled</c>, …) are mapped onto the
    /// source switch. <c>null</c> means "this source never had a legacy value".
    /// </summary>
    /// <param name="config">The configuration, or null.</param>
    /// <param name="key">The source key.</param>
    /// <returns>The legacy values, as far as they exist.</returns>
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

            // The fifth source never had a legacy value in the plugin configuration: its switch stood
            // in its own file from the start.
            SubsourceEngine.SourceKey => (false, true),

            // The sixth source never had a legacy value: its switches stand in its own file
            // from the start.
            Subf2mEngine.SourceKey => (false, true),

            // wyzie.io never had a legacy value either: key, libraries and direction stand in its
            // own file from the start.
            Wyzie.WyzieEngine.SourceKey => (false, true),

            // yts-subs.com never had a legacy value either — it has a download switch and nothing else.
            Yts.YtsEngine.SourceKey => (false, true),

            // SR-29: addic7ed.com never had a legacy value either — its download switch stands in its
            // own file from the start, and it has no upload route at all.
            Addic7ed.Addic7edEngine.SourceKey => (false, true),
            _ => (null, null),
        };
    }

    /// <summary>
    /// SR-05: does what this source needs exist for the DOWNLOAD? It is asked with the source key;
    /// the one exception is the main search, whose search carries the API key of the plugin configuration.
    /// Every other source of this build reads publicly or keeps its access in its own file —
    /// there it checks it itself and answers with a failure of ITS source, not of the run.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <param name="config">The configuration, or null.</param>
    /// <returns>True when the download of this source can step up.</returns>
    public static bool ReadyForDownload(string key, PluginConfiguration? config) => key switch
    {
        SubdlEngine.SourceKey => SubdlReadyForDownload(config),
        _ => SourceRegistry.Seat(key) is not null,
    };

    /// <summary>
    /// SR-05: the same question for the UPLOAD. Only the main search requires a login pair; all other
    /// sources accept without access or check their own in their own file.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <param name="config">The configuration, or null.</param>
    /// <returns>True when the upload of this source can step up.</returns>
    public static bool ReadyForUpload(string key, PluginConfiguration? config) => key switch
    {
        SubdlEngine.SourceKey => SubdlReadyForUpload(config),
        _ => SourceRegistry.Seat(key) is not null,
    };

    /// <summary>
    /// SR-05: does SubDL have what its DOWNLOAD needs? The source card answers first; only when it
    /// says nothing does the legacy configuration field stand.
    /// </summary>
    private static bool SubdlReadyForDownload(PluginConfiguration? config)
    {
        SourceSettings s = SourceSettingsFile.Load(DataFolder(), SubdlEngine.SourceKey, SubdlEngine.Declared);
        if (!string.IsNullOrWhiteSpace(s.Secret(SubdlEngine.FieldApiKey)))
        {
            return true;
        }

        return config?.HasSubdlApiKey() ?? false;
    }

    /// <summary>
    /// SR-05: does SubDL have what its UPLOAD needs? The source card answers first; only when it
    /// says nothing does the legacy login pair stand.
    /// </summary>
    private static bool SubdlReadyForUpload(PluginConfiguration? config)
    {
        SourceSettings s = SourceSettingsFile.Load(DataFolder(), SubdlEngine.SourceKey, SubdlEngine.Declared);
        if (!string.IsNullOrWhiteSpace(s.Text(SubdlEngine.FieldAccount))
            && !string.IsNullOrWhiteSpace(s.Secret(SubdlEngine.FieldPassword)))
        {
            return true;
        }

        return config?.HasSubdlLogin() ?? false;
    }

    /// <summary>
    /// ST-28: the key under which the engine of this source keeps its file. The mapping stands
    /// here and not at the caller, so that the configuration does not have to pronounce a source name.
    /// </summary>
    /// <param name="provider">The source.</param>
    /// <returns>The source key.</returns>
    public static string KeyOf(SubtitleProvider provider) => provider switch
    {
        SubtitleProvider.TvSubtitles => TvstEngine.SourceKey,
        SubtitleProvider.MovieSubtitles => MsubEngine.SourceKey,
        SubtitleProvider.OpenSubtitles => Os.OsEngine.SourceKey,
        SubtitleProvider.Subsource => Subsource.SubsourceEngine.SourceKey,
        SubtitleProvider.Subf2m => Subf2m.Subf2mEngine.SourceKey,
        SubtitleProvider.Wyzie => Wyzie.WyzieEngine.SourceKey,
        SubtitleProvider.Yts => Yts.YtsEngine.SourceKey,

        // SR-29: the ninth source.
        SubtitleProvider.Addic7ed => Addic7ed.Addic7edEngine.SourceKey,
        SubtitleProvider.Subdl => SubdlEngine.SourceKey,

        // CF-23: a value that this build does not know gets NO foreign key lent to it —
        // otherwise it would look like SubDL and HasProvider would take it for a real source.
        _ => provider.ToString(),
    };

    /// <summary>ST-28: the upload switch from this source's file, or null.</summary>
    /// <param name="provider">The source.</param>
    /// <returns>The stored value, or null when the file says nothing.</returns>
    public static bool? Upload(SubtitleProvider provider) => Read(provider, UploadField);

    /// <summary>ST-28: the download switch from this source's file, or null.</summary>
    /// <param name="provider">The source.</param>
    /// <returns>The stored value, or null when the file says nothing.</returns>
    public static bool? Download(SubtitleProvider provider) => Read(provider, DownloadField);

    /// <summary>ST-29: the season pack switch from this source's file, or null.</summary>
    /// <param name="provider">The source.</param>
    /// <returns>The stored value, or null when the file says nothing.</returns>
    public static bool? Packs(SubtitleProvider provider) => Read(provider, PacksField);

    /// <summary>ST-29: the report switch from this source's file, or null.</summary>
    /// <param name="provider">The source.</param>
    /// <returns>The stored value, or null when the file says nothing.</returns>
    public static bool? Report(SubtitleProvider provider) => Read(provider, ReportField);

    /// <summary>
    /// ST-29: a boolean field from the file of ONE source, asked by its key — for the
    /// engines that read their own capability from their own file. <c>null</c> means "the file
    /// says nothing"; what then applies the engine decides with its legacy value.
    /// </summary>
    /// <param name="providerKey">The source key, e.g. <c>subdl</c>.</param>
    /// <param name="fieldKey">The field name in the file.</param>
    /// <returns>The stored value, or null.</returns>
    public static bool? Flag(string providerKey, string fieldKey)
        => string.IsNullOrWhiteSpace(providerKey)
            ? null
            : SourceSettingsFile.ReadFlag(DataFolder(), providerKey, fieldKey);

    /// <summary>
    /// CF-14: whether this source may receive a report. The source's file answers; if it says
    /// nothing (inventory from before ST-29), the old switch from the configuration applies.
    /// </summary>
    /// <param name="provider">The source.</param>
    /// <param name="config">The configuration with the legacy value.</param>
    /// <returns>True when this source may report.</returns>
    public static bool ReportsBroken(SubtitleProvider provider, PluginConfiguration config)
        => Report(provider) ?? config.ReportBrokenSubtitles;

    /// <summary>
    /// CF-14: the same for a source key as a row in the store carries it (<c>subdl</c>,
    /// <c>tvsubtitles</c>, …). An empty key falls back to the legacy value.
    /// </summary>
    /// <param name="providerKey">The source key.</param>
    /// <param name="config">The configuration with the legacy value.</param>
    /// <returns>True when this source may report.</returns>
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
