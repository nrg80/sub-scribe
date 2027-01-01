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
/// TM-13 (operator order 15.11.2026: "Reup and cross-contamination shall be prevented. So also
/// purely reup from tvst to tvst. No reup from subdl to subdl"): which sources may still take THIS
/// subtitle, decided in ONE place.
/// <para>
/// Two independent reasons can block a source, and both are answered PER SOURCE:
/// </para>
/// <list type="bullet">
/// <item><description>its switch is off, or the provenance is KNOWN (TM-12 tightened: a
/// download goes up nowhere — neither back to its own source nor to the other);</description></item>
/// <item><description>this source ALREADY has the subtitle — its own mark sits in the inventory
/// (TM-12). A reup to the same source is as unwanted as cross-contamination.</description></item>
/// </list>
/// <para>
/// ST-45 (statement 23.11.2026: "One rule instead of 3 is better. It is more about formulating the code
/// so that it also works with a fourth, fifth, etc... endpoint"): the gate no longer
/// enumerates sources. It gets a list of <see cref="UploadTarget"/> and walks it; the one rule stands
/// in <see cref="Provenance.MayUpload"/> and applies to every target alike. Whoever builds the list
/// asks the registry (<see cref="TargetsFrom"/>) — a fourth engine hanging there is thereby
/// in without a change to this gate.
/// </para>
/// </summary>
public static class UploadGate
{
    /// <summary>
    /// ST-45: the decision over an arbitrarily long source list. Per target the same two questions
    /// (switch on? mark already there?) and the same one provenance rule.
    /// </summary>
    /// <param name="origin">The provenance as it stands in the inventory (null/empty = unknown).</param>
    /// <param name="targets">The sources of this run, in question order.</param>
    /// <returns>Which sources may, and why none may.</returns>
    public static UploadGateResult Decide(string? origin, IReadOnlyList<UploadTarget> targets)
    {
        // ST-45: the provenance is asked ONCE, not per target — it does not depend on the target.
        // After that only its switch and its mark decide per source.
        var herkunftErlaubt = Provenance.MayUpload(origin);

        var pendingList = new List<UploadTarget>();
        var darf = new List<string>();
        foreach (var target in targets)
        {
            if (!target.SwitchedOn)
            {
                continue;
            }

            pendingList.Add(target);
            if (herkunftErlaubt && !target.AlreadyThere)
            {
                darf.Add(target.Key);
            }
        }

        if (darf.Count > 0)
        {
            return new UploadGateResult(darf, null);
        }

        // No source may: the provenance names the reason when it knows it (TM-13 — a known
        // provenance blocks ALL sources, not only the foreign one).
        if (!herkunftErlaubt)
        {
            return new UploadGateResult(
                Array.Empty<string>(), Provenance.OriginBlockedReason(origin) ?? "no-upload-source");
        }

        if (pendingList.Count == 0)
        {
            return new UploadGateResult(Array.Empty<string>(), "no-upload-source");
        }

        // Otherwise the open sources already have the text — only they are named, because a
        // switched-off source is not "already uploaded" but off.
        return new UploadGateResult(
            Array.Empty<string>(), "already-uploaded:" + string.Join("+", pendingList.Select(target => target.Key)));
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
    /// <returns>The same verdict as <see cref="Decide(string?, IReadOnlyList{UploadTarget})"/>.</returns>
    public static UploadGateResult Decide(
        bool subdlSwitch, bool tvSubtitlesSwitch, string? origin, bool subdlAlready, bool tvSubtitlesAlready,
        bool movieSubtitlesSwitch, bool movieSubtitlesAlready)
        => Decide(
            origin,
            new[]
            {
                new UploadTarget(Provenance.Name(SubtitleProvider.Subdl), subdlSwitch, subdlAlready),
                new UploadTarget(Provenance.Name(SubtitleProvider.TvSubtitles), tvSubtitlesSwitch, tvSubtitlesAlready),
                new UploadTarget(Provenance.Name(SubtitleProvider.MovieSubtitles), movieSubtitlesSwitch, movieSubtitlesAlready),
            });

    /// <summary>
    /// TM-14: may THIS source take part in this run? The chain reads its answer here instead of asking
    /// three fields — a fourth provider thereby needs no line in the chain.
    /// </summary>
    /// <param name="result">The verdict of <see cref="Decide(string?, IReadOnlyList{UploadTarget})"/>.</param>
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
/// and it needs no more so that another source runs along without a change.
/// </summary>
/// <param name="Key">The source key (for instance <c>subdl</c>).</param>
/// <param name="SwitchedOn">Is the upload of this source open?</param>
/// <param name="AlreadyThere">Does this source already have the text?</param>
public readonly record struct UploadTarget(string Key, bool SwitchedOn, bool AlreadyThere);

/// <summary>
/// TM-13/ST-45: the result of <see cref="UploadGate.Decide(string?, IReadOnlyList{UploadTarget})"/>.
/// </summary>
/// <param name="Allowed">The sources that may take the text — empty means: none.</param>
/// <param name="SkipReason">Why no source may, or null when at least one may.</param>
public readonly record struct UploadGateResult(IReadOnlyList<string> Allowed, string? SkipReason)
{
    /// <summary>Gets TM-14: how many sources may take it — 0 means "nothing runs".</summary>
    public int AllowedCount => Allowed.Count;

    /// <summary>Gets TM-13: may it go to SubDL?</summary>
    public bool Subdl => Allowed.Contains("subdl", StringComparer.Ordinal);

    /// <summary>Gets TM-13: may it go to tvsubtitles.net?</summary>
    public bool TvSubtitles => Allowed.Contains("tvsubtitles", StringComparer.Ordinal);

    /// <summary>Gets TM-14: may it go to moviesubtitles.org?</summary>
    public bool MovieSubtitles => Allowed.Contains("moviesubtitles", StringComparer.Ordinal);
}
