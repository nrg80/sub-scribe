// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY;
// without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Sources.Msub;
using Jellyfin.Plugin.SubScribe.Sources.Subdl;
using Jellyfin.Plugin.SubScribe.Sources.Tvst;

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// ST-27: the import on first start — today's values move ONCE into the respective
/// source's file, after which the engine reads from its file. Until now everything stood in the plugin configuration
/// (API key, account) or in the clients (three addresses).
/// <para>
/// WHY AN IMPORT AT ALL AND NOT A FRESH START. An operator who finds an empty
/// key after the rebuild has a dead run and no hint why. The import therefore writes
/// exactly what this build used before: the API key and the account name from the
/// configuration, the addresses from the clients (not retyped — the same constants that the requests
/// carry) and, for everything else, the declaration's default.
/// </para>
/// <para>
/// WHY EXACTLY ONCE. After the import a marker exists (<c>sources/.seed-1</c>). A deleted
/// file of a source thus stays deleted: "this source is not configured" is a valid
/// decision and must not be overwritten by an old configuration on the next start.
/// An EXISTING file is never touched, not even with the configuration's content.
/// </para>
/// <para>
/// The parent settings (languages, pacing, directions, packs, HI) stay where they are: in the
/// plugin configuration. Only the fields that concern an INDIVIDUAL source move here.
/// </para>
/// </summary>
public static class SourceSettingsSeed
{
    /// <summary>ST-27: the marker that says "the import has run" (one per file format).</summary>
    public const string MarkerName = ".seed-" + SourceSettingsFile.SchemaNumber;

    /// <summary>
    /// ST-27: writes today's values ONCE into the file of each source, provided no import
    /// has run yet and the file is missing. Repeated calls do nothing after the first time.
    /// </summary>
    /// <param name="dataDir">The plugin's data folder (null/empty = do nothing).</param>
    /// <param name="config">The configuration that today's values come from.</param>
    /// <returns>The keys of the sources whose file was written in THIS call (empty if none).</returns>
    public static IReadOnlyList<string> Ensure(string? dataDir, PluginConfiguration? config)
    {
        var writtenCounts = new List<string>();
        if (string.IsNullOrWhiteSpace(dataDir) || config is null)
        {
            return writtenCounts;
        }

        string folder = SourceSettingsFile.DirIn(dataDir);
        string mark = Path.Combine(folder, MarkerName);
        if (File.Exists(mark))
        {
            return writtenCounts;
        }

        Directory.CreateDirectory(folder);
        SourceSettingsFile.RestrictFolderToOwner(folder);

        foreach ((string key, IReadOnlyList<SourceField> schema, Dictionary<string, string> legacy) in Plan(config))
        {
            string file = SourceSettingsFile.PathIn(dataDir, key);
            if (File.Exists(file))
            {
                // An existing file is an operator decision (or an earlier
                // import) — it is not overwritten.
                continue;
            }

            var values = SourceSettingsFile.Defaults(schema);
            foreach (KeyValuePair<string, string> paar in legacy)
            {
                values[paar.Key] = paar.Value;
            }

            SourceSettingsFile.Save(dataDir, key, schema, values);
            writtenCounts.Add(key);
        }

        File.WriteAllText(mark, "schema " + SourceSettingsFile.SchemaNumber);
        SourceSettingsFile.RestrictToOwner(mark);
        return writtenCounts;
    }

    /// <summary>
    /// ST-27: the fields for which a value ALREADY exists today — and where it comes from. Exactly three
    /// sources: the API key and the account name from the configuration, the address from the constant
    /// that the requests of this build carry.
    /// </summary>
    /// <param name="config">The configuration of this run.</param>
    /// <returns>Per source: key, declaration and the imported values.</returns>
    private static IReadOnlyList<(string Key, IReadOnlyList<SourceField> Schema, Dictionary<string, string> Legacy)>
        Plan(PluginConfiguration config) => new[]
        {
            (SubdlEngine.SourceKey, SubdlEngine.Declared, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [SubdlEngine.FieldApiKey] = config.ApiKey ?? string.Empty,
                [SubdlEngine.FieldAccount] = config.Username ?? string.Empty,
                [SubdlEngine.FieldBaseUrl] = ScribeApiClient.ApiBase,

                // "Prefer season zips" is new; there is no legacy value. The declaration's default
                // is the value the operator named (on) — that is why it already stands here and
                // not only once somebody reads the file.
                [SubdlEngine.FieldPreferSeasonZip] = "true",
            }),
            (TvstEngine.SourceKey, TvstEngine.Declared, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [TvstEngine.FieldBaseUrl] = TvSubtitlesClient.BaseUrl,
            }),
            (MsubEngine.SourceKey, MsubEngine.Declared, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [MsubEngine.FieldBaseUrl] = MovieSubtitlesClient.BaseUrl,
            }),
        };

    /// <summary>
    /// ST-28: the marker that says "the direction switches now live in the source files". A separate
    /// marker, because the ST-27 import has long since run on prod — without it the addendum would never
    /// arrive there.
    /// </summary>
    public const string DirectionMarkerName = ".seed-directions-1";

    /// <summary>
    /// ST-28: writes the two direction switches ONCE into the existing file of each source that does
    /// not carry them yet. Operator announcement 22.11.2026: the switches belong "in the source field" — until then
    /// they stood in the plugin configuration. Without this addendum the card showed the
    /// engine's default, while the legacy value still applied: the UI would lie about a running direction.
    /// <para>
    /// The imported value is the one that applies TODAY (<see cref="PluginConfiguration.IsUploadEnabled"/>
    /// /<see cref="PluginConfiguration.IsDownloadEnabled"/>) — the addendum changes no behaviour, it only
    /// moves the value to the place where it is maintained from now on. A missing or broken file is
    /// neither created nor overwritten; an already stored value stays untouched.
    /// </para>
    /// </summary>
    /// <param name="dataDir">The plugin's data folder (null/empty = do nothing).</param>
    /// <param name="config">The configuration of this run.</param>
    /// <returns>The keys of the sources whose file was extended in THIS call.</returns>
    public static IReadOnlyList<string> EnsureDirectionSwitches(string? dataDir, PluginConfiguration? config)
    {
        var ergaenzt = new List<string>();
        if (string.IsNullOrWhiteSpace(dataDir) || config is null)
        {
            return ergaenzt;
        }

        string folder = SourceSettingsFile.DirIn(dataDir);
        string mark = Path.Combine(folder, DirectionMarkerName);
        if (File.Exists(mark))
        {
            return ergaenzt;
        }

        foreach ((SubtitleProvider provider, string key, IReadOnlyList<SourceField> schema) in DirectionPlan)
        {
            string file = SourceSettingsFile.PathIn(dataDir, key);
            if (!File.Exists(file))
            {
                // No file: the engine's default applies, and that is exactly today's value.
                continue;
            }

            SourceSettings isPresent = SourceSettingsFile.Load(dataDir, key, schema);
            if (isPresent.Problem is not null)
            {
                // A broken file is no blank — it is not overwritten (ST-27).
                continue;
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            bool fehltEtwas = false;
            foreach (KeyValuePair<string, string> paar in isPresent.Stored)
            {
                values[paar.Key] = paar.Value;
            }

            if (!isPresent.Has(SourceSwitches.UploadField)
                && schema.Any(f => f.Key == SourceSwitches.UploadField))
            {
                values[SourceSwitches.UploadField] = config.IsUploadEnabled(provider) ? "true" : "false";
                fehltEtwas = true;
            }

            if (!isPresent.Has(SourceSwitches.DownloadField)
                && schema.Any(f => f.Key == SourceSwitches.DownloadField))
            {
                values[SourceSwitches.DownloadField] = config.IsDownloadEnabled(provider) ? "true" : "false";
                fehltEtwas = true;
            }

            if (!fehltEtwas)
            {
                continue;
            }

            SourceSettingsFile.Save(dataDir, key, schema, values);
            ergaenzt.Add(key);
        }

        Directory.CreateDirectory(folder);
        SourceSettingsFile.RestrictFolderToOwner(folder);
        File.WriteAllText(mark, "directions " + SourceSettingsFile.SchemaNumber);
        SourceSettingsFile.RestrictToOwner(mark);
        return ergaenzt;
    }
    /// ST-28: the addendum for the former "SubDL only" settings. They now stand as fields
    /// in the SubDL source's file (<see cref="SubdlEngine.Declared"/>); the UI shows them in
    /// the card. The imported value is the one that applies TODAY; an already stored file is
    /// only extended by the three missing fields, otherwise it is left
    /// untouched.
    /// </summary>
    /// <param name="dataDir">The plugin's data folder (null/empty = do nothing).</param>
    /// <param name="config">The configuration of this run.</param>
    /// <returns>The keys of the sources whose file was extended in THIS call.</returns>
    public static IReadOnlyList<string> EnsureSubdlSwitches(string? dataDir, PluginConfiguration? config)
    {
        var ergaenzt = new List<string>();
        if (string.IsNullOrWhiteSpace(dataDir) || config is null)
        {
            return ergaenzt;
        }

        string folder = SourceSettingsFile.DirIn(dataDir);
        string mark = Path.Combine(folder, SubdlMarkerName);
        if (File.Exists(mark))
        {
            return ergaenzt;
        }

        string key = SubdlEngine.SourceKey;
        IReadOnlyList<SourceField> schema = SubdlEngine.Declared;
        string file = SourceSettingsFile.PathIn(dataDir, key);
        if (File.Exists(file))
        {
            SourceSettings isPresent = SourceSettingsFile.Load(dataDir, key, schema);
            if (isPresent.Problem is null)
            {
                var values = new Dictionary<string, string>(isPresent.Stored, StringComparer.Ordinal);
                bool fehltEtwas = false;
                foreach ((string field, bool value) in new[]
                {
                    (SubdlEngine.FieldUploadContinueAfterLimit, config.UploadContinueAfterLimit),
                    (SubdlEngine.FieldDownloadContinueAfterLimit, config.DownloadContinueAfterLimit),
                    (SubdlEngine.FieldAllowAiTranslatedSubs, config.AllowAiTranslatedSubs),
                })
                {
                    if (!isPresent.Has(field))
                    {
                        values[field] = value ? "true" : "false";
                        fehltEtwas = true;
                    }
                }

                if (fehltEtwas)
                {
                    SourceSettingsFile.Save(dataDir, key, schema, values);
                    ergaenzt.Add(key);
                }
            }
        }

        Directory.CreateDirectory(folder);
        SourceSettingsFile.RestrictFolderToOwner(folder);
        try
        {
            File.WriteAllText(mark, DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (IOException)
        {
        }

        return ergaenzt;
    }

    /// <summary>ST-28: this addendum's marker — its own, so that it still arrives on prod.</summary>
    public const string SubdlMarkerName = ".seed-subdl-switches-1";


    /// <summary>ST-28: the own marker of the addendum for the account password.</summary>
    public const string CredentialMarkerName = ".seed-credentials-1";

    /// <summary>
    /// ST-28: writes the account password ONCE into the file of the source that declares it and does not
    /// carry it yet — from the legacy value of the plugin configuration. Operator announcement 22.11.2026: "Subdl... Api key,
    /// email, password." Since ST-27 the page no longer writes the old credential fields; without this
    /// addendum the card would read "not set", although the run very much works with a password —
    /// the UI would lie about the credential. If there is no legacy value, nothing is written.
    /// </summary>
    /// <param name="dataDir">The plugin's data folder (null/empty = do nothing).</param>
    /// <param name="config">The configuration of this run.</param>
    /// <returns>The keys of the sources whose file was extended in THIS call.</returns>
    public static IReadOnlyList<string> EnsureCredentials(string? dataDir, PluginConfiguration? config)
    {
        var ergaenzt = new List<string>();
        if (string.IsNullOrWhiteSpace(dataDir) || config is null)
        {
            return ergaenzt;
        }

        string folder = SourceSettingsFile.DirIn(dataDir);
        string mark = Path.Combine(folder, CredentialMarkerName);
        if (File.Exists(mark))
        {
            return ergaenzt;
        }

        foreach ((SubtitleProvider provider, string key, IReadOnlyList<SourceField> schema) in DirectionPlan)
        {
            if (!schema.Any(f => f.Key == SubdlEngine.FieldPassword))
            {
                // Only the source that declares a password (today SubDL).
                continue;
            }

            string file = SourceSettingsFile.PathIn(dataDir, key);
            if (!File.Exists(file))
            {
                continue;
            }

            SourceSettings isPresent = SourceSettingsFile.Load(dataDir, key, schema);
            if (isPresent.Problem is not null)
            {
                continue;
            }

            if (isPresent.Has(SubdlEngine.FieldPassword))
            {
                continue;
            }

            string? previous = config.Password;
            if (string.IsNullOrWhiteSpace(previous))
            {
                continue;
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> paar in isPresent.Stored)
            {
                values[paar.Key] = paar.Value;
            }

            values[SubdlEngine.FieldPassword] = previous;
            SourceSettingsFile.Save(dataDir, key, schema, values);
            ergaenzt.Add(key);
        }

        Directory.CreateDirectory(folder);
        SourceSettingsFile.RestrictFolderToOwner(folder);
        File.WriteAllText(mark, "credentials " + SourceSettingsFile.SchemaNumber);
        SourceSettingsFile.RestrictToOwner(mark);
        return ergaenzt;
    }

    /// <summary>ST-29: the own marker of the addendum for packs and reporting.</summary>
    public const string CapabilityMarkerName = ".seed-badges-1";

    /// <summary>
    /// ST-29: writes the two capability switches — season pack and reporting — ONCE into the existing
    /// file of each source that declares them and does not carry them yet. Operator announcement 22.11.2026: "Badges upload
    /// /download /packs / report. Each with it's own toogle."
    /// <para>
    /// The imported value is the one that applies TODAY: packs thus far sat in the run's pack slot (SubDL
    /// always, tvsubtitles on its upload switch), reporting was on for both. The addendum changes no
    /// behaviour — it only moves the value to where it is maintained from now on. A missing or broken
    /// file is neither created nor overwritten; a stored value stays.
    /// </para>
    /// </summary>
    /// <param name="dataDir">The plugin's data folder (null/empty = do nothing).</param>
    /// <param name="config">The configuration of this run.</param>
    /// <returns>The keys of the sources whose file was extended in THIS call.</returns>
    public static IReadOnlyList<string> EnsureCapabilitySwitches(string? dataDir, PluginConfiguration? config)
    {
        var ergaenzt = new List<string>();
        if (string.IsNullOrWhiteSpace(dataDir) || config is null)
        {
            return ergaenzt;
        }

        string folder = SourceSettingsFile.DirIn(dataDir);
        string mark = Path.Combine(folder, CapabilityMarkerName);
        if (File.Exists(mark))
        {
            return ergaenzt;
        }

        foreach ((SubtitleProvider provider, string key, IReadOnlyList<SourceField> schema) in DirectionPlan)
        {
            string file = SourceSettingsFile.PathIn(dataDir, key);
            if (!File.Exists(file))
            {
                continue;
            }

            SourceSettings isPresent = SourceSettingsFile.Load(dataDir, key, schema);
            if (isPresent.Problem is not null)
            {
                continue;
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> paar in isPresent.Stored)
            {
                values[paar.Key] = paar.Value;
            }

            bool fehltEtwas = false;

            if (!isPresent.Has(SourceSwitches.PacksField)
                && schema.Any(f => f.Key == SourceSwitches.PacksField))
            {
                // Before ST-29 SubDL always sat in the pack slot, tvsubtitles only on its upload switch
                // (SR-05/TM-14) — exactly that state is imported.
                bool imSlot = provider == SubtitleProvider.Subdl
                    || config.IsUploadEnabled(SubtitleProvider.TvSubtitles);
                values[SourceSwitches.PacksField] = imSlot ? "true" : "false";
                fehltEtwas = true;
            }

            if (!isPresent.Has(SourceSwitches.ReportField)
                && schema.Any(f => f.Key == SourceSwitches.ReportField))
            {
                values[SourceSwitches.ReportField] = "true";
                fehltEtwas = true;
            }

            if (!fehltEtwas)
            {
                continue;
            }

            SourceSettingsFile.Save(dataDir, key, schema, values);
            ergaenzt.Add(key);
        }

        Directory.CreateDirectory(folder);
        SourceSettingsFile.RestrictFolderToOwner(folder);
        File.WriteAllText(mark, "badges " + SourceSettingsFile.SchemaNumber);
        SourceSettingsFile.RestrictToOwner(mark);
        return ergaenzt;
    }

    /// ST-28: which source carries which key and which switch it declares — the basis of the
    /// addendum. The mapping stands here because <see cref="SourceSwitches"/> already holds
    /// it.
    /// </summary>
    private static readonly (SubtitleProvider Provider, string Key, IReadOnlyList<SourceField> Schema)[] DirectionPlan =
    {
        (SubtitleProvider.Subdl, SubdlEngine.SourceKey, SubdlEngine.Declared),
        (SubtitleProvider.TvSubtitles, TvstEngine.SourceKey, TvstEngine.Declared),
        (SubtitleProvider.MovieSubtitles, MsubEngine.SourceKey, MsubEngine.Declared),
    };
}
