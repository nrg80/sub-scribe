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
using System.Linq;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Sources;

namespace Jellyfin.Plugin.SubScribe.Api.Endpoints;

/// <summary>
/// TM-12/TM-13: which sources may still take THIS subtitle, decided in ONE place.
/// <para>
/// Two independent reasons can block a source, and both are answered PER SOURCE:
/// </para>
/// <list type="bullet">
/// <item><description>the provenance (TM-12). With the relaxed reup-protection switch off, a KNOWN
/// origin blocks every target. With the switch on, a fitted subtitle (slot 01-49) from a known
/// origin may be uploaded to any OTHER source; the same source and untouched originals stay
/// blocked. Unknown provenance is allowed everywhere.</description></item>
/// <item><description>this source ALREADY has the subtitle — its own mark sits in the inventory
/// (TM-13). A reup to the same source is as unwanted as cross-contamination.</description></item>
/// </list>
/// <para>
/// ST-45 (statement 23.11.2026: "One rule instead of 3 is better. It is more about formulating the code
/// clearer than about new behaviour"): the gate no longer enumerates sources. It gets a list of
/// <see cref="UploadTarget"/> and walks it; the one rule stands in <see cref="UploadGate.Decide"/>.
/// Whoever builds the list asks the registry (<see cref="TargetsFrom"/>) — a fourth engine hanging
/// there is thereby included without a change to this gate.
/// </para>
/// </summary>
public static class UploadGate
{
    /// <summary>
    /// ST-45: the decision over an arbitrarily long source list. Per target the same questions
    /// (switch on? mark already there?) and the same provenance rule.
    /// </summary>
    /// <param name="origin">The provenance as it stands in the inventory (null/empty = unknown).</param>
    /// <param name="targets">The sources of this run, in question order.</param>
    /// <param name="relaxedReupProtection">
    /// TM-12 (operator decision 02.01.2027): when true, fitted subtitles from a known origin may be
    /// uploaded to other sources; same-source reup and originals stay blocked.
    /// </param>
    /// <param name="isFitted">
    /// True when the candidate is a fitted subtitle (slot 01-49 or an embedded/already-good track).
    /// Original sidecars (slot 51-99) are not fitted and stay blocked even when relaxed is on.
    /// </param>
    /// <returns>Which sources may, and why none may.</returns>
    public static UploadGateResult Decide(
        string? origin,
        IReadOnlyList<UploadTarget> targets,
        bool relaxedReupProtection = false,
        bool isFitted = true)
    {
        var pendingList = new List<UploadTarget>();
        var may = new List<string>();
        var reasons = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var target in targets)
        {
            if (!target.SwitchedOn)
            {
                continue;
            }

            pendingList.Add(target);

            if (target.AlreadyThere)
            {
                reasons[target.Key] = "already-uploaded:" + target.Key;
                continue;
            }

            var allowed = MayUploadToTarget(origin, target.Key, relaxedReupProtection, isFitted);
            if (!allowed.Ok)
            {
                reasons[target.Key] = allowed.Reason;
                continue;
            }

            may.Add(target.Key);
        }

        if (may.Count > 0)
        {
            return new UploadGateResult(may, null, reasons);
        }

        // No source may: build a single skip reason from the pending targets.
        return new UploadGateResult(
            Array.Empty<string>(),
            BuildSkipReason(origin, pendingList, relaxedReupProtection, isFitted),
            reasons);
    }

    private static (bool Ok, string Reason) MayUploadToTarget(
        string? origin, string targetKey, bool relaxedReupProtection, bool isFitted)
    {
        // Unknown provenance: allowed — a hand copy, embedded track or old row says nothing.
        if (string.IsNullOrEmpty(origin))
        {
            return (true, string.Empty);
        }

        // Strict mode: known origin blocks every target.
        if (!relaxedReupProtection)
        {
            return (false, Provenance.OriginBlockedReason(origin) ?? "origin-blocked");
        }

        // Relaxed mode: originals (slot 51-99) are never cross-published.
        if (!isFitted)
        {
            return (false, Provenance.NotFittedReason());
        }

        // Relaxed mode + fitted: same source stays forbidden, other sources are allowed.
        if (IsSameSource(origin, targetKey))
        {
            return (false, Provenance.SameSourceReason(origin, targetKey));
        }

        return (true, string.Empty);
    }

    private static bool IsSameSource(string origin, string targetKey)
        => string.Equals(origin, targetKey, StringComparison.OrdinalIgnoreCase);

    private static string BuildSkipReason(
        string? origin,
        List<UploadTarget> pendingList,
        bool relaxedReupProtection,
        bool isFitted)
    {
        if (pendingList.Count == 0)
        {
            return "no-upload-source";
        }

        if (string.IsNullOrEmpty(origin))
        {
            // Unknown provenance: the only thing that can block is an existing mark.
            return "already-uploaded:" + string.Join("+", pendingList.Select(t => t.Key));
        }

        if (!relaxedReupProtection)
        {
            return Provenance.OriginBlockedReason(origin) ?? "origin-blocked";
        }

        if (!isFitted)
        {
            return Provenance.NotFittedReason();
        }

        var sameSource = pendingList.FirstOrDefault(t => IsSameSource(origin, t.Key));
        if (sameSource.Key is not null)
        {
            return Provenance.SameSourceReason(origin, sameSource.Key);
        }

        // No same-source target in the pending list: everything else is already there.
        return "already-uploaded:" + string.Join("+", pendingList.Select(t => t.Key));
    }

    /// <summary>
    /// TM-14/ST-45: the targets of this run — from the REGISTRY, not from an enumeration in the gate.
    /// <para>
    /// Per engine: can it upload at all, does it carry this media kind (the source says so
    /// itself, ST-29), is its switch open, does it already have the text. A fourth engine that
    /// builds the registry appears here automatically.
    /// </para>
    /// </summary>
    /// <param name="sources">The registry of this run.</param>
    /// <param name="isSeries">Is the media kind a series?</param>
    /// <param name="switchedOn">The upload switch of this source (key).</param>
    /// <param name="alreadyThere">Does this source already have the text (key)?</param>
    /// <param name="alsoTakes">Further condition of the caller, such as the language (key).</param>
    /// <returns>The targets in question order.</returns>
    public static IReadOnlyList<UploadTarget> TargetsFrom(
        SourceRegistry sources,
        bool isSeries,
        Func<string, bool> switchedOn,
        Func<string, bool> alreadyThere,
        Func<string, bool>? alsoTakes = null)
    {
        var targets = new List<UploadTarget>();
        foreach (var engine in sources.Engines)
        {
            var capable = engine.Capabilities;
            if (!capable.CanUpload)
            {
                continue;
            }

            // ST-29: the media kind is a report of the source, not a name comparison.
            if (isSeries ? !capable.ServesSeries : !capable.ServesMovies)
            {
                continue;
            }

            var key = capable.Key;
            var an = switchedOn(key) && (alsoTakes is null || alsoTakes(key));
            targets.Add(new UploadTarget(key, an, alreadyThere(key)));
        }

        return targets;
    }

    /// <summary>
    /// TM-13/TM-14: the old form with the three fixed sources. It translates itself into the generic
    /// list and contains no rule itself; new callers build their targets with <see cref="TargetsFrom"/>.
    /// </summary>
    /// <param name="subdlSwitch">Is the upload switch of SubDL open?</param>
    /// <param name="tvSubtitlesSwitch">Is the one of tvsubtitles.net open?</param>
    /// <param name="origin">The provenance.</param>
    /// <param name="subdlAlready">Does SubDL already have the text?</param>
    /// <param name="tvSubtitlesAlready">Does tvsubtitles.net already have it?</param>
    /// <param name="movieSubtitlesSwitch">Is the one of moviesubtitles.org open?</param>
    /// <param name="movieSubtitlesAlready">Does moviesubtitles.org already have it?</param>
    /// <param name="relaxedReupProtection">TM-12: relaxed reup-protection switch.</param>
    /// <param name="isFitted">True when the candidate is a fitted subtitle (not an original sidecar).</param>
    /// <returns>The same verdict as <see cref="Decide(string?, IReadOnlyList{UploadTarget}, bool, bool)"/>.</returns>
    public static UploadGateResult Decide(
        bool subdlSwitch, bool tvSubtitlesSwitch, string? origin, bool subdlAlready, bool tvSubtitlesAlready,
        bool movieSubtitlesSwitch, bool movieSubtitlesAlready,
        bool relaxedReupProtection = false,
        bool isFitted = true)
        => Decide(
            origin,
            new[]
            {
                new UploadTarget(Provenance.Name(SubtitleProvider.Subdl), subdlSwitch, subdlAlready),
                new UploadTarget(Provenance.Name(SubtitleProvider.TvSubtitles), tvSubtitlesSwitch, tvSubtitlesAlready),
                new UploadTarget(Provenance.Name(SubtitleProvider.MovieSubtitles), movieSubtitlesSwitch, movieSubtitlesAlready),
            },
            relaxedReupProtection,
            isFitted);

    /// <summary>
    /// TM-14: may THIS source take part in this run? The chain reads its answer here instead of asking
    /// three fields — a fourth provider thereby needs no line in the chain.
    /// </summary>
    /// <param name="result">The verdict of <see cref="Decide(string?, IReadOnlyList{UploadTarget}, bool, bool)"/>.</param>
    /// <param name="provider">The source that is asked.</param>
    /// <returns>True when this source may take the subtitle.</returns>
    public static bool May(this UploadGateResult result, SubtitleProvider provider)
        => result.May(Provenance.Name(provider));

    /// <summary>
    /// ST-45: the same question with the source key — that is the form that works without
    /// an enumeration.
    /// </summary>
    /// <param name="result">The verdict.</param>
    /// <param name="key">The source key.</param>
    /// <returns>True when this source may.</returns>
    public static bool May(this UploadGateResult result, string key)
        => result.Allowed.Contains(key, StringComparer.Ordinal);
}

/// <summary>
/// ST-45: a source as the gate asks it — key, switch, mark. The gate knows no more,
/// and it needs no more so that another source runs without a change.
/// </summary>
/// <param name="Key">The source key (for instance <c>subdl</c>).</param>
/// <param name="SwitchedOn">Is the upload of this source open?</param>
/// <param name="AlreadyThere">Does this source already have the text?</param>
public readonly record struct UploadTarget(string Key, bool SwitchedOn, bool AlreadyThere);

/// <summary>
/// TM-13/ST-45: the result of <see cref="UploadGate.Decide(string?, IReadOnlyList{UploadTarget}, bool, bool)"/>.
/// </summary>
/// <param name="Allowed">The sources that may take the text — empty means: none.</param>
/// <param name="SkipReason">Why no source may, or null when at least one may.</param>
/// <param name="Reasons">Per target reason when the target is blocked; null when every target may.</param>
public readonly record struct UploadGateResult(
    IReadOnlyList<string> Allowed,
    string? SkipReason,
    IReadOnlyDictionary<string, string>? Reasons = null)
{
    /// <summary>Gets TM-14: how many sources may take it — 0 means "nothing runs".</summary>
    public int AllowedCount => Allowed.Count;

    /// <summary>Gets TM-13: may it go to SubDL?</summary>
    public bool Subdl => Allowed.Contains("subdl", StringComparer.Ordinal);

    /// <summary>Gets TM-13: may it go to tvsubtitles.net?</summary>
    public bool TvSubtitles => Allowed.Contains("tvsubtitles", StringComparer.Ordinal);

    /// <summary>Gets TM-14: may it go to moviesubtitles.org?</summary>
    public bool MovieSubtitles => Allowed.Contains("moviesubtitles", StringComparer.Ordinal);

    /// <summary>
    /// TM-13 (operator decision 02.01.2027): the reason this specific target was skipped.
    /// Falls back to the aggregate skip reason when no per-target reason was recorded.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <returns>The reason line.</returns>
    public string ReasonFor(string key)
    {
        if (Reasons is not null && Reasons.TryGetValue(key, out var reason))
        {
            return reason;
        }

        return SkipReason ?? "no-upload-source";
    }
}
