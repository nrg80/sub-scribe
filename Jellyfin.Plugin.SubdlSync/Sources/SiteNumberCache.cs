// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
//
// Sub Scribe is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// Sub Scribe is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// langs with Sub Scribe.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Globalization;
using System.Text;
using Jellyfin.Plugin.SubScribe.Api;

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// SR-37 (operator order 23.12.2026: "Can this be cached?"): the NUMBER under which a series
/// is listed at a site that knows no identifiers — remembered once per series instead of asked once
/// per episode.
/// <para>
/// Measured 23.12.2026 in one prod run over 55 episodes of one series: addic7ed spent 1173 s in 43
/// requests of 10 to 38 s, tvsubtitles 239 s in 12 requests of 9 to 44 s — every one of them the
/// SAME series resolved again, because the two stores that already exist hang on the media HASH
/// (<c>TvstShowId</c>, <c>MsubMovieId</c>) and every episode carries a different hash.
/// </para>
/// <para>
/// The number is a statement about the SERIES, not about the file. It therefore lives in the fact
/// shelf (<see cref="ApiSearchCache"/>) under the name and the year — the two things every request
/// carries for a series — and it is read before the site is asked at all. A resolved number is kept
/// for 180 days (the fact shelf's own lifetime), a "not found" for 30 minutes: a series that is
/// added later must not stay invisible.
/// </para>
/// <para>
/// Only what a site has really named is stored: the engine writes the value it got back, never a
/// guess. A site that changes its number is followed after the lifetime runs out.
/// </para>
/// </summary>
public static class SiteNumberCache
{
    /// <summary>The kind of fact: one site's number for one series.</summary>
    public const string Kind = "site-number";

    /// <summary>
    /// The subject of the fact — source, name and year. The name is folded (case and runs of
    /// whitespace do not count), because the same series arrives spelled slightly differently.
    /// </summary>
    /// <param name="source">The seat of the source (<c>tvst</c>, <c>addic7ed</c>, <c>msub</c>).</param>
    /// <param name="name">The series or film name, as the request carries it.</param>
    /// <param name="year">The year, when the request knows one.</param>
    /// <returns>The subject, or an empty string when there is no name to key on.</returns>
    public static string Subject(string source, string? name, int? year)
    {
        string folded = Fold(name);
        if (folded.Length == 0)
        {
            return string.Empty;
        }

        return source + "|" + folded + "|" + (year ?? 0).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Reads a remembered number.
    /// </summary>
    /// <param name="source">The seat of the source.</param>
    /// <param name="name">The series or film name.</param>
    /// <param name="year">The year, when known.</param>
    /// <param name="number">The stored number, when the shelf holds a fresh one.</param>
    /// <returns>True when a fresh number was found.</returns>
    public static bool TryGet(string source, string? name, int? year, out int number)
    {
        number = 0;
        if (!TryGetValue(source, name, year, out string? value) || string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        // The stored value is the number, optionally with a slug behind it ("122|Malcolm_in_the_Middle").
        string headerValue = value.Split('|')[0];
        if (!int.TryParse(headerValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int readCounts) || readCounts <= 0)
        {
            return false;
        }

        number = readCounts;
        return true;
    }

    /// <summary>
    /// Reads the remembered value — the number, optionally with what a site needs besides it
    /// (addic7ed's slug stands behind a bar: <c>122|Malcolm_in_the_Middle</c>).
    /// </summary>
    /// <param name="source">The seat of the source.</param>
    /// <param name="name">The series or film name.</param>
    /// <param name="year">The year, when known.</param>
    /// <param name="value">The stored value, when the shelf holds a fresh one.</param>
    /// <returns>True when a fresh value was found.</returns>
    public static bool TryGetValue(string source, string? name, int? year, out string? value)
    {
        value = null;
        string subject = Subject(source, name, year);
        if (subject.Length == 0 || !ApiSearchCache.Enabled)
        {
            return false;
        }

        if (!ApiSearchCache.TryGetFact(Kind, subject, out string? foundValue) || string.IsNullOrWhiteSpace(foundValue))
        {
            return false;
        }

        value = foundValue;
        return true;
    }

    /// <summary>
    /// SR-38 (operator 23.12.2026: "Yes"): tells a fresh "asked and found nothing" apart from "never
    /// asked". Without it, an empty value is thrown away by <see cref="TryGetValue"/> and the same
    /// series is asked again on the next episode — the short miss lifetime would never do its work.
    /// </summary>
    /// <param name="source">The seat of the source.</param>
    /// <param name="name">The series or film name.</param>
    /// <param name="year">The year, when known.</param>
    /// <returns>True when the shelf holds a fresh empty answer for this subject.</returns>
    public static bool IsKnownMissing(string source, string? name, int? year)
    {
        string subject = Subject(source, name, year);
        if (subject.Length == 0 || !ApiSearchCache.Enabled)
        {
            return false;
        }

        return ApiSearchCache.TryGetFact(Kind, subject, out string? value) && string.IsNullOrWhiteSpace(value);
    }

    /// <summary>
    /// Remembers a value a site has named — the number alone or number and slug behind a bar.
    /// </summary>
    /// <param name="source">The seat of the source.</param>
    /// <param name="name">The series or film name.</param>
    /// <param name="year">The year, when known.</param>
    /// <param name="value">The value; null or empty stores "asked and found nothing" for the short lifetime.</param>
    public static void PutValue(string source, string? name, int? year, string? value)
    {
        string subject = Subject(source, name, year);
        if (subject.Length == 0 || !ApiSearchCache.Enabled)
        {
            return;
        }

        ApiSearchCache.PutFact(Kind, subject, string.IsNullOrWhiteSpace(value) ? string.Empty : value);
    }

    /// <summary>
    /// Remembers a number a site has named.
    /// </summary>
    /// <param name="source">The seat of the source.</param>
    /// <param name="name">The series or film name.</param>
    /// <param name="year">The year, when known.</param>
    /// <param name="number">The number; null or 0 stores "asked and found nothing" for the short lifetime.</param>
    public static void Put(string source, string? name, int? year, int? number)
    {
        string subject = Subject(source, name, year);
        if (subject.Length == 0 || !ApiSearchCache.Enabled)
        {
            return;
        }

        ApiSearchCache.PutFact(
            Kind,
            subject,
            number is > 0 ? number.Value.ToString(CultureInfo.InvariantCulture) : string.Empty);
    }

    /// <summary>
    /// Folds a name for the key: trimmed, inner runs of whitespace collapsed, lower case.
    /// </summary>
    /// <param name="name">The name as written.</param>
    /// <returns>The folded name; empty when nothing is left.</returns>
    public static string Fold(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var build = new StringBuilder(name.Length);
        bool empty = false;
        foreach (char c in name.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                empty = true;
                continue;
            }

            if (empty && build.Length > 0)
            {
                build.Append(' ');
            }

            empty = false;
            build.Append(char.ToLowerInvariant(c));
        }

        return build.ToString();
    }
}
