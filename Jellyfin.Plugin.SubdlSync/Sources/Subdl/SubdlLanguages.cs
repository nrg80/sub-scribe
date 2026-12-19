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
using System.Collections.Generic;
using Jellyfin.Plugin.SubScribe.Language;

namespace Jellyfin.Plugin.SubScribe.Sources.Subdl;

/// <summary>
/// F-M735: this source's languages — and the one case where there is NO closed list.
/// <para>
/// tvsubtitles and moviesubtitles each carry a fixed form with their codes; what is not in it
/// they cannot accept, and they say so. SubDL carries no such form: the site takes
/// two-letter codes, and only the search shows which languages exist there. That is why
/// <see cref="Supported"/> is <c>null</c> here — "I have no list" is a different statement than "I can
/// do nothing" (empty list), and only the first must not hold sending back.
/// </para>
/// <para>
/// The conversion itself stays in <see cref="LanguageMapper"/>: that is the one neutral place where
/// the spellings of the library and of the sources are kept apart (F-M557). To repeat it
/// here would mean maintaining it twice.
/// </para>
/// </summary>
public static class SubdlLanguages
{
    /// <summary>
    /// Gets the closed list of codes — <c>null</c> here, because this source carries none.
    /// </summary>
    public static IReadOnlyList<string>? Supported => null;

    /// <summary>
    /// Gets the single conversion to this source's code, or <c>null</c> for empty input.
    /// </summary>
    /// <param name="iso">An ISO code, in any spelling.</param>
    /// <returns>The two-letter code the site understands.</returns>
    public static string? ToSite(string? iso) => LanguageMapper.MapToSubdl(iso);

    /// <summary>
    /// Gets the reverse direction — from the site's code to the library's spelling (F-M557).
    /// </summary>
    /// <param name="siteCode">A code as the site carries it.</param>
    /// <returns>The ISO-639-2 code in upper case, or null.</returns>
    public static string? FromSite(string? siteCode) => LanguageMapper.Canonical(siteCode);
}
