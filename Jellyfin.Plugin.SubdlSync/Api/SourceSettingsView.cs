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
using Jellyfin.Plugin.SubScribe.Sources;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.SubScribe.Configuration;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>F-M683: a declared field, exactly as the endpoint delivers it.</summary>
/// <param name="Key">The stable key (storage name).</param>
/// <param name="Label">The German label.</param>
/// <param name="Kind">The kind (text, secret, number, switch, choice, url).</param>
/// <param name="Required">Is the field mandatory?</param>
/// <param name="Help">The help text, or null.</param>
/// <param name="Default">The default — for a secret ALWAYS null.</param>
/// <param name="Value">The effective value — for a secret ALWAYS null.</param>
/// <param name="Gesetzt">Is a value stored? (For a secret the ONLY statement about its content.)</param>
/// <param name="Min">Lower bound of a number, or null.</param>
/// <param name="Max">Upper bound of a number, or null.</param>
/// <param name="Options">The choices of a selection.</param>
/// <param name="VisibleWhen">The condition under which the field is visible, or null.</param>
public sealed record SourceFieldView(
    string Key,
    string Label,
    string Kind,
    bool Required,
    string? Help,
    string? Default,
    string? Value,
    bool Gesetzt,
    double? Min,
    double? Max,
    IReadOnlyList<string> Options,
    SourceFieldVisibility? VisibleWhen,
    string? Group,
    string? HelpUrl,
    string? HelpLink);

/// <summary>F-M683: the pacing limits of a source, as it states them itself.</summary>
/// <param name="UploadsPerHour">Submissions per hour, 0 when the source states none.</param>
/// <param name="MinCallPauseSeconds">Minimum gap, 0 when none is known.</param>
public sealed record SourcePaceView(int UploadsPerHour, double MinCallPauseSeconds);

/// <summary>
/// F-M683: the capabilities of a source as <see cref="SourceCapabilities"/> keeps them today — without the
/// language bridge as a function, but with its results for the languages the run uses.
/// </summary>
/// <param name="CanUpload">Does the source accept own subtitles?</param>
/// <param name="ProFeatures">F-M1143: what only a paid key reaches ("upload", "sync", …) — empty for a
/// source that names none.</param>
/// <param name="CanReport">Does it have a report path?</param>
/// <param name="CanHearingImpaired">Does it separate the HI version?</param>
/// <param name="CanOfferSeasonPacks">Can it accept containers at all?</param>
/// <param name="CanSeasonPacks">Does it stand in the pack slot in THIS run?</param>
/// <param name="CanCreateTitle">Does it create a missing title itself?</param>
/// <param name="CanQuota">Does it keep a quota?</param>
/// <param name="SearchesByImdb">Does it search via IMDb?</param>
/// <param name="SearchesByTmdb">Does it search via TMDb?</param>
/// <param name="SearchesByName">Does it search via the name?</param>
/// <param name="SearchesByHash">Does it search via the content hash?</param>
/// <param name="Pace">Its pacing limits.</param>
/// <param name="Languages">Its language bridge for DEU, ENG, FRA and SPA (ISO → source code, null = does not know it).</param>
public sealed record SourceCapabilityView(
    bool CanUpload,
    IReadOnlyList<string> ProFeatures,
    bool CanReport,
    bool CanHearingImpaired,
    bool CanOfferSeasonPacks,
    bool CanSeasonPacks,
    bool CanCreateTitle,
    bool CanQuota,

    /// <summary>F-M696: does the source serve TV series?</summary>
    bool ServesSeries,

    /// <summary>F-M696: does the source serve movies?</summary>
    bool ServesMovies,
    bool SearchesByImdb,
    bool SearchesByTmdb,
    bool SearchesByName,
    bool SearchesByHash,
    SourcePaceView Pace,
    IReadOnlyDictionary<string, string?> Languages);

/// <summary>F-M683: ONE source, exactly as the endpoint delivers it.</summary>
/// <param name="Key">The source key.</param>
/// <param name="DisplayName">The display name.</param>
/// <param name="Configured">May this source run along? (False with a broken file or a missing mandatory field.)</param>
/// <param name="Hint">The plain-text hint why it is not configured — or null.</param>
/// <param name="File">The file of this source, relative to the data folder.</param>
/// <param name="Capabilities">Its capabilities.</param>
/// <param name="Fields">Its declared fields in declaration order, with the current values.</param>
/// <param name="Counters">
/// F-M684: what THIS source has done in running operation — jobs, fetches, pages, failures by
/// kind, last success and last failure including the reason. The numbers live in memory and are stored
/// nowhere; they arise where things happen, not from reading a log.
/// </param>
public sealed record SourceEntryView(
    string Key,
    string DisplayName,

    // F-M746 (operator wish 25.11.2026: "We could introduce abbreviations for the tabs SubDL, tvst, mst"):
    // the tab carries the source's abbreviation, the card header continues to carry the full name. It comes from
    // the source's capabilities (SourceCapabilities.Tab), not from a list in the page.
    string TabName,
    bool Configured,

    // F-M708 (operator finding 22.11.2026: "The on under change order never goes off"): the indicator of the
    // order showed "configured" — that is, only whether the file is complete. Whoever switches both directions
    // of a source off still reads the file as complete, and the indicator stayed on "on".
    // "Participates" is the right statement: configured AND at least one direction open.
    bool Participates,
    string? Hint,
    string? File,
    SourceCapabilityView Capabilities,
    IReadOnlyList<SourceFieldView> Fields,
    SourceCountersView Counters);

/// <summary>F-M683: the result of a write.</summary>
/// <param name="Ok">Was it saved?</param>
/// <param name="Error">The reason why not, or null.</param>
/// <param name="UnknownFields">The rejected, unknown fields.</param>
/// <param name="Written">The fields actually written.</param>
/// <param name="Entry">The state of the source after the write (null on an error).</param>
public sealed record SourceSaveResult(
    bool Ok,
    string? Error,
    IReadOnlyList<string> UnknownFields,
    IReadOnlyList<string> Written,
    SourceEntryView? Entry);

/// <summary>
/// F-M683: the response shape of the settings endpoint — a pure computation over registry and file,
/// so that it is testable without HTTP (the same separation as with the endpoint adapters: the controller
/// stays a thin shell).
/// <para>
/// TWO RULES THAT STAND HERE AND NOWHERE ELSE:
/// </para>
/// <para>
/// (1) <b>A secret never leaves the plugin.</b> For a secret field, <c>wert</c> and
/// <c>vorgabe</c> are always null; only <c>gesetzt</c> is answered. That holds for the read AND the
/// write path — the response to a write does not show the value either.
/// </para>
/// <para>
/// (2) <b>Exactly one file is written.</b> <see cref="Save"/> reads the file of the named
/// source, merges the passed fields over it and writes it back. No other path is
/// touched — the other sources notice nothing of a write.
/// </para>
/// </summary>
public static class SourceSettingsView
{
    /// <summary>F-M683: the languages for which the capabilities deliver the language bridge.</summary>
    private static readonly string[] BridgeLanguages = { "DEU", "ENG", "FRA", "SPA" };

    /// <summary>F-M683: all sources of the registry, in query order, with fields and values.</summary>
    /// <param name="registry">The built registry.</param>
    /// <param name="dataDir">The plugin's data folder.</param>
    /// <returns>One entry per source.</returns>
    public static IReadOnlyList<SourceEntryView> Build(SourceRegistry registry, string? dataDir)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return registry.Engines.Select(e => Entry(registry, e, dataDir)).ToList();
    }

    /// <summary>
    /// F-M683: saves the passed fields of EXACTLY ONE source. Empty secret fields mean
    /// "leave unchanged", unknown fields are rejected, and the mandatory fields are checked against the
    /// state AFTER the write.
    /// </summary>
    /// <param name="registry">The built registry.</param>
    /// <param name="dataDir">The plugin's data folder.</param>
    /// <param name="key">The source.</param>
    /// <param name="updates">Field name → value; null means "nothing passed".</param>
    /// <param name="logger">
    /// F-M684: the logger that reports a REJECTION. Until F-M683 a rejected input was visible only in the
    /// endpoint's response — the log said nothing, and an operator who believed a setting was
    /// "saved" had no evidence. What is reported is the reason, never the value.
    /// </param>
    /// <returns>The result together with the new state.</returns>
    public static SourceSaveResult Save(
        SourceRegistry registry,
        string? dataDir,
        string key,
        IReadOnlyDictionary<string, string?>? updates,
        ILogger? logger = null,
        LogLevelMode? mode = null)
    {
        ArgumentNullException.ThrowIfNull(registry);

        ISourceEngine? engine = registry.ByKey(key);
        if (engine is null)
        {
            return Fail("unbekannte Quelle '" + (key ?? string.Empty) + "'", key, logger);
        }

        if (string.IsNullOrWhiteSpace(dataDir))
        {
            return Fail("no data folder — nothing can be stored", key, logger);
        }

        IReadOnlyList<SourceField> schema = engine.Fields;
        var unknown = (updates ?? new Dictionary<string, string?>())
            .Keys
            .Where(name => schema.All(f => !string.Equals(f.Key, name, StringComparison.Ordinal)))
            .ToList();
        if (unknown.Count > 0)
        {
            return new SourceSaveResult(false, "unbekannte Felder", unknown, Array.Empty<string>(), null);
        }

        // The state that applies: what the file carries — over it the passed fields.
        SourceSettings current = SourceSettingsFile.Load(dataDir, key, schema);
        var merged = new Dictionary<string, string>(current.Stored, StringComparer.Ordinal);
        var geschrieben = new List<string>();

        // F-M819: what was explicitly cleared in THIS call. A mandatory field that the operator
        // is deleting right now is therefore not "missing" but "gone" — the source then shows as not
        // configured (`Configured: false`), and that is a valid statement, not an error.
        var geloescht = new HashSet<string>(StringComparer.Ordinal);

        foreach (KeyValuePair<string, string?> paar in updates ?? new Dictionary<string, string?>())
        {
            SourceField feld = schema.First(f => string.Equals(f.Key, paar.Key, StringComparison.Ordinal));

            // F-M819 (operator instruction 29.11.2026: "Please fix secret fields"): a secret could
            // NOT be deleted via this route — neither with `null` nor with `""`; both were
            // silently ignored (`written: []`), the old value stayed in the file.
            // Now two separate statements: `null` means "I say nothing about it" and leaves the value
            // standing; the explicitly empty text means "delete it" and removes the entry. The page
            // only ever sends a secret when something was really typed (F-M705/F-M748), so
            // an empty field cannot come from there — but for scripts and the operator the way
            // is open.
            if (feld.IsSecret && paar.Value is null)
            {
                continue;
            }

            if (feld.IsSecret && paar.Value!.Length == 0)
            {
                merged.Remove(feld.Key);
                geloescht.Add(feld.Key);
                geschrieben.Add(feld.Key);
                continue;
            }

            if (feld.Validate(paar.Value, out string clean) is { } fehler)
            {
                return Fail(fehler, key, logger);
            }

            merged[feld.Key] = clean;
            geschrieben.Add(feld.Key);
        }

        foreach (SourceField feld in schema.Where(f => f.Required && !geloescht.Contains(f.Key)))
        {
            string wert = merged.TryGetValue(feld.Key, out string? vorhanden) ? vorhanden : feld.Default;
            if (wert.Length == 0)
            {
                return Fail("Pflichtfeld '" + feld.Label + "' fehlt", key, logger);
            }
        }

        SourceSettingsFile.Save(dataDir, key, schema, merged);

        // F-M750: what was written is stated by the line itself — source, field, old -> new.
        foreach (string feldKey in geschrieben)
        {
            SourceField feld = schema.First(f => string.Equals(f.Key, feldKey, StringComparison.Ordinal));
            Configuration.SettingsChangeLog.SourceField(
                logger,
                key,
                feld,
                current.Stored.TryGetValue(feldKey, out string? vorher) ? vorher : null,
                // F-M819: a deleted field no longer stands in the state — `merged[feldKey]` threw
                // KeyNotFoundException here, and the save ended as an exception instead of as a message.
                merged.TryGetValue(feldKey, out string? nachher) ? nachher : null,
                mode);
        }

        return new SourceSaveResult(true, null, Array.Empty<string>(), geschrieben, Entry(registry, engine, dataDir));
    }

    /// <summary>
    /// F-M748: read the stored value of ONE secret field — for the duration of a press on the eye.
    /// Only a real secret field of a known source is allowed; everything else is rejected, so that this
    /// path does not become a general reading gate into the file. The value appears in no response of the list.
    /// </summary>
    /// <param name="engine">The source.</param>
    /// <param name="dataDir">The plugin's data folder.</param>
    /// <param name="fieldKey">The field key.</param>
    /// <returns>The value (null = nothing stored) and the reason, if there is none.</returns>
    public static (string? Value, string? Error) RevealSecret(ISourceEngine engine, string? dataDir, string? fieldKey)
    {
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            return (null, "no data folder — nothing to read");
        }

        SourceField? feld = engine.Fields
            .FirstOrDefault(f => string.Equals(f.Key, fieldKey, StringComparison.Ordinal));
        if (feld is null)
        {
            return (null, "unknown field '" + (fieldKey ?? string.Empty) + "'");
        }

        if (!feld.IsSecret)
        {
            return (null, "'" + feld.Key + "' is not a secret field — the list already carries its value");
        }

        SourceSettings settings = SourceSettingsFile.Load(dataDir, engine.Capabilities.Key, engine.Fields);
        string wert = settings.Text(feld.Key);
        return wert.Length == 0 ? (null, "nothing stored for '" + feld.Key + "'") : (wert, null);
    }

    private static SourceEntryView Entry(SourceRegistry registry, ISourceEngine engine, string? dataDir)
    {
        string key = engine.Capabilities.Key;
        SourceSettings settings = SourceSettingsFile.Load(dataDir, key, engine.Fields);

        string? hinweis = null;
        bool eingerichtet = settings.IsConfigured;
        if (!settings.IsConfigured)
        {
            // F-M697 (operator announcement 22.11.2026: "Too much talk in sources gui description."): brief,
            // english, without lecturing. The page is English; a German sentence in the middle of the card was
            // the most conspicuous remnant of the old implementation.
            hinweis = "Not configured: " + settings.Problem + ".";
        }
        else
        {
            SourceField? fehlend = engine.Fields
                .FirstOrDefault(f => f.Required && (settings.Has(f.Key) ? settings.Text(f.Key) : f.Default).Length == 0);
            if (fehlend is not null)
            {
                eingerichtet = false;
                hinweis = "Not configured: '" + fehlend.Label + "' is empty.";
            }
        }

        // F-M708: does this source take part in the run? The file says so (switches ask the file first
        // and fall back to the legacy value) — exactly as the run decides.
        //
        // F-M899 (operator finding 04.12.2026: "why does ss still count as on?" — download of the fifth source
        // off, the order indicator green anyway): a direction may only count if the source
        // has it AT ALL. The fifth source cannot upload (`CanUpload = false`), so it never
        // writes an `uploadEnabled` into its file — the fallback "file says nothing = on" turned that into
        // a yes and kept the indicator green although both existing directions were off. The card said
        // "Download off", the order said "on": two statements about the same source.
        bool kannUpload = engine.Capabilities.CanUpload;
        bool uploadRichtung = kannUpload && (SourceSwitches.Flag(key, SourceSwitches.UploadField) ?? true);
        bool downloadRichtung = SourceSwitches.Flag(key, SourceSwitches.DownloadField) ?? true;
        bool richtung = uploadRichtung || downloadRichtung;

        return new SourceEntryView(
            key,
            engine.Capabilities.DisplayName,
            engine.Capabilities.Tab,
            eingerichtet,
            eingerichtet && richtung,
            hinweis,
            RelativeFile(key),
            Capabilities(engine.Capabilities),
            Fields(settings),
            SourceTraffic.For(key).Snapshot());
    }

    private static SourceCapabilityView Capabilities(SourceCapabilities capabilities)
    {
        var sprachen = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (string iso in BridgeLanguages)
        {
            sprachen[iso] = capabilities.Language?.ToSite(iso);
        }

        return new SourceCapabilityView(
            capabilities.CanUpload,
            capabilities.ProFeatures,
            capabilities.CanReport,
            capabilities.CanHearingImpaired,
            capabilities.CanOfferSeasonPacks,
            capabilities.CanSeasonPacks,
            capabilities.CanCreateTitle,
            capabilities.CanQuota,

            // F-M696: the kind of the source stands as a variable in the response — the flow can read it
            // instead of comparing source names, and the card writes its marker from it.
            capabilities.ServesSeries,
            capabilities.ServesMovies,
            capabilities.SearchesByImdb,
            capabilities.SearchesByTmdb,
            capabilities.SearchesByName,
            capabilities.SearchesByHash,
            new SourcePaceView(capabilities.Pace.UploadsPerHour, capabilities.Pace.MinCallPauseSeconds),
            sprachen);
    }

    private static IReadOnlyList<SourceFieldView> Fields(SourceSettings settings)
        => settings.Schema.Select(feld =>
        {
            // THE rule: a secret is not delivered — only whether one is stored.
            bool gesetzt = settings.Has(feld.Key);
            return new SourceFieldView(
                feld.Key,
                feld.Label,
                SourceField.KindName(feld.Kind),
                feld.Required,
                feld.Help,
                feld.IsSecret ? null : feld.Default,
                feld.IsSecret ? null : settings.Text(feld.Key),
                gesetzt,
                feld.Kind == SourceFieldKind.Number ? feld.Min : null,
                feld.Kind == SourceFieldKind.Number ? feld.Max : null,
                feld.Kind == SourceFieldKind.Choice ? feld.Options ?? Array.Empty<string>() : Array.Empty<string>(),
                feld.VisibleWhen,
                feld.Group,
                feld.HelpUrl,
                feld.HelpLink);
        }).ToList();

    private static string RelativeFile(string key)
        => SourceSettingsFile.FolderName + "/" + key + SourceSettingsFile.Extension;

    /// <summary>
    /// F-M684: a rejection — with a log line and a counter, so that it does not stand only in the endpoint's
    /// response. The line names source and reason, never a value.
    /// </summary>
    /// <param name="grund">The plain-text reason.</param>
    /// <param name="key">The source key.</param>
    /// <param name="logger">The logger, or null.</param>
    /// <returns>The rejecting result.</returns>
    private static SourceSaveResult Fail(string grund, string? key, ILogger? logger)
    {
        logger?.LogWarning(
            "[Sub Scribe-Q] {Source} Einstellungen abgewiesen: {Reason}",
            string.IsNullOrWhiteSpace(key) ? "?" : key,
            grund);
        SourceTraffic.For(key).CountFault(SourceFault.Rejected, grund);
        return new(false, grund, Array.Empty<string>(), Array.Empty<string>(), null);
    }
}
