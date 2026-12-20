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
using System;

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// F-M735: the language report per source, assembled in ONE place — here every source yields its
/// table and its two conversions. Whoever needs them (engine, flow, settings view) asks
/// via the source's key and names no client and no engine namespace.
/// </summary>
public static class SourceLanguages
{
    /// <summary>
    /// Gets the language report of a source, or <c>null</c> for an unknown key.
    /// </summary>
    /// <param name="key">The source's key, as the inventory carries it.</param>
    /// <returns>The report, or null.</returns>
    public static SourceLanguageVoice? Voice(string? key) => key switch
    {
        Tvst.TvstEngine.SourceKey => new SourceLanguageVoice(
            Tvst.TvstLanguages.ToSite, Tvst.TvstLanguages.FromSite, Tvst.TvstLanguages.Supported),
        Msub.MsubEngine.SourceKey => new SourceLanguageVoice(
            Msub.MsubLanguages.ToSite, Msub.MsubLanguages.FromSite, Msub.MsubLanguages.Supported),
        Os.OsEngine.SourceKey => new SourceLanguageVoice(
            Os.OsLanguages.ToSite, Os.OsLanguages.FromSite, Os.OsLanguages.Supported),
        Subdl.SubdlEngine.SourceKey => new SourceLanguageVoice(
            Subdl.SubdlLanguages.ToSite, Subdl.SubdlLanguages.FromSite, Subdl.SubdlLanguages.Supported),
        Subsource.SubsourceEngine.SourceKey => new SourceLanguageVoice(
            Subsource.SubsourceLanguages.ToSite, Subsource.SubsourceLanguages.FromSite,
            Subsource.SubsourceLanguages.Supported),
        Subf2m.Subf2mEngine.SourceKey => new SourceLanguageVoice(
            Subf2m.Subf2mLanguages.ToSite, Subf2m.Subf2mLanguages.FromSite,
            Subf2m.Subf2mLanguages.Supported),
        Wyzie.WyzieEngine.SourceKey => new SourceLanguageVoice(
            Wyzie.WyzieLanguages.ToSite, Wyzie.WyzieLanguages.FromSite,
            Wyzie.WyzieLanguages.Supported),
        Yts.YtsEngine.SourceKey => new SourceLanguageVoice(
            Yts.YtsLanguages.ToSite, Yts.YtsLanguages.FromSite,
            Yts.YtsLanguages.Supported),

        // F-M1126: addic7ed.com carries its languages as NUMBERS; the table answers with the id and reads
        // both the printed name and the id back.
        Addic7ed.Addic7edEngine.SourceKey => new SourceLanguageVoice(
            Addic7ed.Addic7edLanguages.ToSite, Addic7ed.Addic7edLanguages.FromSite,
            Addic7ed.Addic7edLanguages.Supported),
        _ => null,
    };

    /// <summary>
    /// F-M735: does this source carry this language? An unknown key counts as "carries it" — the
    /// question must never close a broadcast that was open before.
    /// </summary>
    /// <param name="key">The source's key.</param>
    /// <param name="language">The language code, in any spelling.</param>
    /// <returns>True when the source carries it or carries no list.</returns>
    public static bool NimmtSprache(string? key, string? language)
    {
        SourceLanguageVoice? stimme = Voice(key);
        return stimme is null || stimme.ToSite(language) is not null;
    }
}
