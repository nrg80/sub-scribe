// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
//
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// QA-06: read the library piece by piece.
/// <para>
/// WHY THIS REWORK EXISTS: <c>folder.GetRecursiveChildren()</c> pulls every object of the library into
/// one list. On prod that is 2,765 episodes; at roughly 140 kB per <see cref="BaseItem"/> the
/// library walk therefore sits at almost 400 MB that are not released until the run ends. That
/// quantity is not even needed: per object the run only needs id, season, episode and path, and it
/// never needs all of them at the same time.
/// </para>
/// <para>
/// THEREFORE TWO STEPS PER LIBRARY: first collect the ids page by page (about 16 bytes per
/// entry), then resolve the objects in blocks of <see cref="BlockSize"/>. After each block the
/// object is dropped; the memory need therefore depends on the block size and not on the library.
/// </para>
/// <para>
/// SAFETY NET: the id list is checked against the total count Jellyfin reports. If even one entry is
/// missing — for instance because a page changes its ordering while being read —, the
/// walk falls back to the old route and reads the library in one go. A run then loses memory,
/// but no episode. Better heavy than incomplete.
/// </para>
/// </summary>
internal static class LibraryWalk
{
    /// <summary>Objects that are alive at the same time.</summary>
    internal const int BlockSize = 100;

    /// <summary>
    /// The objects of the selected libraries, block by block.
    /// </summary>
    /// <param name="libraryManager">Jellyfin's library manager.</param>
    /// <param name="libraryNames">The selected libraries (names as in the configuration).</param>
    /// <param name="logger">Logger for the finding and the fallback.</param>
    /// <param name="blockSize">Objects per block.</param>
    /// <returns>Blocks of movies and episodes.</returns>
    internal static IEnumerable<List<BaseItem>> Blocks(
        ILibraryManager libraryManager,
        IEnumerable<string>? libraryNames,
        ILogger? logger,
        int blockSize = BlockSize)
    {
        if (blockSize < 1)
        {
            blockSize = BlockSize;
        }

        // RT-03: the path decides, not the library name — an embedded library
        // owns no entries of its own.
        var scope = LibraryScope.Create(libraryManager, libraryNames, logger);
        if (scope.IsEmpty)
        {
            yield break;
        }

        var root = libraryManager.GetUserRootFolder();
        foreach (var child in root.Children)
        {
            if (child is not CollectionFolder folder)
            {
                continue;
            }

            // A library is walked when the selection touches it: the outer library of an
            // embedded selection holds the entries, the inner one holds none.
            if (!scope.IsLibraryRelevant(folder.Name) && !scope.IsSelectedName(folder.Name))
            {
                continue;
            }

            var ids = Identifiers(libraryManager, folder, scope, logger, blockSize);
            for (int start = 0; start < ids.Count; start += blockSize)
            {
                int endTicks = Math.Min(ids.Count, start + blockSize);
                var block = new List<BaseItem>(endTicks - start);
                for (int k = start; k < endTicks; k++)
                {
                    var item = libraryManager.GetItemById(ids[k]);
                    if (item is null || string.IsNullOrWhiteSpace(item.Path) || !scope.Contains(item))
                    {
                        continue;
                    }

                    block.Add(item);
                }

                if (block.Count > 0)
                {
                    yield return block;
                }
            }
        }
    }

    /// <summary>
    /// The ids of one library, collected page by page and checked against the total count.
    /// </summary>
    /// <param name="libraryManager">Jellyfin's library manager.</param>
    /// <param name="folder">The library.</param>
    /// <param name="scope">The path selection.</param>
    /// <param name="logger">Logger for the fallback.</param>
    /// <param name="blockSize">Page size of the query.</param>
    /// <returns>The ids; on fallback those of the old route.</returns>
    private static List<Guid> Identifiers(
        ILibraryManager libraryManager,
        CollectionFolder folder,
        LibraryScope scope,
        ILogger? logger,
        int blockSize)
    {
        var ids = new List<Guid>();
        var seen = new HashSet<Guid>();
        int expectedCount = -1;

        try
        {
            int start = 0;
            while (true)
            {
                var page = libraryManager.GetItemsResult(new InternalItemsQuery(null)
                {
                    ParentId = folder.Id,
                    Recursive = true,
                    IsVirtualItem = false,
                    IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
                    StartIndex = start,
                    Limit = blockSize,
                    // The total count only on the first page — it is the basis of comparison.
                    EnableTotalRecordCount = start == 0,
                });

                if (start == 0)
                {
                    expectedCount = page.TotalRecordCount;
                }

                foreach (var item in page.Items)
                {
                    if (seen.Add(item.Id))
                    {
                        ids.Add(item.Id);
                    }
                }

                if (page.Items.Count < blockSize)
                {
                    break;
                }

                start += page.Items.Count;
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(
                "[Sub Scribe] library walk: paging \"{Library}\" failed ({Msg}) — falling back to the whole library.",
                folder.Name, ex.Message);
            return WholeLibrary(libraryManager, folder, scope);
        }

        if (expectedCount >= 0 && ids.Count < expectedCount)
        {
            logger?.LogWarning(
                "[Sub Scribe] library walk: paging \"{Library}\" returned {Got} of {Expected} identifiers — falling back to the whole library.",
                folder.Name, ids.Count, expectedCount);
            return WholeLibrary(libraryManager, folder, scope);
        }

        return ids;
    }

    /// <summary>
    /// The old route: all objects at once, keeping only their ids. It costs the memory of the
    /// whole library and is therefore nothing but the safety net.
    /// </summary>
    /// <param name="libraryManager">Jellyfin's library manager.</param>
    /// <param name="folder">The library.</param>
    /// <param name="scope">The path selection.</param>
    /// <returns>The ids of all matching entries.</returns>
    private static List<Guid> WholeLibrary(ILibraryManager libraryManager, CollectionFolder folder, LibraryScope scope)
    {
        var ids = new List<Guid>();
        foreach (var item in libraryManager.GetItemList(new InternalItemsQuery(null)
        {
            ParentId = folder.Id,
            Recursive = true,
            IsVirtualItem = false,
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
            EnableTotalRecordCount = false,
        }))
        {
            if (string.IsNullOrWhiteSpace(item.Path) || !scope.Contains(item))
            {
                continue;
            }

            ids.Add(item.Id);
        }

        return ids;
    }
}
