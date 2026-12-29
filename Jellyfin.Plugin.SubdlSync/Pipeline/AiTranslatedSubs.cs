// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the Free
// Software Foundation, either version 3 of the License, or (at your option)
// any later version.
//
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Api;

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// F-M449: one SubDL account publishes machine-translated subtitles. Whether those uploads may be
/// downloaded is a switch on its own (`Allow AI translated subs`, off by default), and the answer is
/// applied to the SEARCH RESULT — a candidate from that account never enters ranking, never costs a
/// download unit and never becomes a fallback for an item that has no other candidate.
/// <para>
/// The match runs on the uploader name of the API response, not on the release name and not on the
/// entry title: the account is the one stable carrier, while a machine-translated release can be
/// named anything. Spacing, dots, hyphens and underscores are removed before the comparison, so
/// "SUBDL AI", "subdl_ai" and "SubDL.AI" all land on the same key; the comparison is EQUALITY,
/// so a different account whose name merely starts the same way keeps its candidates.
/// </para>
/// <para>
/// F-M1076: SubDL does not stay at one such account — measured on 2026-12-29, the site marks a
/// second automated uploader with the same "Automated" badge: the official-source importer
/// Crunchyroll. The badge itself never reaches the API; the author name is the carrier. The filter
/// therefore holds a LIST of normalised account keys instead of one name. Adding an account is one
/// line in <see cref="Accounts"/>; nothing else moves.
/// </para>
/// </summary>
public static class AiTranslatedSubs
{
    /// <summary>
    /// Normalised uploader keys of the automated accounts — AI translation and official-source
    /// importers. A new automated uploader is added here — the name as SubDL shows it, with nothing
    /// but letters and digits left over (`SUBDL AI` becomes `subdlai`, `Crunchyroll` becomes
    /// `crunchyroll`); <see cref="Normalise"/> does that at run time as well.
    /// </summary>
    private static readonly string[] Accounts = { "subdlai", "crunchyroll" };

    /// <summary>
    /// Gets the accounts the filter currently knows, for diagnostics and tests.
    /// </summary>
    public static IReadOnlyList<string> KnownAccounts => Accounts;

    /// <summary>
    /// Whether an uploader name belongs to one of the machine-translation accounts.
    /// </summary>
    /// <param name="author">The <c>author</c> field of a search result.</param>
    /// <returns>True when the name normalises to one of the account keys.</returns>
    public static bool IsAiUploader(string? author) => IsAiUploader(author, Accounts);

    /// <summary>
    /// Whether an uploader name belongs to one of the given machine-translation accounts.
    /// </summary>
    /// <param name="author">The <c>author</c> field of a search result.</param>
    /// <param name="accounts">Normalised or raw account names to compare against.</param>
    /// <returns>True when the name normalises to one of the account keys.</returns>
    public static bool IsAiUploader(string? author, IReadOnlyCollection<string>? accounts)
    {
        if (string.IsNullOrWhiteSpace(author) || accounts == null || accounts.Count == 0)
        {
            return false;
        }

        string key = Normalise(author);
        if (key.Length == 0)
        {
            return false;
        }

        foreach (string? account in accounts)
        {
            if (string.IsNullOrWhiteSpace(account))
            {
                continue;
            }

            if (key.Equals(Normalise(account), StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Removes every candidate of the machine-translation accounts from a pool, in place.
    /// </summary>
    /// <param name="pool">The candidate pool of one search; may be null or empty.</param>
    /// <returns>The number of candidates removed.</returns>
    public static int Remove(IList<SubtitleCandidate>? pool) => Remove(pool, Accounts);

    /// <summary>
    /// Removes every candidate of the given machine-translation accounts from a pool, in place.
    /// </summary>
    /// <param name="pool">The candidate pool of one search; may be null or empty.</param>
    /// <param name="accounts">Normalised or raw account names to compare against.</param>
    /// <returns>The number of candidates removed.</returns>
    public static int Remove(IList<SubtitleCandidate>? pool, IReadOnlyCollection<string>? accounts)
    {
        if (pool == null || pool.Count == 0 || accounts == null || accounts.Count == 0)
        {
            return 0;
        }

        int removed = 0;
        for (int i = pool.Count - 1; i >= 0; i--)
        {
            if (IsAiUploader(pool[i].Author, accounts))
            {
                pool.RemoveAt(i);
                removed++;
            }
        }

        return removed;
    }

    /// <summary>
    /// Drops everything but letters and digits and lower-cases the rest.
    /// </summary>
    /// <param name="name">The account name as the API sends it.</param>
    /// <returns>The comparison key.</returns>
    private static string Normalise(string name) =>
        new string(name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
}
