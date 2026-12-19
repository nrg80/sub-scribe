// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
namespace Jellyfin.Plugin.SubScribe.Data;

/// <summary>
/// F-M1006: a counted operation — a row that is never overwritten.
/// <para>
/// The reason: the summary row <c>status_stats</c> used to be advanced in place. A run that reports its
/// numbers twice (a retry after a failure, a restart in the middle of a write) counted
/// them twice — and a lost row could no longer be reconstructed afterwards, because there was no
/// source from which one could have rebuilt it.
/// </para>
/// <para>
/// That is why every delta now stands here as its own row. The identifier is
/// <c>&lt;vorgang&gt;|&lt;spalte&gt;</c>: the same operation may report its number as often as it likes, it
/// lands exactly once. The summary row is only the derived display of that.
/// </para>
/// </summary>
public class CountEventEntity
{
    /// <summary>Identifier of the event — <c>&lt;Vorgang&gt;|&lt;Spalte&gt;</c>, so that each operation counts exactly once per column.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>The statistics column that this event advances (e.g. <c>Uploaded</c>).</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The delta of this operation in this column.</summary>
    public long Units { get; set; }

    /// <summary>When the operation was booked (UTC).</summary>
    public System.DateTime CreatedAt { get; set; }
}
