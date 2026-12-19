// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY;
// without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details.

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// F-M517: HOW a counterpart-site number (<c>MsubMovieId</c>, <c>TvstShowId</c>) reached the media item.
/// <para>
/// The answer is part of the result, not decoration: a line that claims "stored"
/// without saying by what was the defect — the media hash is missing for a file that has no
/// OSHash entry yet (or whose file is unreadable), and then the old path silently wrote
/// nothing while the log line said "stored".
/// </para>
/// </summary>
public enum MediaNumberWrite
{
    /// <summary>Nothing written: no media hash AND no unique row with this path.</summary>
    None = 0,

    /// <summary>Via the media hash — the row whose id is the hash.</summary>
    ByHash = 1,

    /// <summary>
    /// Via the PATH: no hash known, but exactly ONE media row carries this path
    /// (<see cref="Data.FileEntity.Path"/>). The same column is written, only the row is
    /// found differently.
    /// </summary>
    ByPath = 2,
}
