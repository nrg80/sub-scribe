// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the Free
// Software Foundation, either version 3 of the License, or (at your option)
// any later version.
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Subf2m;

/// <summary>
/// subf2m.co as a source: movies AND series, no access, no interface — HTML, and that is the
/// whole route. The handle the search hands out carries everything the fetch needs:
/// <c>2m:&lt;slug&gt;:&lt;language code&gt;:&lt;entry&gt;:&lt;episode&gt;</c>. The run passes NO episode
/// for containers (<see cref="SourceFetchRequest"/>), which is why it has to stand in the handle.
/// <para>
/// What this source can NOT do, and that measured: no upload (the site has none; <c>/upload</c>,
/// <c>/login</c>, <c>/register</c> answer 404 — it is a pure output site) and no report. Both
/// stand as <see cref="SourceSendAnswer.Failed"/> or <see cref="SourceReportAnswer.Failed"/> and
/// not as a refusal of the run.
/// </para>
/// <para>
/// A container here is what the ZIP yields as more than one subtitle file — a name on the
/// site is only a hint (measured: <c>S01.COMPLETE</c> names ONE name and contains TEN
/// files, <c>s01e06</c> names two names for THE SAME file). The hint therefore decides
/// nothing, it only speeds up the preselection.
/// <para>
/// ONE PAGE PER LANGUAGE, because the language is a PATH segment
/// (<c>/subtitles/&lt;slug&gt;/english</c>). A list has no place in that address, so a search with two
/// languages fetches two pages — measured 27.12.2026 (F-M1188).
/// </para>
/// </summary>
public sealed class Subf2mEngine : ISourceEngine
{
    /// <summary>The key of the source.</summary>
    public const string SourceKey = "subf2m";

    /// <summary>The handle of the search.</summary>
    public const string HandlePrefix = "2m:";

    /// <summary>Field: download direction.</summary>
    public const string FieldDownloadEnabled = "downloadEnabled";

    /// <summary>Field: offer and accept packs (season archives).</summary>
    public const string FieldPacksEnabled = "packsEnabled";

    /// <summary>Field: season pack instead of single episodes (stage 1 of the search).</summary>
    public const string FieldPreferSeasonZip = "preferSeasonZip";

    /// <summary>
    /// Field: only entries with the rating <c>good</c>. Off is the default — the operator wants
    /// to see all entries first and the rating only as a filter on request (announcement 09.12.2026).
    /// </summary>
    public const string FieldGoodOnly = "goodTagOnly";

    /// <summary>
    /// The self-report of this source. The seat carries the fixed capabilities; the operator's
    /// switch is laid over them in the instance.
    /// </summary>
    public static SourceCapabilities Seat { get; } = new SourceCapabilities
    {
        Key = SourceKey,
        DisplayName = "subf2m.co",
        TabName = "subf2m",
        ShortName = "subf2m",
        CanUpload = false,
        CanReport = false,
        ServesSeries = true,
        ServesMovies = true,
        // The site carries no variant of its own for the hearing-impaired; that field does not exist there.
        CanHearingImpaired = false,

        // F-M997: since the site does not know HI at all, its answer is the same for both sides —
        // one question serves both, and the key no longer carries the property.
        SearchSweepsBothHiSides = true,

        // F-M997: `-season-N` lists the whole season; the caller picks the episode when reading.
        SearchTakesSeasonAlone = true,
        CanOfferSeasonPacks = true,
        // F-M654: the season slot of the UPLOAD stays off — this source uploads nothing, and a true
        // field here would block the other sources permanently.
        CanSeasonPacks = false,
        // F-M769: the source fetches its containers itself.
        // F-M933 (k): WITHOUT this line the run NEVER asks the source. The run filters its
        // question order to sources with a wired download endpoint
        // (`EndpointFor(...) is { Wired: true }`), and the endpoint catalog only gets the engines
        // that report `UsesEngineEndpoint`. Measured 09.12.2026 in the run on prod: subf2m stood
        // with a green light, card on and switch on in the registry — and had `Requests: 0`
        // after 47 articles, because it was missing here. subsource.net and opensubtitles.com report it the same way.
        UsesEngineEndpoint = true,
        SearchesByImdb = true,
        SearchesByName = true,
        SearchesByTmdb = false,
        SearchesByHash = false,
        Pace = new SourcePace(),

        // F-M735: the table of the site stands in the client.
        Language = SourceLanguages.Voice(SourceKey) ?? new SourceLanguageVoice(
            Subf2mLanguages.ToSite, Subf2mLanguages.FromSite, Subf2mLanguages.Supported),
    };

    /// <summary>F-M683: the fields this source declares — switches only, no secret.</summary>
    public static IReadOnlyList<SourceField> Declared { get; } = new SourceField[]
    {
        new(FieldDownloadEnabled, "Download", SourceFieldKind.Switch, Default: "true",
            Group: SourceField.Badges, Help: null),
        new(FieldPacksEnabled, "Packs", SourceFieldKind.Switch, Default: "true",
            Group: SourceField.Badges, Help: null),
        new(FieldPreferSeasonZip, "Prefer season pack", SourceFieldKind.Switch, Default: "true",
            Help: "Takes the season pack instead of single episodes."),
        new(FieldGoodOnly, "Good tag only", SourceFieldKind.Switch, Default: "false",
            Help: "Takes only entries the site rates good. Default: off."),
    };

    private readonly Subf2mClient _client;
    private readonly SourceEngineContext _context;
    private readonly SourceSettings _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="Subf2mEngine"/> class.
    /// </summary>
    /// <param name="client">The client, or null — then the engine builds it via the supplied HttpClient.</param>
    /// <param name="context">What the plugin passes in.</param>
    /// <param name="seasonPacks">Does this source sit in the pack slot in this run?</param>
    /// <param name="settings">The settings from this source's own file.</param>
    public Subf2mEngine(
        Subf2mClient? client, SourceEngineContext context, bool seasonPacks, SourceSettings? settings = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _client = client ?? new Subf2mClient(context.Http, context.Trace, context.Logger);
        _settings = settings ?? SourceSettings.Empty(SourceKey, Declared);

        // F-M719: the "Packs" switch applies to both directions — if it is off, no season archive
        // is requested on fetch either; the preference is additionally its own switch.
        // F-M933 (i): the fallback is the file's DEFAULT (on), not the passed `seasonPacks`.
        // That one denotes the upload slot (F-M654) and is always off for this source — read as a
        // fallback it would have switched off fetching containers permanently, although the switch shows "on".
        PreferSeasonZip = (SourceSwitches.Flag(SourceKey, FieldPacksEnabled) ?? Seat.CanOfferSeasonPacks)
            && Settings.Switch(FieldPreferSeasonZip);
        OnlyGood = Settings.Switch(FieldGoodOnly);

        Capabilities = Seat with
        {
            // F-M933 (i): here this source's "Packs" switch answers; without an entry the source's
            // default (on) applies. The upload slot stays untouched — CanSeasonPacks stays off (F-M654).
            CanOfferSeasonPacks = SourceSwitches.Flag(SourceKey, FieldPacksEnabled) ?? Seat.CanOfferSeasonPacks,
            Diagnostics = new Subf2mDiagnostics(_client),
        };
    }

    /// <summary>Gets what this engine can do.</summary>
    public SourceCapabilities Capabilities { get; }

    /// <summary>Gets the declared fields.</summary>
    public IReadOnlyList<SourceField> Fields => Declared;

    /// <summary>Gets the settings that were read.</summary>
    public SourceSettings Settings => _settings;

    /// <summary>Gets whether to prefer season archives.</summary>
    public bool PreferSeasonZip { get; }

    /// <summary>Gets whether to take only entries with the rating <c>good</c>.</summary>
    public bool OnlyGood { get; }

    /// <inheritdoc />
    /// <summary>
    /// The search terms for subf2m: the IMDb id, nothing else (F-M938). A title search does not
    /// happen on this site — depending on the spelling it delivers foreign movies of the same series
    /// or even a music video, and a wrong subtitle is worse than none. Measured on
    /// 09.12.2026, the id resolved five of six titles cleanly (series, movie, seasons);
    /// <c>tt0133093</c> (The Matrix) is the exception and delivers music — there it stays at
    /// doing nothing.
    /// </summary>
    /// <param name="imdbId">The IMDb id, when known.</param>
    /// <returns>One term, or empty when there is nothing to ask.</returns>
    public static IReadOnlyList<string> Suchbegriffe(string? imdbId)
        => string.IsNullOrWhiteSpace(imdbId) ? Array.Empty<string>() : new[] { imdbId.Trim() };

    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        _client.ResetStatus();

        // F-M938: the search runs ONLY with the IMDb id, never with the title (operator instruction
        // 09.12.2026: "We do no title search at f2m."). "Matrix" names ten foreign titles, and
        // "Matrix 1999" hits, next to the right page, also a sequel with a similar year —
        // the runtime gate does not separate the two. The name only orders the pages that were found
        // (F-M937 d), it does not filter. For a series the id is the series' id: the site
        // delivers the season page, `PasstZurFolge` picks the episode locally — one question per
        // season, not per episode.
        IReadOnlyList<string> begriffe = Suchbegriffe(request.ImdbId);
        if (begriffe.Count == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "subf2m.co is searched by its IMDb id — the request carries none"));
        }

        string begriff = begriffe[0];

        IReadOnlyList<Subf2mTreffer> treffer;
        try
        {
            treffer = await _client.SearchAsync(begriff, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
        }

        // F-M937: the term and the number of hits belong in the log — without them "0
        // candidates" cannot be read (measured: the same title delivers 10 hits or 2 per term).
        // F-M940: via the trace channel of the sources, not via LogInformation. The other sources
        // write into the same channel (F-M814), and that hangs on the plugin's log mode "Debug".
        // A direct Information call bypassed that mode and wrote even under "Normal" — measured
        // on 09.12.2026: 59 lines in four run minutes, all below the detail level.
        _context.Trace?.Invoke($"subf2m Suche \"{begriff}\" — {treffer.Count} Treffer");

        IReadOnlyList<string> seiten = Subf2mClient.SeitenKandidaten(treffer, request.Season, request.Name);
        if (seiten.Count == 0)
        {
            // Not an error: the site does not know the title (or not this season).
            return SourceSearchAnswer.Empty;
        }

        string slug = seiten[0];

        if (request.Languages.Count == 0)
        {
            // The site is asked per language; without a language there is no question.
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "subf2m.co is addressed per language; the request names none"));
        }

        var kandidaten = new List<SourceCandidate>();
        IReadOnlyList<string> sprachen = request.Languages;
        _context.Trace?.Invoke($"subf2m Seiten für \"{request.Name}\": {string.Join(" | ", seiten)}");

        foreach (string sprache in sprachen)
        {
            string? siteCode = Subf2mLanguages.ToSite(sprache);
            if (siteCode is null)
            {
                // If the site does not carry the language, that is a result and not an error — this
                // sentence is the answer, not an abort of the whole search.
                return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                    "subf2m.co has no language '" + sprache + "'"));
            }

            IReadOnlyList<Subf2mEintrag> eintraege;
            try
            {
                eintraege = await _client.EntriesAsync(slug, siteCode, ct).ConfigureAwait(false);

                // F-M937: if the chosen slug carries nothing for this language, the next page
                // of the same title is asked — the search lists the empty shell first. Measured:
                // the-matrix-1999 carried 0 entries, the-matrix 47 Arabic ones. A slug alone would
                // have booked the movie as "not available" for every language.
                if (eintraege.Count == 0 && seiten.Count > 1)
                {
                    foreach (string weitere in seiten.Skip(1))
                    {
                        IReadOnlyList<Subf2mEintrag> zweite =
                            await _client.EntriesAsync(weitere, siteCode, ct).ConfigureAwait(false);
                        if (zweite.Count > 0)
                        {
                            _context.Trace?.Invoke(
                                $"{request.Name} [{sprache}] — Seite {weitere}: {zweite.Count} Eintrag/Einträge (F-M937)");
                            slug = weitere;
                            eintraege = zweite;
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return SourceSearchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
            }

            if (!Subf2mClient.SprachePasst(eintraege, siteCode))
            {
                // The site showed a different language (an unknown code delivers the whole film list).
                continue;
            }

            foreach (Subf2mEintrag eintrag in eintraege)
            {
                if (OnlyGood && !string.Equals(eintrag.Bewertung, "good", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool behaelter = eintrag.PackHinweis;
                if (!PasstZurFolge(eintrag, request.Season, request.Episode))
                {
                    continue;
                }

                // A container is only an offer when packs are offered; a single one
                // always is.
                if (behaelter && !Capabilities.CanOfferSeasonPacks)
                {
                    continue;
                }

                string release = eintrag.Releases.Count > 0
                    ? string.Join(" / ", eintrag.Releases.Take(2))
                    : eintrag.Labelfrei();

                kandidaten.Add(new SourceCandidate(
                    Griff(slug, siteCode, eintrag.Id, request.Episode ?? 0),
                    SourceNeutral.CandidateLanguage(eintrag.LanguageOf() ?? sprache),
                    false,
                    release,
                    behaelter)
                {
                    Season = request.Season ?? 0,
                    Episode = request.Episode ?? 0,
                    EntryId = eintrag.Id,
                    Address = Subf2mClient.BaseUrl + "/subtitles/" + slug + "/" + siteCode + "/" + eintrag.Id,
                    OriginalName = eintrag.Releases.Count > 0 ? eintrag.Releases[0] : null,
                });
            }
        }

        return new SourceSearchAnswer(kandidaten);
    }

    /// <inheritdoc />
    public async Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!TryParseGriff(request.Handle, out string slug, out string siteCode, out string id, out int folge))
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("no handle"));
        }

        // F-M845: the shared archive cache applies to every source that offers containers. A
        // single fetch does NOT belong in it — it applies to exactly one episode.
        string cacheSchluessel = "subf2m-" + slug + "-" + siteCode + "-" + id + ".zip";
        if (_context.ArchiveCache is { } cache && cache.TryGetBody(cacheSchluessel, out byte[]? ausCache, out _)
            && ausCache is { Length: > 0 })
        {
            (IReadOnlyList<Subf2mDatei>? gecacht, int imZipGecacht) = Entpacke(ausCache);
            if (WaehleDatei(gecacht, folge, request.MemberName) is null && imZipGecacht > 1)
            {
                // F-M1033: the ZIP already lies in the store and does not carry the episode — a new
                // request would bring the same archive. The container is fetched (and counted on the
                // first time), the episode comes from another candidate.
                return new SourceFetchAnswer(Array.Empty<byte>(), string.Empty, id, string.Empty)
                {
                    Status = 200,
                    ServedFromCache = true,
                    ContainerOnly = true,
                    ContainerSubtitles = imZipGecacht,
                };
            }

            if (WaehleDatei(gecacht, folge, request.MemberName) is { } dateiAusCache)
            {
                if (imZipGecacht > 1)
                {
                    _context.Trace?.Invoke(
                        $"[Sub Scribe-Cache] hit \"{cacheSchluessel}\" — {ausCache.Length} B, Archiv aus der Ablage");
                }

                return new SourceFetchAnswer(
                    dateiAusCache.Bytes,
                    dateiAusCache.Name,
                    id,
                    SourceNeutral.ContentHash(dateiAusCache.Bytes))
                {
                    Status = 200,
                    ServedFromCache = true,
                    // F-M1032: the container that was read from names its entries — otherwise
                    // the counter knows nothing of a season ZIP with 23 episodes.
                    ContainerSubtitles = imZipGecacht,
                };
            }
        }

        var eintrag = new Subf2mEintrag(id, slug, siteCode, Array.Empty<string>(), string.Empty, string.Empty);
        (IReadOnlyList<Subf2mDatei> dateien, int imZip, int status, byte[]? archiv) =
            await _client.DownloadAsync(eintrag, ct).ConfigureAwait(false);

        // F-M933 (l): the container moves into the shared store — but ONLY a real archive with
        // several files. A single fetch applies to exactly one episode and would be put in front of
        // the next episode under the same key (the same limit as in the read part above). Without this
        // line the read part was dead code: measured 09.12.2026 there was not a single `Put` in the
        // whole Subf2m folder, so the season ZIP was loaded again for every episode.
        // F-M980 (operator instruction 12.12.2026: "we cache everything"): the single fetch is
        // stored as well. The key names slug, page id and entry number, i.e. exactly this
        // file — the earlier limit (containers only) therefore falls away; the store packs non-ZIPs itself.
        if (archiv is { Length: > 0 } && _context.ArchiveCache is { } ablage)
        {
            ablage.PutBody(cacheSchluessel, archiv, dateien.Count == 1 ? dateien[0].Name : null);
        }

        if (dateien.Count == 0)
        {
            return new SourceFetchAnswer(Array.Empty<byte>(), string.Empty, id, string.Empty)
            {
                Status = status,
            };
        }

        Subf2mDatei? gewaehlt = WaehleDatei(dateien, folge, request.MemberName);
        if (gewaehlt is null)
        {
            // F-M1033 (operator, 14.12.2026: "That is how it was meant from the start"): the container
            // is FETCHED — it cost quota and lies in the store. It counts as one file with
            // its entries, even when the wanted episode was not in it. Until 12.4.2.146 only an
            // error stood here, and the fetch vanished from the statistics without a trace (measured:
            // 46 ZIPs, 515 such lines, SeasonPacks 0).
            _context.Trace?.Invoke(
                $"[Sub Scribe-Cache] container fetched \"{cacheSchluessel}\" — {imZip} file(s), "
                + "none matches episode " + folge.ToString(CultureInfo.InvariantCulture) + " (F-M1033)");
            return new SourceFetchAnswer(Array.Empty<byte>(), string.Empty, id, string.Empty)
            {
                Status = status,
                ContainerOnly = true,
                ContainerSubtitles = imZip,
            };
        }

        return new SourceFetchAnswer(
            gewaehlt.Bytes,
            gewaehlt.Name,
            id,
            SourceNeutral.ContentHash(gewaehlt.Bytes))
        {
            Status = status,
            // F-M1032 (operator, 14.12.2026: "The zip file counting still does not work"):
            // subf2m opens the season ZIP and delivers ONE episode out of it. The body therefore says
            // nothing about the container — this number is the measurement. Measured 14.12.2026: a
            // season ZIP with 23 entries that was counted as one file with one subtitle.
            ContainerSubtitles = imZip,
        };
    }

    /// <inheritdoc />
    public Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // No submission route: the site is a pure output site (measured: /upload, /subtitles/upload,
        // /login, /register answer 404). There is no answer that would be a verdict.
        SourceTitleAnswer titel = request.EnsureTitle
            ? new SourceTitleAnswer(
                SourceTitleState.NotAskable, null, "subf2m.co has no route to create a title")
            : SourceTitleAnswer.NotAsked;

        return Task.FromResult(SourceSendAnswer.Failed(
            "subf2m.co offers no upload route — this source only downloads") with { Title = titel });
    }

    /// <inheritdoc />
    public Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
        => Task.FromResult(SourceReportAnswer.Failed("subf2m.co has no reporting channel"));

    /// <summary>Builds the handle of the search.</summary>
    /// <param name="slug">The slug of the target page.</param>
    /// <param name="siteCode">The language code in the path.</param>
    /// <param name="id">The entry id.</param>
    /// <param name="folge">The wanted episode (0 = none).</param>
    /// <returns>The handle.</returns>
    public static string Griff(string slug, string siteCode, string id, int folge)
        => HandlePrefix + slug + ":" + siteCode + ":" + id + ":"
            + folge.ToString(CultureInfo.InvariantCulture);

    /// <summary>Reads a handle.</summary>
    /// <param name="handle">The handle.</param>
    /// <param name="slug">The slug.</param>
    /// <param name="siteCode">The language code.</param>
    /// <param name="id">The entry id.</param>
    /// <param name="folge">The episode (0 = none).</param>
    /// <returns>True when the handle is readable.</returns>
    public static bool TryParseGriff(
        string? handle, out string slug, out string siteCode, out string id, out int folge)
    {
        slug = siteCode = id = string.Empty;
        folge = 0;
        if (string.IsNullOrWhiteSpace(handle) || !handle.StartsWith(HandlePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string[] teile = handle[HandlePrefix.Length..].Split(':');
        if (teile.Length < 3)
        {
            return false;
        }

        slug = teile[0];
        siteCode = teile[1];
        id = teile[2];
        if (teile.Length > 3)
        {
            _ = int.TryParse(teile[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out folge);
        }

        return slug.Length > 0 && siteCode.Length > 0 && id.Length > 0;
    }

    /// <summary>
    /// Does the entry fit the wanted episode? A container without an episode code always fits (the
    /// episode may lie inside it — the ZIP decides), a single one has to carry the code.
    /// </summary>
    private static bool PasstZurFolge(Subf2mEintrag eintrag, int? staffel, int? folge)
    {
        if (staffel is not { } s || folge is not { } f || s < 1 || f < 1)
        {
            return true;
        }

        string gesucht = "S" + s.ToString("00", CultureInfo.InvariantCulture)
            + "E" + f.ToString("00", CultureInfo.InvariantCulture);
        if (eintrag.Folgen.Contains(gesucht, StringComparer.Ordinal))
        {
            return true;
        }

        return eintrag.PackHinweis && eintrag.Folgen.Count == 0;
    }

    /// <summary>Unpacks a ZIP; a loose file comes back as one entry.</summary>
    private static (IReadOnlyList<Subf2mDatei> Dateien, int ImZip) Entpacke(byte[] roh)
    {
        var dateien = new List<Subf2mDatei>();
        if (roh.Length < 2 || roh[0] != (byte)'P' || roh[1] != (byte)'K')
        {
            dateien.Add(new Subf2mDatei("download.srt", roh));
            return (dateien, 1);
        }

        try
        {
            using var archiv = new System.IO.Compression.ZipArchive(
                new MemoryStream(roh), System.IO.Compression.ZipArchiveMode.Read);
            int imZip = 0;
            foreach (System.IO.Compression.ZipArchiveEntry eintrag in archiv.Entries)
            {
                imZip++;
                if (eintrag.FullName.EndsWith('/') || !Subf2mClient.IstUntertitel(eintrag.Name))
                {
                    continue;
                }

                using Stream strom = eintrag.Open();
                using var puffer = new MemoryStream();
                strom.CopyTo(puffer);
                dateien.Add(new Subf2mDatei(eintrag.Name, puffer.ToArray()));
            }

            return (dateien, imZip);
        }
        catch (InvalidDataException)
        {
            dateien.Add(new Subf2mDatei("download.srt", roh));
            return (dateien, 1);
        }
    }

    /// <summary>
    /// Picks the file of the wanted episode out of a container: first via the member name, then
    /// via the episode code in the name, then via a bare number (<c>3.srt</c>), otherwise the only
    /// file.
    /// </summary>
    private static Subf2mDatei? WaehleDatei(
        IReadOnlyList<Subf2mDatei>? dateien, int folge, string? memberName)
    {
        if (dateien is null || dateien.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(memberName))
        {
            Subf2mDatei? genau = dateien.FirstOrDefault(
                d => string.Equals(d.Name, memberName, StringComparison.OrdinalIgnoreCase));
            if (genau is not null)
            {
                return genau;
            }
        }

        if (dateien.Count == 1)
        {
            return dateien[0];
        }

        if (folge > 0)
        {
            string gesucht = folge.ToString("00", CultureInfo.InvariantCulture);
            Subf2mDatei? perName = dateien.FirstOrDefault(d =>
                Subf2mClient.FolgenAus(d.Name).Any(k => k.EndsWith("E" + gesucht, StringComparison.Ordinal)));
            if (perName is not null)
            {
                return perName;
            }

            // Members that carry ONLY the number (measured on another container: 1.srt … 20.srt).
            string nackt = folge.ToString(CultureInfo.InvariantCulture);
            Subf2mDatei? perNummer = dateien.FirstOrDefault(d =>
                string.Equals(Path.GetFileNameWithoutExtension(d.Name), nackt, StringComparison.Ordinal));
            if (perNummer is not null)
            {
                return perNummer;
            }
        }

        return null;
    }

    /// <summary>
    /// The self-report of this source — it reads the client it holds anyway.
    /// </summary>
    private sealed class Subf2mDiagnostics : ISourceDiagnostics
    {
        private readonly Subf2mClient _client;

        public Subf2mDiagnostics(Subf2mClient client) => _client = client;

        /// <inheritdoc />
        public int LastStatus => _client.LastStatus;

        /// <inheritdoc />
        public int FormatRejected => 0;

        /// <inheritdoc />
        public string? ContainerError { get; private set; }

        /// <inheritdoc />
        public string? ResolvedMediaNumber => null;

        /// <inheritdoc />
        public string MediaNumberField => string.Empty;
    }
}
