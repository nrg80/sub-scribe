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
using System.Linq;

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// ST-27: the kind of a settings field. The kind decides how the field is shown and how its
/// value is validated — and whether the value may ever be returned (<see cref="SourceFieldKind.Secret"/>
/// never).
/// </summary>
public enum SourceFieldKind
{
    /// <summary>Free text.</summary>
    Text,

    /// <summary>
    /// A secret (key, password, access). The value is stored but NEVER handed out —
    /// the UI only learns whether one is on file.
    /// </summary>
    Secret,

    /// <summary>A number, with bounds (<see cref="SourceField.Min"/>/<see cref="SourceField.Max"/>).</summary>
    Number,

    /// <summary>A switch (true/false).</summary>
    Switch,

    /// <summary>A choice from <see cref="SourceField.Options"/>.</summary>
    Choice,

    /// <summary>An address (http/https).</summary>
    Url,
}

/// <summary>
/// ST-27: "show this field only when that field has this value" — the reason why an engine
/// can reveal its fields FLEXIBLY instead of showing them all at once.
/// <para>
/// Compared is the EFFECTIVE value of the named field as text (stored value, otherwise the
/// default). With a secret field the value is never readable; there <c>gesetzt</c> means "a secret
/// is on file" and every other value "none".
/// </para>
/// </summary>
/// <param name="Field">The stable key of the other field.</param>
/// <param name="Value">The expected value, as text.</param>
public sealed record SourceFieldVisibility(string Field, string Value);

/// <summary>
/// ST-27: ONE field of a source, as the engine declares it — stable key (the storage name),
/// label, kind, default, required, help text, bounds, choices and the
/// condition under which it is visible at all.
/// <para>
/// The ORDER of the declared fields is the order in which they appear — there is no
/// second sorting and no number that could run alongside.
/// </para>
/// <para>
/// The field descriptor is a DATA carrier and not logic: the engine only declares here what it
/// needs. It is read via <see cref="SourceSettings"/>, written via
/// <see cref="SourceSettingsFile"/>.
/// </para>
/// </summary>
/// <param name="Key">The stable key — at the same time the name in the engine's file.</param>
/// <param name="Label">The label, short and factual.</param>
/// <param name="Kind">The kind of the field.</param>
/// <param name="Default">The default as text (for <see cref="SourceFieldKind.Switch"/> "true"/"false").</param>
/// <param name="Required">Must the field have a value for the source to be ready?</param>
/// <param name="Help">An optional help text.</param>
/// <param name="Min">Lower bound for <see cref="SourceFieldKind.Number"/>.</param>
/// <param name="Max">Upper bound for <see cref="SourceFieldKind.Number"/>.</param>
/// <param name="Options">The possibilities for <see cref="SourceFieldKind.Choice"/>.</param>
/// <param name="VisibleWhen">Show only when another field has this value — or null.</param>
/// <param name="RequiredWhen">Required only when another field has this value — or null.</param>
/// <param name="HelpUrl">
/// CF-10: the address that the help text may carry as a link — or null. The engine still
/// delivers no markup; it names only the address and the word that becomes a link in the text.
/// </param>
/// <param name="HelpLink">The word in the help text that appears as a link (empty = no link).</param>
/// <param name="Group">
/// ST-29: where the field belongs when it does not stand as a row among others. <c>badges</c> is the
/// row at the very top of the card: the four possibilities of a source — upload, download, packs,
/// report —, each with its own switch (operator statement 22.11.2026: "Badges upload /download
/// /packs / report. Each with it's own toogle"). Empty means: an ordinary row.
/// </param>
public sealed record SourceField(
    string Key,
    string Label,
    SourceFieldKind Kind,
    string Default = "",
    bool Required = false,
    string? Help = null,
    double? Min = null,
    double? Max = null,
    IReadOnlyList<string>? Options = null,
    SourceFieldVisibility? VisibleWhen = null,
    SourceFieldVisibility? RequiredWhen = null,
    string? Group = null,
    string? HelpUrl = null,
    string? HelpLink = null)
{
    /// <summary>ST-29: the name of the group for the row of possibilities at the top of the card.</summary>
    public const string Badges = "badges";

    /// <summary>Gets a value indicating whether this is a secret — its value never leaves the plugin.</summary>
    public bool IsSecret => Kind == SourceFieldKind.Secret;

    /// <summary>Gets ST-29: does this field stand in the row of possibilities at the top of the card?</summary>
    public bool IsBadge => string.Equals(Group, Badges, StringComparison.Ordinal);

    /// <summary>
    /// ST-27: the name of the kind as it stands in the endpoint's answer (<c>text</c>, <c>secret</c>,
    /// <c>number</c>, <c>switch</c>, <c>choice</c>, <c>url</c>).
    /// </summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The name in lower case.</returns>
    public static string KindName(SourceFieldKind kind) => kind switch
    {
        SourceFieldKind.Secret => "secret",
        SourceFieldKind.Number => "number",
        SourceFieldKind.Switch => "switch",
        SourceFieldKind.Choice => "choice",
        SourceFieldKind.Url => "url",
        _ => "text",
    };

    /// <summary>
    /// ST-27: validates ONE value supplied by the caller against the declaration of this field.
    /// <para>
    /// What is validated is what the declaration allows: required (not empty), the bounds of a number, the
    /// possibilities of a choice, the scheme of an address. An empty text is a valid value
    /// for a field without required.
    /// </para>
    /// </summary>
    /// <param name="raw">The value as text, as the UI sends it.</param>
    /// <param name="clean">The value to store (trimmed, number in invariant notation).</param>
    /// <returns>The reason why the value does not apply — or null.</returns>
    public string? Validate(string? raw, out string clean)
    {
        clean = (raw ?? string.Empty).Trim();
        if (Required && clean.Length == 0)
        {
            return "Required field '" + Key + "' missing";
        }

        switch (Kind)
        {
            case SourceFieldKind.Number:
                if (clean.Length == 0)
                {
                    return null;
                }

                if (!double.TryParse(clean, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double number))
                {
                    return "Field '" + Key + "' is not a number";
                }

                if (Min is { } min && number < min)
                {
                    return "Field '" + Key + "' is below " + min.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }

                if (Max is { } max && number > max)
                {
                    return "field '" + Key + "' is above " + max.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }

                clean = number.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                return null;

            case SourceFieldKind.Switch:
                if (clean.Length == 0)
                {
                    return null;
                }

                if (bool.TryParse(clean, out bool an))
                {
                    clean = an ? "true" : "false";
                    return null;
                }

                if (clean is "1" or "0")
                {
                    clean = clean == "1" ? "true" : "false";
                    return null;
                }

                return "Field '" + Key + "' is not a switch (true/false)";

            case SourceFieldKind.Choice:
                if (clean.Length == 0 || (Options is { } optionen && optionen.Contains(clean, StringComparer.Ordinal)))
                {
                    return null;
                }

                return "Field '" + Key + "' does not allow '" + clean + "'";

            case SourceFieldKind.Url:
                if (clean.Length == 0)
                {
                    return null;
                }

                if (!Uri.TryCreate(clean, UriKind.Absolute, out Uri? requestUrl)
                    || (requestUrl.Scheme != Uri.UriSchemeHttps && requestUrl.Scheme != Uri.UriSchemeHttp))
                {
                    return "Field '" + Key + "' is not an http(s) address";
                }

                clean = clean.TrimEnd('/');
                return null;

            default:
                return null;
        }
    }
}
