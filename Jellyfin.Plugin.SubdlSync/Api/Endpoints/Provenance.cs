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
/// TM-12 (operator order 15.11.2026: "please prevent cross-contamination — a download from
/// tvst should not be uploaded to subdl and vice versa"): the provenance of a subtitle — which
/// source it came from — and the rule that keeps sources apart.
/// <para>
/// The store carries the provenance per subtitle (<c>Origin</c>, <c>OriginId</c>, schema 10). It is the
/// only place the fact survives: the file on disk says nothing about where it came from, and a content
/// hash names the TEXT, not its origin.
/// </para>
/// <para>
/// TM-12 (operator decision 02.01.2027): the operator can relax reup protection. With the relaxed switch
/// on, a fitted subtitle (slot 01-49) from a known origin may be uploaded to other sources; the same
/// source and untouched originals stay blocked. With the switch off, the old strict rule applies: a known
/// origin blocks every target.
/// </para>
/// </summary>
public static class Provenance
{
    /// <summary>The value written for SubDL.</summary>
    public const string Subdl = "subdl";

    /// <summary>The value written for tvsubtitles.net.</summary>
    public const string TvSubtitles = "tvsubtitles";

    /// <summary>
    /// TM-14: the value written for moviesubtitles.org — the third source, films only.
    /// </summary>
    public const string MovieSubtitles = "moviesubtitles";

    /// <summary>
    /// The fourth source: opensubtitles.com. The same value as its engine key
    /// (<c>Sources.Os.OsEngine.SourceKey</c>) — the registry is asked by this name, and two
    /// spellings for one source would be a special case at every call site.
    /// </summary>
    public const string OpenSubtitles = "os";

    /// <summary>
    /// The fifth source: subsource.net. The same value as its engine key
    /// (<c>Sources.Subsource.SubsourceEngine.SourceKey</c>) — the registry is asked by this
    /// name.
    /// <para>
    /// Unlike <see cref="OpenSubtitles"/> it needs NO special case in
    /// <see cref="Parse"/>: its enumeration value is mapped onto exactly this name via
    /// <c>SourceSwitches.KeyOf</c>, and the loop therefore finds it by itself.
    /// </para>
    /// </summary>
    public const string Subsource = "subsource";

    /// <summary>
    /// SR-29: the ninth source, addic7ed.com. The same value as its engine key
    /// (<c>Sources.Addic7ed.Addic7edEngine.SourceKey</c>).
    /// <para>
    /// Like <see cref="Subsource"/> it needs NO special case in <see cref="Parse"/>: the enumeration
    /// value is mapped onto exactly this name via <c>SourceSwitches.KeyOf</c>, and the loop finds it by
    /// itself. The constant stands here so that a reader sees which names this build knows, and so that
    /// the rows of the store have a word for it.
    /// </para>
    /// </summary>
    public const string Addic7ed = "addic7ed";

    /// <summary>
    /// TM-12: the store value for a source.
    /// </summary>
    /// <param name="provider">The source.</param>
    /// <returns>The value the store keeps.</returns>
    public static string Name(SubtitleProvider provider)
    {
        // CF-23: the value is the source's SEAT — key and stored name are the same.
        // That means there is no second table that would have to be updated for a fifth source.
        // The fallback stays SubDL: that was the first value in the store, and an enumeration value
        // this build does not know does not get a foreign name lent to it.
        return Sources.SourceRegistry.Seat(Sources.SourceSwitches.KeyOf(provider))?.Key ?? Subdl;
    }

    /// <summary>
    /// TM-12: the source a stored value names, or null when the row does not say.
    /// </summary>
    /// <param name="origin">The stored value.</param>
    /// <returns>The source, or null.</returns>
    public static SubtitleProvider? Parse(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
        {
            return null;
        }

        string value = origin.Trim();

        // CF-23: what is searched for is the enumeration value whose KEY matches the stored name.
        // The one exception is the fourth source: its stored name (<c>os</c>) is not the name
        // of its enumeration value — it therefore stands here as the only special case, until step B
        // removes the enumeration from the store entirely.
        if (string.Equals(value, OpenSubtitles, StringComparison.OrdinalIgnoreCase))
        {
            return SubtitleProvider.OpenSubtitles;
        }

        foreach (SubtitleProvider currentCandidate in Enum.GetValues<SubtitleProvider>())
        {
            if (currentCandidate != SubtitleProvider.OpenSubtitles
                && string.Equals(Sources.SourceSwitches.KeyOf(currentCandidate), value, StringComparison.OrdinalIgnoreCase))
            {
                return currentCandidate;
            }
        }

        // Unknown values are skipped, not guessed.
        return null;
    }

    /// <summary>
    /// TM-12 (tightened by operator instruction 15.11.2026: "provenance subdl: never back to subdl, never
    /// to tvst"): may this subtitle go to that source?
    /// <para>
    /// UNKNOWN provenance is allowed everywhere — a hand copy, an embedded track or an old
    /// row says nothing about where the text comes from, and rejecting it would mean no longer
    /// publishing the operator's own files. A KNOWN provenance is allowed NOWHERE any more: what was
    /// downloaded from SubDL goes neither back to SubDL (reup) nor to tvsubtitles.net
    /// (cross-contamination), and a tvst download just as little in either direction.
    /// A download is a find, not an own candidate — it is not published.
    /// </para>
    /// <para>
    /// The parameter <paramref name="target"/> stays in the signature because every caller asks the question PER
    /// SOURCE and the reason is named per source in the log; since the tightening the answer
    /// depends only on the provenance.
    /// </para>
    /// </summary>
    /// <param name="origin">The stored provenance (null/empty = not known).</param>
    /// <param name="target">The source that would take the upload.</param>
    /// <returns>True when the upload may go there.</returns>
    /// <summary>
    /// ST-45: the source for a key — the way the chain goes when it works through the registry
    /// and has only the key. Unknown yields null (then the caller asks on).
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <returns>The source, or null.</returns>
    public static SubtitleProvider? Provider(string? key) => Parse(key);

    /// <summary>
    /// TM-12: the strict rule — a known provenance blocks ALL targets. This is the behaviour when
    /// relaxed reup protection is OFF. Unknown provenance is allowed everywhere.
    /// </summary>
    /// <param name="origin">The stored provenance (null/empty = not known).</param>
    /// <returns>True when a subtitle of unknown provenance may be uploaded at all.</returns>
    public static bool MayUpload(string? origin) => Parse(origin) is null;

    /// <summary>
    /// TM-13: the sentence with which a blocked provenance appears in the log — it names WHERE the text comes from and
    /// why it no longer goes up anywhere. <c>null</c> when the provenance is unknown (then nothing blocks).
    /// </summary>
    /// <param name="origin">The stored provenance (null/empty = not known).</param>
    /// <returns>The sentence for the log, or null.</returns>
    public static string? OriginBlockedReason(string? origin)
        => Parse(origin) is { } known
            ? "origin:" + Name(known) + " — downloaded there, never uploaded"
            : null;

    /// <summary>
    /// TM-13 (operator decision 02.01.2027): the reason a target equal to the origin is skipped
    /// when relaxed reup protection is on — same-source reup stays forbidden.
    /// </summary>
    /// <param name="origin">The provenance source.</param>
    /// <param name="targetKey">The target source key.</param>
    /// <returns>The reason line.</returns>
    public static string SameSourceReason(string origin, string targetKey)
        => "same-source:" + targetKey + " (came from " + origin + ")";

    /// <summary>
    /// TM-13 (operator decision 02.01.2027): the reason an original (slot 51-99, not fitted) is
    /// skipped for cross-source upload when relaxed reup protection is on.
    /// </summary>
    /// <returns>The reason line.</returns>
    public static string NotFittedReason()
        => "not-fitted";

    /// <summary>
    /// TM-12 (operator decision 15.11.2026: "but then we assign an upload id"): an upload always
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
    /// TM-12: true when a stored upload id is one of ours (minted), not the site's.
    /// </summary>
    /// <param name="uploadId">The stored value.</param>
    /// <returns>True for a minted id.</returns>
    public static bool IsOwnUploadId(string? uploadId) =>
        uploadId is not null && uploadId.StartsWith("own:", StringComparison.Ordinal);

    /// <summary>
    /// TM-12: the sentence a refused cross-source upload is logged with — the same wording in the log
    /// and in the store's reason, so a looked-up row explains itself.
    /// </summary>
    /// <param name="origin">The stored provenance.</param>
    /// <param name="target">The source that was refused.</param>
    /// <returns>The reason line.</returns>
    public static string CrossSourceReason(string origin, SubtitleProvider target) =>
        "cross-source: subtitle came from " + origin + ", not uploading it to " + Name(target);
}
