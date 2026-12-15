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
/// F-M1049: die Bibliothek stueckweise lesen.
/// <para>
/// WARUM ES DIESEN UMBAU GIBT: <c>folder.GetRecursiveChildren()</c> holt jedes Objekt der Bibliothek in
/// eine Liste. Auf prod sind das 2.765 Folgen; bei rund 140 kB je <see cref="BaseItem"/> liegt der
/// Bibliotheks-Walk damit bei knapp 400 MB, die bis zum Ende des Laufs nicht freigegeben werden. Die
/// Menge ist gar nicht noetig: der Lauf braucht je Objekt nur Kennung, Staffel, Folge und Pfad, und er
/// braucht sie nie alle gleichzeitig.
/// </para>
/// <para>
/// DESHALB ZWEI SCHRITTE JE BIBLIOTHEK: erst die Kennungen seitenweise einsammeln (rund 16 Byte je
/// Eintrag), dann die Objekte in Bloecken von <see cref="BlockSize"/> aufloesen. Nach dem Block faellt
/// das Objekt weg; der Speicherbedarf haengt damit an der Blockgroesse und nicht an der Bibliothek.
/// </para>
/// <para>
/// SICHERHEITSNETZ: die Kennungsliste wird gegen die von Jellyfin gemeldete Gesamtzahl geprueft. Fehlt
/// auch nur ein Eintrag — etwa weil eine Seite waehrend des Lesens ihre Sortierung aendert —, faellt der
/// Walk auf den alten Weg zurueck und liest die Bibliothek am Stueck. Ein Lauf verliert dann Speicher,
/// aber keine Folge. Lieber schwer als unvollstaendig.
/// </para>
/// </summary>
internal static class LibraryWalk
{
    /// <summary>Objekte, die gleichzeitig lebendig sind.</summary>
    internal const int BlockSize = 100;

    /// <summary>
    /// Die Objekte der gewaehlten Bibliotheken, blockweise.
    /// </summary>
    /// <param name="libraryManager">Jellyfins Bibliotheksverwaltung.</param>
    /// <param name="libraryNames">Die gewaehlten Bibliotheken (Namen, wie in der Konfiguration).</param>
    /// <param name="logger">Logger fuer Befund und Rueckfall.</param>
    /// <param name="blockSize">Objekte je Block.</param>
    /// <returns>Bloecke von Filmen und Folgen.</returns>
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

        // F-M189: der Pfad entscheidet, nicht der Bibliotheksname — eine eingebettete Bibliothek
        // besitzt keine eigenen Eintraege.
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

            // Eine Bibliothek wird gewalkt, wenn die Auswahl sie beruehrt: die aeussere Bibliothek
            // einer eingebetteten Auswahl haelt die Eintraege, die innere keinen.
            if (!scope.IsLibraryRelevant(folder.Name) && !scope.IsSelectedName(folder.Name))
            {
                continue;
            }

            var ids = Identifiers(libraryManager, folder, scope, logger, blockSize);
            for (int start = 0; start < ids.Count; start += blockSize)
            {
                int ende = Math.Min(ids.Count, start + blockSize);
                var block = new List<BaseItem>(ende - start);
                for (int k = start; k < ende; k++)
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
    /// Die Kennungen einer Bibliothek, seitenweise gesammelt und gegen die Gesamtzahl geprueft.
    /// </summary>
    /// <param name="libraryManager">Jellyfins Bibliotheksverwaltung.</param>
    /// <param name="folder">Die Bibliothek.</param>
    /// <param name="scope">Die Pfadauswahl.</param>
    /// <param name="logger">Logger fuer den Rueckfall.</param>
    /// <param name="blockSize">Seitengroesse der Abfrage.</param>
    /// <returns>Die Kennungen; beim Rueckfall die des alten Wegs.</returns>
    private static List<Guid> Identifiers(
        ILibraryManager libraryManager,
        CollectionFolder folder,
        LibraryScope scope,
        ILogger? logger,
        int blockSize)
    {
        var ids = new List<Guid>();
        var seen = new HashSet<Guid>();
        int erwartet = -1;

        try
        {
            int start = 0;
            while (true)
            {
                var seite = libraryManager.GetItemsResult(new InternalItemsQuery(null)
                {
                    ParentId = folder.Id,
                    Recursive = true,
                    IsVirtualItem = false,
                    IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
                    StartIndex = start,
                    Limit = blockSize,
                    // Die Gesamtzahl nur auf der ersten Seite — sie ist die Vergleichsgrundlage.
                    EnableTotalRecordCount = start == 0,
                });

                if (start == 0)
                {
                    erwartet = seite.TotalRecordCount;
                }

                foreach (var item in seite.Items)
                {
                    if (seen.Add(item.Id))
                    {
                        ids.Add(item.Id);
                    }
                }

                if (seite.Items.Count < blockSize)
                {
                    break;
                }

                start += seite.Items.Count;
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(
                "[Sub Scribe] library walk: paging \"{Library}\" failed ({Msg}) — falling back to the whole library.",
                folder.Name, ex.Message);
            return WholeLibrary(libraryManager, folder, scope);
        }

        if (erwartet >= 0 && ids.Count < erwartet)
        {
            logger?.LogWarning(
                "[Sub Scribe] library walk: paging \"{Library}\" returned {Got} of {Expected} identifiers — falling back to the whole library.",
                folder.Name, ids.Count, erwartet);
            return WholeLibrary(libraryManager, folder, scope);
        }

        return ids;
    }

    /// <summary>
    /// Der alte Weg: alle Objekte auf einmal, nur ihre Kennungen behalten. Er kostet den Speicher der
    /// ganzen Bibliothek und ist deshalb nichts weiter als das Sicherheitsnetz.
    /// </summary>
    /// <param name="libraryManager">Jellyfins Bibliotheksverwaltung.</param>
    /// <param name="folder">Die Bibliothek.</param>
    /// <param name="scope">Die Pfadauswahl.</param>
    /// <returns>Die Kennungen aller passenden Eintraege.</returns>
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
