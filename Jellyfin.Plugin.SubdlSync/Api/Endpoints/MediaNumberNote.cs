// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY;
// without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details.

using Jellyfin.Plugin.SubScribe.Registry;

namespace Jellyfin.Plugin.SubScribe.Api.Endpoints;

/// <summary>
/// F-M517: what a log line may say about storing a counterpart-site number.
/// <para>
/// It says HOW (via the media hash or via the path) — or honestly that nothing was written
/// and why. Before, with a missing hash it said "stored" resp. "not stored: no
/// media hash known", although the row was reachable via its path; both were a statement
/// about the way, not about the result.
/// </para>
/// <para>
/// The text stands ONCE, because the film and the series address answer the same question and two
/// copies of the same German sentence can only drift apart.
/// </para>
/// </summary>
public static class MediaNumberNote
{
    /// <summary>Written via the media hash.</summary>
    public const string ByHash = "gespeichert (über den Medien-Hash).";

    /// <summary>Written via the path, because no media hash was known.</summary>
    public const string ByPath = "gespeichert über den Pfad (kein Medien-Hash bekannt).";

    /// <summary>
    /// Nothing written: no media hash AND no unique row with this path. The number
    /// then applies only to this run.
    /// </summary>
    public const string NotStored =
        "not stored: no media hash and no unique path row in the store — the number applies to this run only.";

    /// <summary>
    /// The note for a write outcome.
    /// </summary>
    /// <param name="write">How it was written (or <see cref="MediaNumberWrite.None"/>).</param>
    /// <returns>The sentence for the log line.</returns>
    public static string Of(MediaNumberWrite write) => write switch
    {
        MediaNumberWrite.ByHash => ByHash,
        MediaNumberWrite.ByPath => ByPath,
        _ => NotStored,
    };
}
