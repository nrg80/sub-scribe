// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it under
// the terms of the GNU General Public License as published by the Free Software
// Foundation, either version 3 of the License, or (at your option) any later
// version.
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.
namespace Jellyfin.Plugin.SubScribe.Api.Endpoints;

/// <summary>
/// F-M516: the outcomes of creating a series. They are data values — no code that decides anything;
/// they are decided upon in <see cref="TvstShowLookup.SettleStatus"/>.
/// <para>
/// Up to F-M734 this file held a lookup path that could also create the series and in doing so
/// wrote to the library itself. The flow no longer calls it: the title question is a field of the
/// upload job, and the flow reads and writes the library. The outcomes remain because the
/// site's response and the self-report name them.
/// </para>
/// </summary>
public static class TvstShowStatus
{
    /// <summary>The site confirmed creation and the number is settled.</summary>
    public const string Created = "created";

    /// <summary>Created, but the number is not readable.</summary>
    public const string CreatedIdUnknown = "created-id-unknown";

    /// <summary>The series was already there — the number was adopted, nothing created.</summary>
    public const string Existed = "existed";

    /// <summary>A substantive no from the site.</summary>
    public const string Refused = "refused";

    /// <summary>No verdict: the outcome is unclear.</summary>
    public const string Unclear = "unclear";
}
