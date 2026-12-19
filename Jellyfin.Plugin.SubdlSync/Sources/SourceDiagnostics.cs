// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY;
// without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details.

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// F-M769: what a source can say about its OWN last network state — the status of the last
/// response, how many entries its path discarded because of a wrong field spec, why a container
/// was unusable, and which number it has just resolved itself.
/// <para>
/// WHY THIS ANSWER EXISTS. These four facts stood in the run as comparisons against exactly one
/// source (<c>quelle == TvSubtitles</c>, three times, plus the movie number of the movie URL) — but they are
/// observations of the source about its own path, not decisions of the run. Whoever puts them behind
/// this interface lets the run ask and the source answer: a fifth source with its own path brings
/// its answer along, without the run having to know it.
/// </para>
/// <para>
/// Everything may be missing: <c>0</c> means "nothing seen", <c>null</c> "nothing resolved". Anyone
/// who keeps no answer returns <c>null</c> as a whole (<see cref="SourceCapabilities.Diagnostics"/>).
/// </para>
/// </summary>
public interface ISourceDiagnostics
{
    /// <summary>Gets the HTTP status of the last response of this path, 0 when none was read.</summary>
    int LastStatus { get; }

    /// <summary>Gets the entries the path discarded because of a wrong field spec.</summary>
    int FormatRejected { get; }

    /// <summary>Gets why the last container was unusable, or null.</summary>
    string? ContainerError { get; }

    /// <summary>
    /// Gets the number under which the source has just resolved the medium itself, or null. The run
    /// remembers it in the store — <see cref="MediaNumberField"/> says in which field.
    /// </summary>
    string? ResolvedMediaNumber { get; }

    /// <summary>Gets the store field <see cref="ResolvedMediaNumber"/> belongs to; empty = none.</summary>
    string MediaNumberField { get; }
}
