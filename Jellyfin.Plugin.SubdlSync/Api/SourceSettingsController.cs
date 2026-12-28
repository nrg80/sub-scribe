// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY;
// without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using Jellyfin.Plugin.SubScribe.Sources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M683: read and write the settings PER SOURCE — one field descriptor to display, one way
/// to save. The parent settings (languages, pacing, directions, packs, HI) stay in
/// the plugin configuration and are not touched here; the UI stays
/// unchanged in this step.
/// <para>
/// WHY A SEPARATE ENDPOINT AND NOT <c>updatePluginConfiguration</c>. The page saves
/// everything in one go today, and that is exactly why nobody could configure a single source
/// until now: one write for one source would have sent the values of all the others along.
/// Here one call writes EXACTLY ONE file (<c>sources/&lt;key&gt;.json</c>) — the other source files
/// stay byte-identical, and the suite checks that.
/// </para>
/// <para>
/// ACCESS: like the plugin's other endpoints under <c>Plugins/SubdlSync</c>, but NOT anonymous —
/// credentials live here. The <c>RequiresElevation</c> policy only lets a logged-in
/// administrator in. A rule on the CONNECTION IP would be worthless here: behind a
/// reverse proxy every request comes from a local address (F-M805, measured 28.11.2026).
/// </para>
/// </summary>
[ApiController]
[Route("Plugins/SubdlSync")]
[Authorize(Policy = "RequiresElevation")]
// F-M805 (finding 28.11.2026): the old policy checks the CONNECTION IP — behind a reverse proxy
// every request is local, so this route was reachable from outside without login (measured live:
// GET Plugins/SubdlSync/Sources answered 200 without a key). The role decides, not the address.
public class SourceSettingsController : ControllerBase
{
    /// <summary>
    /// The HttpClient with which the registry is built for this response. The engines need one
    /// to exist at all (boundary rule b: it is passed in, never built itself) — NO
    /// request is made here. One for all responses, so that not every page view creates a new one.
    /// F-M1207: the timeout follows the API pace (125×, default 62.5 s).
    /// </summary>
    private static readonly System.Net.Http.HttpClient CatalogHttp =
        ScribeApiClient.NewHttpClient(ExternalApiPacer.AnswerTimeout);

    private readonly ILogger<SourceSettingsController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SourceSettingsController"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    public SourceSettingsController(ILogger<SourceSettingsController> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// F-M683: per source the key, display name, capabilities, the declared fields in order and the
    /// current values. For a secret field the response NEVER carries the value, only <c>gesetzt</c>.
    /// </summary>
    /// <returns>The sources with their settings.</returns>
    [HttpGet("Sources")]
    public IActionResult GetSources()
    {
        Plugin? plugin = Plugin.Instance;
        if (plugin is null)
        {
            return StatusCode(503, new { error = "Plugin instance not available" });
        }

        try
        {
            SourceRegistry registry = Registry(plugin, _logger);
            return Ok(new
            {
                sources = SourceSettingsView.Build(registry, plugin.DataFolderPath),
                timestamp = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Sub Scribe] reading the source settings failed");
            return StatusCode(500, new { error = "source settings could not be read" });
        }
    }

    /// <summary>
    /// F-M748: deliver the stored value of a secret field so that the page can show it for the duration of
    /// a press. The response is <c>{"value": "…"}</c>; every access is logged, without the value.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <param name="field">The field key of the secret.</param>
    /// <returns>The value, or the reason for the rejection.</returns>
    [HttpGet("Sources/{key}/secret/{field}")]
    public IActionResult GetSourceSecret(string key, string field)
    {
        Plugin? plugin = Plugin.Instance;
        if (plugin is null)
        {
            return StatusCode(503, new { error = "Plugin instance not available" });
        }

        try
        {
            SourceRegistry registry = Registry(plugin, _logger);
            ISourceEngine? engine = registry.ByKey(key);
            if (engine is null)
            {
                return NotFound(new { error = "unknown source '" + (key ?? string.Empty) + "'" });
            }

            (string? value, string? error) = SourceSettingsView.RevealSecret(engine, plugin.DataFolderPath, field);
            if (value is null)
            {
                return BadRequest(new { error = error });
            }

            _logger.LogInformation(
                "[Sub Scribe] secret shown for the length of one press: {Source}/{Field}",
                key,
                field);
            return Ok(new { value });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Sub Scribe] reading a source secret failed");
            return StatusCode(500, new { error = "the secret could not be read" });
        }
    }

    /// <summary>
    /// F-M683: saves the settings of EXACTLY ONE source. Submitted fields are written,
    /// empty secret fields mean "leave unchanged", unknown fields are rejected.
    /// <para>
    /// The body is a flat object of field name → value (<c>{"account": "…", "preferSeasonZip": false}</c>).
    /// </para>
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <param name="body">The fields to write.</param>
    /// <returns>The state of the source after the write, or the reason for the rejection.</returns>
    [HttpPost("Sources/{key}")]
    public IActionResult SaveSource(string key, [FromBody] JsonElement body)
    {
        Plugin? plugin = Plugin.Instance;
        if (plugin is null)
        {
            return StatusCode(503, new { error = "Plugin instance not available" });
        }

        if (body.ValueKind != JsonValueKind.Object)
        {
            return BadRequest(new { error = "the body must be an object of field name → value" });
        }

        var updates = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (JsonProperty feld in body.EnumerateObject())
        {
            switch (feld.Value.ValueKind)
            {
                case JsonValueKind.String:
                    updates[feld.Name] = feld.Value.GetString();
                    break;
                case JsonValueKind.True:
                    updates[feld.Name] = "true";
                    break;
                case JsonValueKind.False:
                    updates[feld.Name] = "false";
                    break;
                case JsonValueKind.Number:
                    updates[feld.Name] = feld.Value.GetRawText();
                    break;
                case JsonValueKind.Null:
                    updates[feld.Name] = null;
                    break;
                default:
                    return BadRequest(new { error = "field '" + feld.Name + "' carries no simple value" });
            }
        }

        try
        {
            SourceSaveResult ergebnis = SourceSettingsView.Save(
                Registry(plugin, _logger), plugin.DataFolderPath, key, updates, _logger);

            if (!ergebnis.Ok)
            {
                return ergebnis.UnknownFields.Count > 0
                    ? BadRequest(new { error = ergebnis.Error, unknown = ergebnis.UnknownFields })
                    : BadRequest(new { error = ergebnis.Error });
            }

            return Ok(new
            {
                key,
                written = ergebnis.Written,

                // F-M683: the state after the write — with the same rule for secret fields: no value.
                source = ergebnis.Entry,
            });
        }
        catch (Exception ex)
        {
            // No credentials and no value in the message: the error goes to the log, the caller only
            // learns that it did not work.
            _logger.LogError(ex, "[Sub Scribe] writing the settings of a source failed");
            return StatusCode(500, new { error = "source settings could not be written" });
        }
    }

    /// <summary>
    /// F-M683: this call's registry — from the configuration and with the data folder, so that the
    /// import on first start runs even when this endpoint is the first access.
    /// </summary>
    /// <param name="plugin">The plugin instance.</param>
    /// <param name="logger">The logger that the engines are handed.</param>
    /// <returns>The registry.</returns>
    private static SourceRegistry Registry(Plugin plugin, ILogger logger)
        => SourceRegistry.Build(
            new SourceEngineContext(
                CatalogHttp,
                logger,
                TimeProvider.System,
                DataFolder: plugin.DataFolderPath),
            plugin.Configuration);
}
