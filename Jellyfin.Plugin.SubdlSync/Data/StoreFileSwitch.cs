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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Data;

/// <summary>
/// The format switch at start (F-M637, F-M638): the predecessor file becomes the new file, is verified,
/// and only then becomes the live file.
/// </summary>
public static class StoreFileSwitch
{
    /// <summary>What the switch did.</summary>
    public enum Outcome
    {
        /// <summary>There was no predecessor file — the store starts empty.</summary>
        NothingToConvert,

        /// <summary>The new file was already there; the predecessor file stays in place (F-M638).</summary>
        AlreadyCurrent,

        /// <summary>Switched: the new file is live, the predecessor file stays as a backup.</summary>
        Converted,

        /// <summary>Aborted: the checksum did not match, the predecessor file stays live.</summary>
        KeptPrevious,
    }

    /// <summary>
    /// Performs the switch. Runs BEFORE the store is opened and is the only path that reads the
    /// predecessor file.
    /// </summary>
    /// <param name="dataDir">Plugin data directory.</param>
    /// <param name="logger">Optional logger.</param>
    /// <returns>Which file the live store has to be, and why.</returns>
    public static (Outcome Outcome, string LivePath) Run(string dataDir, ILogger? logger)
    {
        string neu = DbFiles.PathIn(dataDir);
        string alt = DbFiles.PreviousPathIn(dataDir);

        if (File.Exists(neu))
        {
            return (Outcome.AlreadyCurrent, neu);
        }

        if (!File.Exists(alt))
        {
            // F-M639: no predecessor file, no takeover path — the store starts empty, and an older file
            // lying anywhere is neither read nor touched.
            return (Outcome.NothingToConvert, neu);
        }

        string tmp = neu + ".tmp";
        try
        {
            // WAL checkpoint before copying: otherwise the copied file lacks what still sits in the side file.
            Checkpoint(alt);
            foreach (string suffix in DbFiles.SideSuffixes)
            {
                string side = DbFiles.SidePath(tmp, suffix);
                if (File.Exists(side))
                {
                    File.Delete(side);
                }
            }

            File.Copy(alt, tmp, overwrite: true);

            // Building the new file takes the same path as every start — EnsureCreated, the
            // column catch-ups, the receipt and the marker table included. Only the switch itself is
            // skipped, otherwise it would call itself.
            using (var db = new ScribeDbContext(dataDir, tmp, logger))
            {
                // F-M668: the predecessor's markers must arrive in the new file — and the
                // old columns must be GONE there (no duplicated data). Both are checked on the
                // built file, not on the run's numbers.
                var uebernahme = db.MatrixOutcome;
                var pruefung = SourceMatrixMigration.Inspect(tmp);

                if (pruefung.LegacyColumns != 0)
                {
                    logger?.LogWarning(
                        "[Sub Scribe] format change aborted: {Count} wide column(s) survived the takeover — the previous file stays the live store (F-M637/F-M668).",
                        pruefung.LegacyColumns);
                    Abandon(tmp);
                    return (Outcome.KeptPrevious, alt);
                }

                if (uebernahme is { Ran: true })
                {
                    foreach (var paar in uebernahme.Read)
                    {
                        uebernahme.Written.TryGetValue(paar.Key, out int geschrieben);
                        if (geschrieben == 0)
                        {
                            logger?.LogWarning(
                                "[Sub Scribe] format change aborted: source \"{Pair}\" had {Rows} old row(s) but no mark in the new table — the previous file stays the live store (F-M637).",
                                paar.Key,
                                paar.Value);
                            Abandon(tmp);
                            return (Outcome.KeptPrevious, alt);
                        }
                    }
                }

                long dateien = db.Files.FindAll().LongCount();
                logger?.LogInformation(
                    "[Sub Scribe] format change verified: {Records} record(s), marks per source {Marks} — previous file kept beside it (F-M637/F-M638).",
                    dateien,
                    string.Join(", ", Belege(pruefung.Marks)));
            }

            // A left-over side file of the LIVE file would be applied to the new file after the rename
            // — it belongs to the file that lay there before and is therefore removed beforehand.
            foreach (string suffix in DbFiles.SideSuffixes)
            {
                string side = DbFiles.SidePath(neu, suffix);
                if (File.Exists(side))
                {
                    File.Delete(side);
                }
            }

            File.Move(tmp, neu, overwrite: true);
            logger?.LogInformation(
                "[Sub Scribe] store file is now {New}; the previous file {Old} stays where it is as the fallback (F-M638).",
                Path.GetFileName(neu),
                Path.GetFileName(alt));
            return (Outcome.Converted, neu);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(
                "[Sub Scribe] format change failed ({Msg}) — the previous file stays the live store (F-M637).",
                ex.Message);
            Abandon(tmp);
            return (Outcome.KeptPrevious, alt);
        }
    }

    private static IEnumerable<string> Belege(Dictionary<string, int> belege)
    {
        foreach (var paar in belege)
        {
            yield return paar.Key + "=" + paar.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static void Checkpoint(string path)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString();

        using var conn = new SqliteConnection(cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        cmd.ExecuteNonQuery();
    }

    private static void Abandon(string tmp)
    {
        try
        {
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }

            foreach (string suffix in DbFiles.SideSuffixes)
            {
                string side = DbFiles.SidePath(tmp, suffix);
                if (File.Exists(side))
                {
                    File.Delete(side);
                }
            }
        }
        catch (Exception)
        {
            // A left-over .tmp is harmless; it is overwritten on the next start.
        }
    }
}
