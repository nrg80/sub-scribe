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

using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// F-M1072: eine auslaufende Generation laesst ihren Datenkontext los.
/// Ohne diesen Schritt halten die statischen Registries ihren Kontext samt vollem
/// Zeilenspeicher fest; im Speicher lagen neun solcher Generationen nebeneinander.
/// </summary>
public sealed class ScribeRegistryUnbinder : IHostedService
{
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        Plugin.DetachStores();
        return Task.CompletedTask;
    }
}
