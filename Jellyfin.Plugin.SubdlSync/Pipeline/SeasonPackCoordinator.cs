using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Language;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Registry;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// F-M372: holds back the episodes of a complete season until the season is whole, then sends ONE
/// pack instead of one upload per episode.
/// <para>
/// The two rules the operator set decide everything here: an incomplete season stays single, and so
/// does a season whose episodes did not all pass the gates. The buffer therefore only ever collects;
/// whether a pack happens is decided when it is full, and what is left over at the end of the run
/// goes up the single way.
/// </para>
/// <para>
/// A pack is always one language, one HI flag, one source: <c>lang</c>, <c>hi</c>, <c>quality</c>,
/// <c>framerate</c> and <c>releases</c> are single fields on SubDL's side, so mixed episodes cannot
/// share a container.
/// </para>
/// </summary>
public sealed class SeasonPackCoordinator
{
    /// <summary>One episode's contribution to a possible pack.</summary>
    /// <param name="Item">Jellyfin item (for the per-item outcome report).</param>
    /// <param name="ItemId">Item id as the queue knows it.</param>
    /// <param name="MediaHash">Media hash that keys the registry row.</param>
    /// <param name="ImdbId">Series IMDb id.</param>
    /// <param name="TmdbId">Series TMDB id, when known.</param>
    /// <param name="Season">Season number.</param>
    /// <param name="Episode">Episode number.</param>
    /// <param name="Lang">SubDL language code.</param>
    /// <param name="HearingImpaired">HI/SDH variant.</param>
    /// <param name="Forced">Forced track flag (never part of a pack).</param>
    /// <param name="SubPos">ffmpeg stream position of the source track.</param>
    /// <param name="Srt">Subtitle text, already canonical.</param>
    /// <param name="ReleaseName">Release name the episode came from.</param>
    /// <param name="Quality">Documented quality code.</param>
    /// <param name="Framerate">Documented frame rate code.</param>
    /// <param name="VideoWidth">Video width in pixels — the file's own word on its resolution class.</param>
    /// <param name="VideoHeight">Video height in pixels — kept for cropped encodes that need it as a fallback.</param>
    /// <param name="VideoCodec">Video codec name from the stream.</param>
    /// <param name="AbsorbedSingleId">
    /// F-M391: SubDL id of the single upload this member replaces, when the member came from the
    /// filler. The single is deleted BEFORE the pack goes up — the operator's order — because a pack
    /// must not compete with an entry that carries the same content.
    /// </param>
    public sealed record Candidate(
        BaseItem Item,
        string ItemId,
        string MediaHash,
        string ImdbId,
        string? TmdbId,
        int Season,
        int Episode,
        string Lang,
        bool HearingImpaired,
        bool Forced,
        int SubPos,
        string Srt,
        string ReleaseName,
        string Quality,
        string Framerate,
        int? VideoWidth = null,
        int? VideoHeight = null,
        string? VideoCodec = null,
        string? AbsorbedSingleId = null);

    /// <summary>
    /// F-M647 (operator specification 20.11.2026: "one slot per pair, with both sources in it"): the content
    /// of ONE season pack — collected ONCE and judged ONCE, then sent by EVERY source of the
    /// slot.
    /// <para>
    /// What stands here is the shared fact: the members in episode order, their names in
    /// BOTH forms — SubDL expressly carries NO season in the member name (F-M378), tvsubtitles.net
    /// reads the episode number from the name and therefore gets it along (F-M643) —, plus pack name,
    /// releases and the fingerprint of the content. Only what a source has of its OWN decides
    /// <see cref="SendAsync"/>.
    /// </para>
    /// </summary>
    /// <param name="ImdbId">Series.</param>
    /// <param name="Season">Season.</param>
    /// <param name="Lang">Language of the container.</param>
    /// <param name="Hi">HI variant of the container — never mixed.</param>
    /// <param name="Ordered">The members in episode order.</param>
    /// <param name="SubdlFiles">Member names for SubDL (without season).</param>
    /// <param name="TvstFiles">Episode file names for the zip of the second source (with season).</param>
    /// <param name="Releases">The release list of the container, season form first (F-M374).</param>
    /// <param name="Name">The pack name without extension.</param>
    /// <param name="Fingerprint">F-M466: the fingerprint of the members.</param>
    /// <param name="TvstZip">
    /// F-M647: the container of the second source, FULLY built — it arises before the slot from the same
    /// members as the SubDL file list, so that both containers go out in the same tick and not
    /// the one arises during the sending of the other. Null when the second source is not in the slot.
    /// </param>
    public sealed record PackPlan(
        string ImdbId,
        int Season,
        string Lang,
        bool Hi,
        IReadOnlyList<Candidate> Ordered,
        IReadOnlyList<(string FileName, string Srt)> SubdlFiles,
        IReadOnlyList<(string FileName, string Srt)> TvstFiles,
        IReadOnlyList<string> Releases,
        string Name,
        string Fingerprint,
        byte[]? TvstZip);

    /// <summary>F-M647: what became of the sending to ONE source.</summary>
    public enum PackSendOutcome
    {
        /// <summary>The container is through at this source.</summary>
        Sent,

        /// <summary>The dry run described it instead of sending it.</summary>
        WouldSend,

        /// <summary>This source did not send it — one of its own gates says no (F-M648).</summary>
        Skipped,

        /// <summary>The source refused it (container or duplicate) — the other source is untouched.</summary>
        Refused,

        /// <summary>No verdict: no sending, no store entry, the pair stays open (F-M649).</summary>
        LeftOpen,

        /// <summary>The sending failed — without refusal, without verdict.</summary>
        Failed,
    }

    /// <summary>
    /// F-M647: the result of one sending. The pipeline merges the results of the slot into ONE row
    /// per pair (F-M648) — therefore every sending carries only its short reason.
    /// </summary>
    /// <param name="Source">The source of this sending.</param>
    /// <param name="Outcome">What became of it.</param>
    /// <param name="Detail">The short reason for the row ("upload switch off", "refused 20.11.2026 (duplicate upload)").</param>
    /// <param name="SinglesFallback">
    /// True when the singles of this season may replace the refused container (F-M644, F-M442).
    /// The fill path passes nothing up — there everything is already above.
    /// </param>
    public sealed record PackSend(string Source, PackSendOutcome Outcome, string Detail, bool SinglesFallback = false)
    {
        /// <summary>True when the container reached this source (dry run included).</summary>
        public bool Delivered => Outcome is PackSendOutcome.Sent or PackSendOutcome.WouldSend;
    }


    private readonly ScribeApiClient _api;
    private readonly ContentHashRegistry _registry;
    private readonly ILogger _logger;
    private readonly PluginConfiguration _config;
    private readonly IReadOnlyDictionary<(string ImdbId, int Season), IReadOnlyList<int>> _complete;
    private readonly ISet<(string ImdbId, int Season)> _packable;
    private readonly Dictionary<(string ImdbId, int Season, string Lang, bool Hi), List<Candidate>> _buffers = new();
    private readonly Action<string, int> _countUploaded;
    private readonly Action<string, int>? _countPackUploaded;
    private readonly Action<int> _countFailed;
    private readonly Action<string> _reportDone;
    private readonly IPackFiller? _filler;

    /// <summary>
    /// F-M687: the engines of this run — the sending asks them for the key of the source instead of
    /// comparing a name. Without a registry (tests, legacy callers) there is no sending.
    /// </summary>
    private readonly Sources.SourceRegistry? _sources;
    /// <summary>
    /// F-M406 (operator order 02.11.2026): the run's progress heartbeat. The watchdog aborts a run
    /// after six minutes without one, and the pack loop used to build silently — it was killed at
    /// eleven to twelve minutes with a dozen packs done, which read like "the plugin only manages
    /// five percent". The loop now reports every episode it works on.
    /// </summary>
    private readonly Action? _progress;

    /// <summary>
    /// Initializes a new instance of the <see cref="SeasonPackCoordinator"/> class.
    /// </summary>
    /// <param name="api">SubDL client.</param>
    /// <param name="registry">Content hash registry.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="complete">Seasons that are complete, with their aired episode set.</param>
    /// <param name="packable">
    /// Seasons whose QUEUED episodes cover the whole aired season. Only those are buffered: a season
    /// whose other episodes are already up individually cannot become a pack, and making it wait for
    /// the end of the run would delay its uploads for nothing (F-M373).
    /// </param>
    /// <param name="countUploaded">Called with (season label, number uploaded) after a pack.</param>
    /// <param name="countFailed">Called with the number of failed episodes.</param>
    /// <param name="reportDone">Called with an item id whose position is done.</param>
    /// <param name="countPackUploaded">
    /// F-M759: called with the season label after ONE accepted container. Passed when the caller counts
    /// season packs in their own counter instead of adding the members to the subtitle counter — the
    /// members of an accepted zip are then counted nowhere else. Null keeps the old behaviour.
    /// </param>
    /// <param name="filler">
    /// F-M389: supplies the episodes a buffer does not cover, from subtitles that are already
    /// uploaded. Null keeps the pre-02.11.2026 behaviour byte for byte: an incomplete buffer goes
    /// up the single way.
    /// </param>
    public SeasonPackCoordinator(
        ScribeApiClient api,
        ContentHashRegistry registry,
        ILogger logger,
        PluginConfiguration config,
        IReadOnlyDictionary<(string ImdbId, int Season), IReadOnlyList<int>> complete,
        ISet<(string ImdbId, int Season)> packable,
        Action<string, int> countUploaded,
        Action<int> countFailed,
        Action<string> reportDone,
        IPackFiller? filler = null,
        Action? progress = null,
        Sources.SourceRegistry? sources = null,
        Action<string, int>? countPackUploaded = null)
    {
        _api = api;
        _registry = registry;
        _logger = logger;
        _config = config;
        _complete = complete;
        _packable = packable;
        _countUploaded = countUploaded;
        _countPackUploaded = countPackUploaded;
        _countFailed = countFailed;
        _reportDone = reportDone;
        _filler = filler;
        _progress = progress;
        _sources = sources;
    }

    /// <summary>True when this season is complete AND fully queued, therefore worth buffering.</summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <returns>True when buffering applies.</returns>
    public bool ShouldBuffer(string? imdbId, int season)
        => !string.IsNullOrWhiteSpace(imdbId) && season > 0
           && _complete.ContainsKey((imdbId!, season))
           && _packable.Contains((imdbId!, season));

    /// <summary>
    /// Adds an episode's candidate to its buffer and uploads the pack as soon as the buffer holds
    /// every aired episode.
    /// </summary>
    /// <param name="candidate">The candidate.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    public async Task AddAsync(Candidate candidate, CancellationToken ct)
    {
        var key = (candidate.ImdbId, candidate.Season, candidate.Lang, candidate.HearingImpaired);
        if (!_buffers.TryGetValue(key, out var list))
        {
            list = new List<Candidate>();
            _buffers[key] = list;
        }

        // One position per episode — a second track of the same language on the same episode cannot
        // be expressed in a pack, so it goes up single (the caller only buffers the first one).
        if (list.All(c => c.Episode != candidate.Episode))
        {
            list.Add(candidate);
        }

        var aired = _complete[(candidate.ImdbId, candidate.Season)];
        if (list.Count >= aired.Count)
        {
            _buffers.Remove(key);
            // F-M656: the source of the buffer is named — the buffer is the SubDL path,
            // the tvst container goes via the endpoint (F-M642).
            await UploadAsync(key, list, aired, ct, PackEntity.SubdlSource).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Closes the run: every buffer that never got full because an episode was missing, failed a
    /// gate or carried no subtitle for that language goes up the single way.
    /// <para>
    /// F-M389 (operator order 02.11.2026): before that, an incomplete buffer is offered the filler.
    /// An episode whose subtitle is ALREADY on SubDL does not have to be in this run for the season
    /// to be a pack — it is fetched from the library, gated and proven, and then joins the buffer.
    /// Only when EVERY missing episode fills is the pack sent; a season that cannot be completed
    /// stays single, exactly as before, because a partial pack is a false claim.
    /// </para>
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    public async Task FlushAsync(CancellationToken ct)
    {
        foreach (var entry in _buffers.ToList())
        {
            _buffers.Remove(entry.Key);
            var aired = _complete[(entry.Key.ImdbId, entry.Key.Season)];
            if (entry.Value.Count >= aired.Count)
            {
                // F-M656: the source of the buffer is named — the buffer is the SubDL path, the
                // tvst container goes via the endpoint (F-M642).
                await UploadAsync(entry.Key, entry.Value, aired, ct, PackEntity.SubdlSource).ConfigureAwait(false);
                continue;
            }

            if (await TryFillAsync(entry.Key, entry.Value, aired, ct).ConfigureAwait(false))
            {
                continue;
            }

            LogUtil.Normal(
                _logger,
                "[Sub Scribe] season pack skipped — {Imdb} S{Season} [{Lang}]: {Have} of {Want} episode(s), the rest stays single.",
                entry.Key.ImdbId, entry.Key.Season, SeasonPack.LangTag(entry.Key.Lang, entry.Key.Hi), entry.Value.Count, aired.Count);
            // BOOKKEEPING (stays): the buffer path is the path that knows ONE source — it collects and
            // sends per (season, language, variant) for SubDL (the three `PackEntity.SubdlSource` above).
            // The key thus says where the singles go; no comparison, but the source of this
            // path.
            await UploadSinglesAsync(entry.Value, PackEntity.SubdlSource, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// F-M389: completes an incomplete buffer from the subtitles that are already uploaded, and
    /// sends it as a pack when every missing episode arrived.
    /// <para>
    /// The buffer always holds at least one NEW candidate — it exists only because something was
    /// added to it — so a season whose subtitles are all up never reaches this point, and no
    /// "nothing to send" branch is needed. What the filler adds is filler-only: it is asked per
    /// missing episode, in episode order, and the first null ends the attempt. Half a season is not
    /// a pack, and neither is a pack whose one doubtful member was quietly left out.
    /// </para>
    /// </summary>
    /// <param name="key">Buffer key.</param>
    /// <param name="buffer">The candidates this run collected.</param>
    /// <param name="aired">Aired episode set of the season.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when the buffer went up as a pack; false when the singles path has to do it.</returns>
    private async Task<bool> TryFillAsync(
        (string ImdbId, int Season, string Lang, bool Hi) key,
        List<Candidate> buffer,
        IReadOnlyList<int> aired,
        CancellationToken ct)
    {
        if (_filler == null)
        {
            return false;
        }

        var missing = SeasonPack.Uncovered(aired, buffer.Select(c => c.Episode));
        var filled = new List<Candidate>(missing.Count);
        foreach (int episode in missing)
        {
            ct.ThrowIfCancellationRequested();
            var candidate = await _filler
                .FillAsync(key.ImdbId, key.Season, episode, key.Lang, key.Hi, ct)
                .ConfigureAwait(false);
            if (candidate == null)
            {
                // One episode that cannot join is enough: the season goes up as singles. The filler
                // has named the episode and the reason already, so nothing is guessed here.
                return false;
            }

            filled.Add(candidate);
        }

        if (filled.Count == 0)
        {
            return false;
        }

        LogFilled(key, filled.Count, buffer.Count);
        // F-M656: derselbe Puffer, dieselbe Quelle — ausdruecklich, nicht per Vorgabewert.
        await UploadAsync(key, buffer.Concat(filled).ToList(), aired, ct, PackEntity.SubdlSource).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// F-M611 (operator order 18.11.2026: "1x is ok. Then save verdict and status, when the
    /// status changes, try again to form a pack"): the signature of the season — air count plus
    /// size and storage date of every episode file. As long as it stays the same, a reached
    /// "no pack" verdict is obeyed; if it changes, it is checked anew.
    /// </summary>
    public Func<string, int, string>? SeasonSignature { get; set; }

    /// <summary>
    /// F-M611: the reason why this fill attempt produced no pack — null when it succeeded or
    /// there was nothing to do. The caller writes it as a verdict into the store.
    /// </summary>
    public string? LastRefusal { get; private set; }

    /// <summary>
    /// F-M1010: true when the reason of this failure has nothing to do with the language — an episode
    /// that does not lie in the library at all is missing for EVERY language alike. Such verdicts belong
    /// to the season, not to the pair: measured on 13.12.2026, 408 pair verdicts stood for 100 seasons,
    /// and every language searched the same missing film once more.
    /// </summary>
    public bool LastRefusalIndependentOfLanguage { get; private set; }

    /// <summary>
    /// F-M648: the reason why the pair stayed without a container, IF it is not yet on the
    /// normal level (for instance a stored verdict that so far stood only on detail). The
    /// pipeline writes its one row per pair from it. Empty when the reason has already been written.
    /// </summary>
    public string? LastSkipReason { get; private set; }

    /// <summary>
    /// F-M647: collects the members of ONE pair and reaches the content verdicts — ONCE for all
    /// sources of the slot.
    /// <para>
    /// The verdicts reached here concern the CONTENT and thus both sources together (F-M648):
    /// season not complete, language not in every aired episode, episode N cannot
    /// take part, quality/frame rate not uniform, text stems from a download of one of our
    /// sources (F-M487), HI/plain separated. Each of these was reached twice until 12.2.0.8 — once per source,
    /// in two separate phases. The extraction also runs once.
    /// </para>
    /// <para>
    /// What a source has of its OWN is decided by the slot: "the container already lies with it"
    /// (<c>HasPack</c> per source) and "its refusal stands with an unchanged signature" (F-M650)
    /// exclude it already here, before anything is collected; in the sending
    /// <see cref="SendAsync"/> decides via its upload switch
    /// (F-M495), its remembered refusal (F-M644, with signature since F-M650) and its own preconditions (tvst: language, TMDb identifier, series entry,
    /// closed title; SubDL: the duplicate verdict of the source itself).
    /// </para>
    /// <para>
    /// F-M389 (operator order 02.11.2026, revised the same day): the members of a season the queue no
    /// longer touches come from <see cref="IPackFiller"/>, which runs the single path's gates and
    /// demands the content be known — a pack is never INVENTED. A season that cannot be completed from
    /// what is up sends nothing at all, and this step re-sends no singles when a container is refused:
    /// those subtitles are already on the source.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Series.</param>
    /// <param name="season">Season.</param>
    /// <param name="lang">Language of the container.</param>
    /// <param name="hi">HI variant of the container.</param>
    /// <param name="sources">
    /// The sources that may send in this slot. They decide whether anything is unpacked at all:
    /// only when EVERY one of them already has the container is there nothing to do here (F-M647).
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// The finished plan, or null — then <see cref="LastRefusal"/> names the stored verdict and
    /// <see cref="LastSkipReason"/> the reason that is not yet on the normal level.
    /// </returns>
    // F-M1022 (stage 2 of the concept paper, first step): measure the season phase BEFORE a
    // state store is built. Measured 13.12.2026: around 1,300 decisions per run, each about
    // 0.8 s — without measurement every rebuild would be a guess. The counters only measure.
    private static long _hasPackTicks, _hasPackN, _sprachTorTicks, _sprachTorN,
        _vollTicks, _vollN, _gleichTicks, _gleichN, _fuellTicks, _fuellN;

    /// <summary>F-M1022: resets the measurement (start of a run).</summary>
    public static void ResetPhaseStats()
    {
        _hasPackTicks = _hasPackN = _sprachTorTicks = _sprachTorN = 0;
        _vollTicks = _vollN = _gleichTicks = _gleichN = _fuellTicks = _fuellN = 0;
    }

    /// <summary>F-M1022: one whole decision, as the run sees it.</summary>
    /// <param name="ticks">Duration in ticks.</param>
    public static void NoteFill(long ticks)
    {
        _fuellTicks += ticks;
        _fuellN++;
    }

    /// <summary>F-M1022: the measurement as text for the closing line.</summary>
    /// <returns>Numbers, or null when nothing was measured.</returns>
    public static string? PhaseStats()
    {
        static long Ms(long ticks) => (long)(ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
        if (_hasPackN + _vollN + _gleichN + _fuellN == 0)
        {
            return null;
        }

        return $"has-pack {_hasPackN}x {Ms(_hasPackTicks)} ms, language gate {_sprachTorN}x {Ms(_sprachTorTicks)} ms, "
            + $"completeness {_vollN}x {Ms(_vollTicks)} ms, uniformity {_gleichN}x {Ms(_gleichTicks)} ms, "
            + $"fill {_fuellN}x {Ms(_fuellTicks)} ms";
    }

    public async Task<PackPlan?> FillAsync(
        string imdbId, int season, string lang, bool hi,
        IReadOnlyList<string>? sources, CancellationToken ct)
    {
        var key = (imdbId, season, lang, hi);
        LastRefusal = null;
        LastSkipReason = null;
        LastRefusalIndependentOfLanguage = false;
        IReadOnlyList<string> quellen = sources is { Count: > 0 } ? sources : new[] { PackEntity.SubdlSource };

        if (_filler == null || !_complete.TryGetValue((imdbId, season), out var aired))
        {
            LastSkipReason = "the season is not complete in the library";
            return null;
        }

        // F-M415 (operator order 02.11.2026): the decision belongs BEFORE the extraction. Is this
        // season already up as a pack, the run does not extract anything for it — it used to pull
        // every episode out of every file first and only then notice that there was nothing to do.
        // F-M647: the question now applies PER SOURCE. Only when EVERY source of the slot has the container
        // is nothing unpacked; if only one has it, the slot collects for the other.
        // F-M650: the list of sources WITHOUT a container is built once — the HasPack gate and the
        // refusal gate below work on the same list.
        //
        // F-M895 (operator decision 03.12.2026): the gate now asks for the VERSION. The
        // note leads — if a verdict exists for one source that was written for another version of the
        // season (episodes swapped, new episode there), it does not apply to this run,
        // and the note of THIS source is reset. Nothing is deleted: the verdict falls,
        // the member row stays.
        string? fassungJetzt = SeasonSignature?.Invoke(imdbId, season);
        long taktHasPack = System.Diagnostics.Stopwatch.GetTimestamp();
        var ohnePack = _registry != null
            ? quellen.Where(s => !_registry.HasPack(imdbId, season, lang, hi, s, fassungJetzt)).ToList()
            : quellen.ToList();
        _hasPackTicks += System.Diagnostics.Stopwatch.GetTimestamp() - taktHasPack;
        _hasPackN++;

        if (_registry != null)
        {
            foreach (string quelle in ohnePack)
            {
                // A verdict that stands but describes another version: reset. `GetPack`
                // also delivers the row when only the members still stand.
                if (_registry.GetPack(imdbId, season, lang, hi, quelle) is not { } alteZeile
                    || !string.IsNullOrWhiteSpace(alteZeile.RefusalReason))
                {
                    continue;
                }

                // F-M975: the mark is there, but without an identifier — it no longer closes the season.
                if (string.Equals(quelle, Jellyfin.Plugin.SubScribe.Data.PackEntity.SubdlSource, StringComparison.OrdinalIgnoreCase)
                    && string.IsNullOrWhiteSpace(alteZeile.PackId))
                {
                    LogUtil.Detail(
                        _logger,
                        "[Sub Scribe] season pack — {Imdb} S{Season} [{Lang}]: the note for {Source} has no upload recorded, so it does not close the season; the container is offered again (F-M975).",
                        imdbId, season, SeasonPack.LangTag(lang, hi), quelle);
                }

                if (_registry.ResetPackMark(imdbId, season, lang, hi, quelle))
                {
                    LogUtil.Normal(
                        _logger,
                        "[Sub Scribe] season pack version changed — the note for {Source} is reset, the season is open again: {Imdb} S{Season} [{Lang}] (F-M895).",
                        quelle, imdbId, season, SeasonPack.LangTag(lang, hi));
                }
            }
        }

        // F-M741 (finding 24.11.2026): a source that does NOT carry this language is not a MISSING
        // source. Until now the language report stood only in the send step (F-M538): the collector unpacked
        // the whole season for a source that can never accept the container, and then threw it
        // away. Measured on one day: 633 lines "the collector builds it for tvst", of which 42 pairs in
        // languages that tvsubtitles does not carry (ID, BN, HR …), and tt32020831 nine times per language.
        // No verdict closed the pair, because nothing was ever refused — it stayed open for ever.
        // The table of the source is a fixed value; asking it BEFORE collecting costs nothing.
        long taktSprach = System.Diagnostics.Stopwatch.GetTimestamp();
        var sprachLos = ohnePack.Where(s => !Sources.SourceLanguages.NimmtSprache(s, lang)).ToList();
        var fehlt = ohnePack.Where(s => Sources.SourceLanguages.NimmtSprache(s, lang)).ToList();
        _sprachTorTicks += System.Diagnostics.Stopwatch.GetTimestamp() - taktSprach;
        _sprachTorN++;

        if (_registry != null)
        {
            if (ohnePack.Count == 0)
            {
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack skipped — {Imdb} S{Season} [{Lang}]: already up as a pack at {Sources}, nothing is extracted (F-M647).",
                    imdbId, season, SeasonPack.LangTag(lang, hi), JoinSources(quellen));
                LastSkipReason = null;
                return null;
            }

            if (fehlt.Count == 0)
            {
                // All sources without a container do not carry this language — there is nothing to build and
                // nothing to unpack. Until now this case ran into the HasPack gate above and reported
                // "already up as a pack", although the other source never had the container.
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack skipped — {Imdb} S{Season} [{Lang}]: no source carries this language ({Sources}), nothing is extracted (F-M741).",
                    imdbId, season, SeasonPack.LangTag(lang, hi), JoinSources(sprachLos));
                LastSkipReason = null;
                return null;
            }

            if (sprachLos.Count > 0)
            {
                LogUtil.Detail(
                    _logger,
                    "[Sub Scribe] season pack — {Imdb} S{Season} [{Lang}]: {Count} source(s) do not carry this language ({SprachLos}); the collector builds it for {Missing} (F-M741).",
                    imdbId, season, SeasonPack.LangTag(lang, hi), sprachLos.Count,
                    JoinSources(sprachLos), JoinSources(fehlt));
            }

            if (fehlt.Count < quellen.Count - sprachLos.Count)
            {
                LogUtil.Detail(
                    _logger,
                    "[Sub Scribe] season pack — {Imdb} S{Season} [{Lang}]: {Have} of {Rest} source(s) already hold the container ({HaveList}); the collector builds it for {Missing} (F-M647).",
                    imdbId, season, SeasonPack.LangTag(lang, hi), quellen.Count - sprachLos.Count - fehlt.Count, quellen.Count - sprachLos.Count,
                    JoinSources(quellen.Where(x => !fehlt.Contains(x) && !sprachLos.Contains(x)).ToList()), JoinSources(fehlt));
            }
        }

        // F-M611/F-M650: the signature of the season — air count plus size and storage date of every
        // episode file. It is fetched ONCE and carries two gates here: the standing refusal of a
        // source (F-M650) and the stored content verdict (F-M611).
        string? fillSignatur = fassungJetzt ?? SeasonSignature?.Invoke(imdbId, season);

        // F-M650: a REFUSED source is closed as long as the signature is the same. The
        // refusal (F-M644) carries its reason, its date and — new — the signature on which it
        // rests. Thereby the verdict stands BEFORE the collecting: until 12.2.0.9 every episode was
        // still unpacked for a refused pair, only to report "fingerprint unchanged, nothing is re-sent"
        // at the end. If no source stays open, nothing is collected and nothing is unpacked.
        if (_registry != null && !string.IsNullOrEmpty(fillSignatur) && fehlt.Count > 0)
        {
            var geschlossen = new List<string>();
            var offen = new List<string>();
            foreach (string quelle in fehlt)
            {
                if (_registry.PackRefusalStands(imdbId, season, lang, hi, quelle, fillSignatur))
                {
                    geschlossen.Add(DescribePackRefusal(imdbId, season, lang, hi, quelle));
                }
                else
                {
                    offen.Add(quelle);
                }
            }

            if (geschlossen.Count > 0 && offen.Count == 0)
            {
                // ONE row per pair (F-M648): it names the pair and PER SOURCE the reason. It stands
                // here on the normal level, therefore LastSkipReason stays empty — otherwise the
                // pipeline would write a second row for the same pair from it.
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack skipped — {Imdb} S{Season} [{Lang}]: no source left open — {Reasons}, signature unchanged, nothing is extracted (F-M650).",
                    imdbId, season, SeasonPack.LangTag(lang, hi), string.Join("; ", geschlossen));
                LastSkipReason = null;
                return null;
            }

            if (geschlossen.Count > 0)
            {
                // One part of the slot is closed, the rest collects: the container arises for the open
                // sources. On detail, because the pair gets its one row only with the sending.
                LogUtil.Detail(
                    _logger,
                    "[Sub Scribe] season pack — {Imdb} S{Season} [{Lang}]: {Closed} of {Missing} missing source(s) stand refused with an unchanged signature ({Reasons}); the collector builds it for {Remaining} (F-M650).",
                    imdbId, season, SeasonPack.LangTag(lang, hi), geschlossen.Count, fehlt.Count,
                    string.Join("; ", geschlossen), JoinSources(offen));
            }
        }

        // F-M611: if the verdict "no pack" already stands and nothing changed in the files, nothing
        // is unpacked at all. Exactly for that the signature exists.
        // F-M657: BOTH name spaces are asked — the one of the collector (|fill) and the one of the plan.
        int bekannt = _registry is null ? 0 : _registry.EpisodesWithLanguage(imdbId, season, lang, hi).Count;
        if (!string.IsNullOrEmpty(fillSignatur)
            && Registry.PackSeasonStore.StillImpossibleAny(
                imdbId, season, SeasonPack.LangTag(lang, hi), fillSignatur!, bekannt,
                out string altGrund, out _))
        {
            // F-M651 (operator finding 20.11.2026: "Is already unstructured"): additionally a row of its
            // own "unchanged since the last judgement — nothing extracted" stood here. It said
            // the same as the one row per pair, only in a second wording — in the run of
            // 20.11. 379 of 382 retired pairs had BOTH rows. The reason now travels
            // exclusively via LastSkipReason into the one row per pair (F-M648); nothing is
            // written twice.
            LastSkipReason = $"no pack ({altGrund}), the verdict is stored with the files' signature (F-M611)";
            return null;
        }

        // F-M416 (operator order 02.11.2026): completeness is a property of the LANGUAGE, and the
        // state already answers it. A season can be complete for EN and incomplete for DE because
        // two episodes carry no German track; asking "is every aired episode known with this
        // language" costs one look into the store and saves the whole extraction when the answer is
        // no. The remaining episodes still go up — as singles, not as a pack.
        // F-M442: what counts is what is REALLY up — the skip messages used to say "nothing is re-sent —
        // it is already up" even for a season whose singles had never been uploaded.
        long taktVoll = System.Diagnostics.Stopwatch.GetTimestamp();
        var upNow = _registry != null
            ? _registry.EpisodesWithLanguage(imdbId, season, lang, hi)
            : new List<int>();
        _vollTicks += System.Diagnostics.Stopwatch.GetTimestamp() - taktVoll;
        _vollN++;
        string stateSentence = upNow.Count >= aired.Count
            ? $"all {aired.Count} episode(s) up as singles (status only, not a reason — F-M585)"
            : $"{upNow.Count} of {aired.Count} episode(s) are up, the remaining {aired.Count - upNow.Count} go up as singles after this pass";

        if (_registry != null)
        {
            var withLanguage = upNow;
            if (!SeasonPack.IsComplete(aired, withLanguage))
            {
                // F-M433 (operator order 03.11.2026, "wieso geht Tracker einzeln hoch?"): the store only
                // knows what was already uploaded or observed. A season whose texts are going up for the
                // FIRST time looked like a season without that language — the pack was refused and every
                // episode went up as a single, straight from its file.
                // F-M1175: the files are no longer asked one by one. The census says once which languages
                // each episode carries; it costs a header read, not an extraction, and it cannot answer
                // "nothing" just because Jellyfin has not looked into a fresh file yet.
                bool wholeSeason = _filler.SeasonCensusCarries(
                    imdbId, season, aired, lang, hi, out int carried, out string missingEpisodes);

                if (!wholeSeason)
                {
                    LogUtil.Normal(
                        _logger,
                        "[Sub Scribe] season pack skipped — {Imdb} S{Season} [{Lang}]: {Have} of {Aired} episode(s) carry this language in the store, the census finds {Carried} of {Aired} and misses {Missing} — no pack for it, this pass sends nothing.",
                        imdbId, season, SeasonPack.LangTag(lang, hi), withLanguage.Count, aired.Count, carried, aired.Count, missingEpisodes);

                    // F-M1175: NO verdict is written here. The old one ("the files do not carry this
                    // language") was written from a live stream question that answers "nothing" right
                    // after arrival — and it then refused the season for good. The census goes stale by
                    // itself when a file changes, so the next run asks again.
                    LastRefusal = "the census does not find this language in every aired episode";
                    LastRefusalIndependentOfLanguage = false;
                    return null;
                }

                if (!SeasonPack.IsComplete(aired, withLanguage))
                {
                    LogUtil.Normal(
                        _logger,
                        "[Sub Scribe] season pack planned from the files — {Imdb} S{Season} [{Lang}]: the store knows {Have} of {Aired}, the census finds it in all {Aired} file(s) (F-M1175).",
                        imdbId, season, SeasonPack.LangTag(lang, hi), withLanguage.Count, aired.Count, aired.Count);
                }
            }
        }

        // F-M442 (operator 04.11.2026, "improvement proposals 1 to 4"): quality and frame rate are
        // readable from the path and the stream list — the uniformity check runs BEFORE the first
        // extraction instead of after all of them. Measured 04.11.2026: a season with 7x 23,976 and
        // 3x 23,809 fps had every one of its ten files extracted and was refused afterwards.
        long taktGleich = System.Diagnostics.Stopwatch.GetTimestamp();
        var spread = new List<(int Episode, string? Quality, string? Framerate)>(aired.Count);
        foreach (int episode in SeasonPack.AiredNumbers(aired))
        {
            var (quality, framerate) = _filler.SourceFacts(imdbId, season, episode);
            if (string.IsNullOrWhiteSpace(quality) || string.IsNullOrWhiteSpace(framerate))
            {
                spread.Clear();
                break;
            }

            spread.Add((episode, quality, framerate));
        }

        _gleichTicks += System.Diagnostics.Stopwatch.GetTimestamp() - taktGleich;
        _gleichN++;

        if (spread.Count == aired.Count)
        {
            var qualities = spread.Select(x => x.Quality!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var framerates = spread.Select(x => x.Framerate!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (qualities.Count > 1 || framerates.Count > 1)
            {
                var deviating = spread
                    .Where(x => !string.Equals(x.Quality, qualities[0], StringComparison.OrdinalIgnoreCase)
                             || !string.Equals(x.Framerate, framerates[0], StringComparison.OrdinalIgnoreCase))
                    .Select(x => $"S{key.season:00}E{x.Episode:00} ({x.Quality}/{x.Framerate})")
                    .ToList();
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack skipped before any extraction — {Imdb} S{Season} [{Lang}]: {QualityCount} quality level(s) and {FramerateCount} frame rate(s) across {Aired} episode(s); {Deviating} carries another source, and {State} (F-M442).",
                    key.imdbId, key.season, key.lang, qualities.Count, framerates.Count, aired.Count,
                    string.Join(", ", deviating.Take(6)), stateSentence);
                return null;
            }
        }

        // F-M600 (operator approval 18.11.2026: "Yes", after the measurement "8 attempts, 45.7 s, 0 packs"):
        // before the first episode is unpacked, the pack asks the store whether an episode cannot
        // join anyway — no track of this language, or all tracks already locked. A pack that fails at
        // episode 3 has unpacked episodes 1 and 2 for nothing before (tt9737326: 20 s). The reason
        // is named so that the row does not look like a silent outage.
        foreach (int episode in SeasonPack.AiredNumbers(aired))
        {
            ct.ThrowIfCancellationRequested();
            if (_filler.EpisodeCannotJoin(imdbId, season, episode, lang, hi, out string vorabGrund))
            {
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack skipped before any extraction — {Imdb} S{Season} [{Lang}]: episode {Episode} cannot join ({Reason}), and {State} (F-M600).",
                    imdbId, season, SeasonPack.LangTag(lang, hi), episode, vorabGrund, stateSentence);
                Refuse(imdbId, season, lang, hi, $"episode {episode} cannot join ({vorabGrund})",
                    independentOfLanguage: _filler.LastCannotJoinIndependentOfLanguage);
                return null;
            }
        }

        var group = new List<Candidate>(aired.Count);
        foreach (int episode in SeasonPack.AiredNumbers(aired))
        {
            ct.ThrowIfCancellationRequested();
            _progress?.Invoke(); // F-M406: an episode being extracted is progress, not a stall
            var candidate = await _filler.FillAsync(imdbId, season, episode, lang, hi, ct).ConfigureAwait(false);
            if (candidate == null)
            {
                // Half a season is not a pack, and there is nothing to send the single way: the
                // episode's subtitle is up already or it never was — either way this run is done.
                // F-M659: if the pass itself was broken (ffmpeg exit, even singly), that is a
                // circumstance of the run and NO verdict — then no marker is written, otherwise
                // a one-off extraction error would lock the pair for all future runs.
                if (_filler?.LastFillInconclusive == true)
                {
                    LogUtil.Normal(
                        _logger,
                        "[Sub Scribe] season pack skipped — {Imdb} S{Season} [{Lang}]: episode {Episode} could not be read (the extraction itself failed), no verdict is stored, and {State} (F-M659).",
                        imdbId, season, SeasonPack.LangTag(lang, hi), episode, stateSentence);
                    LastRefusal = "the extraction of episode " + episode.ToString(System.Globalization.CultureInfo.InvariantCulture) + " failed";
                    return null;
                }

                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack skipped — {Imdb} S{Season} [{Lang}]: episode {Episode} cannot join, and {State} (F-M442).",
                    imdbId, season, SeasonPack.LangTag(lang, hi), episode, stateSentence);
                Refuse(imdbId, season, lang, hi, $"episode {episode} cannot join");
                return null;
            }

            group.Add(candidate);
        }

        // One release, one quality, one frame rate — the check of the buffered path applies here
        // too, and it is asked BEFORE the upload: a season of mixed sources is not a pack, and
        // re-sending it as singles would only duplicate what is already up.
        if (!Uniform(group))
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] season pack skipped — {Imdb} S{Season} [{Lang}]: the episodes do not share one source, and {State} (F-M442).",
                imdbId, season, SeasonPack.LangTag(lang, hi), stateSentence);
            return null;
        }

        LogFilled(key, group.Count, 0);

        // F-M397/F-M487 (operator order 02.11.2026): comes ANY member of this pack from one of our own
        // sources — a subtitle we downloaded, or a member we unpacked out of a downloaded pack — the
        // whole season is not packed. Not just that member: the operator's rule is "one srt of SubDL
        // origin kills the pack", because a container built around such text is a re-upload by
        // construction. F-M648: that is a verdict about the CONTENT and applies to both sources — it stands
        // here for that reason and no longer in the sending (before, it fell once per source).
        var ausQuellen = MembersFromOurSources(group, season);
        if (ausQuellen.Count > 0)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] season pack refused — {Imdb} S{Season} [{Lang}]: {Count} member(s) came from a download of one of our sources ({Episodes}); a pack is never built around those (F-M487).",
                imdbId, season, SeasonPack.LangTag(lang, hi), ausQuellen.Count, string.Join(", ", ausQuellen.Take(5)));
            return null;
        }

        // F-M687: which container form a source takes is said by its engine (capability "takes the finished
        // container"). Without a registry (tests, legacy callers) the known key remains — that
        // is then a statement about the PLAN, not about a sending path.
        return PlanOf(key, group, quellen.Any(TakesPrebuiltPack));
    }

    /// <summary>
    /// F-M687: does the source of this key take the finished container (an archive)? The question goes to
    /// the registry; without a registry the known key is read (bookkeeping of the container form).
    /// </summary>
    /// <param name="source">The source key.</param>
    /// <returns>True when this source expects an archive.</returns>
    private bool TakesPrebuiltPack(string source)
        => _sources?.ByKey(source)?.Capabilities.TakesPrebuiltPack
            ?? string.Equals(source, PackEntity.TvSubtitlesSource, StringComparison.Ordinal);



    /// <summary>F-M611/F-M657: the verdict "no pack" is stored with a signature so that the next run does not unpack again. The name space stands ONCE in the store.</summary>
    private const string FillTagSuffix = Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.FillTagSuffix;

    /// <summary>
    /// F-M687 (previously F-M643): the sending of a season container goes as an ORDER to the engine of the
    /// source — the same path for every source of the slot. The coordinator collects, checks and builds; the
    /// question "what does THIS source need for its payload" (series title, year, series number, gates)
    /// is answered by the RUN, because only it knows them. If the recipient is not set, the order is
    /// built here (suite, legacy callers) — sent it is in both cases at the same place.
    /// </summary>
    public Func<PackPlan, Sources.ISourceEngine, CancellationToken, Task<Sources.SourcePackRequest>>? PackRequest { get; set; }

    /// <summary>
    /// F-M643: what the pack has to hand over to the second source — the finished container and everything that
    /// the sending has to say about the season. The recipient resolves the series title and sends;
    /// what it needs for that stands here and is not guessed from the zip.
    /// </summary>
    /// <param name="ImdbId">Series.</param>
    /// <param name="TmdbId">TMDb identifier of the series, when known.</param>
    /// <param name="Season">Season.</param>
    /// <param name="Lang">Language of the container (one language per pack).</param>
    /// <param name="Hi">HI variant of the container — never mixed.</param>
    /// <param name="ZipName">File name of the container; must end in <c>.zip</c>.</param>
    /// <param name="Zip">The bytes of the container.</param>
    /// <param name="Episodes">The episodes in the container, ascending.</param>
    /// <param name="Release">The pack name for the release field of the site.</param>
    /// <param name="Quality">Documented quality code of the season (F-M344).</param>
    /// <param name="MediaHash">Media hash of an episode — the series number is looked up via it in the store.</param>
    /// <param name="MediaPath">Path of an episode — fallback for the series number (F-M517).</param>
    public sealed record TvPackTransfer(
        string ImdbId,
        string? TmdbId,
        int Season,
        string Lang,
        bool Hi,
        string ZipName,
        byte[] Zip,
        IReadOnlyList<int> Episodes,
        string Release,
        string Quality,
        string? MediaHash,
        string? MediaPath);

    /// <summary>
    /// F-M611: notes a failure and writes it as a verdict into the store. Without that the same
    /// season was unpacked <b>17 times in one day</b> on 18.11.2026 and aborted at the same episode
    /// every time — the finding was known, only not stored.
    /// </summary>
    /// <param name="imdbId">Series.</param>
    /// <param name="season">Season.</param>
    /// <param name="lang">Language.</param>
    /// <param name="hi">HI variant.</param>
    /// <param name="reason">Why no pack arises.</param>
    private void Refuse(string imdbId, int season, string lang, bool hi, string reason, bool independentOfLanguage = false)
    {
        LastRefusal = reason;
        LastRefusalIndependentOfLanguage = independentOfLanguage;
        string? signatur = SeasonSignature?.Invoke(imdbId, season);
        if (string.IsNullOrEmpty(signatur))
        {
            return;
        }

        try
        {
            Registry.PackSeasonStore.Put(
                imdbId, season, SeasonPack.LangTag(lang, hi) + FillTagSuffix,
                signatur! + Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.FillSignatureVersion,
                Registry.PackSeasonStore.NoPack, reason);
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] season pack — {Imdb} S{Season} [{Lang}]: no pack ({Reason}); the verdict is stored with the files' signature (F-M611).",
                imdbId, season, SeasonPack.LangTag(lang, hi), reason);

            // F-M1010: a language-independent reason applies to the WHOLE season. It is additionally written
            // to the season so that the next run drops it in the first step (F-M604)
            // instead of searching the same missing episode again per language.
            if (LastRefusalIndependentOfLanguage)
            {
                Registry.PackSeasonStore.Put(
                    imdbId, season, Registry.PackSeasonStore.SeasonTag, signatur!,
                    Registry.PackSeasonStore.NoPack, reason);
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack — {Imdb} S{Season}: the whole season is ruled out ({Reason}) — one verdict instead of one per language (F-M1010).",
                    imdbId, season, reason);
            }
        }
        catch (Exception ex)
        {
            LogUtil.Detail(_logger, "[Sub Scribe] pack verdict not stored: {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// F-M389: the one line that says a pack was completed from material that is already uploaded —
    /// how much came from the registry and how much this run collected.
    /// </summary>
    /// <param name="key">Buffer key.</param>
    /// <param name="filled">Members supplied by the filler.</param>
    /// <param name="fresh">Members this run collected itself (0 for a fill-only pack).</param>
    private void LogFilled((string ImdbId, int Season, string Lang, bool Hi) key, int filled, int fresh)
        => LogUtil.Normal(
            _logger,
            "[Sub Scribe] season pack filled — {Imdb} S{Season} [{Lang}]: {Filled} episode(s) from subtitles already uploaded, {New} from this run.",
            key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi), filled, fresh);

    /// <summary>
    /// F-M647/F-M648: sends the ONE container to ONE source.
    /// <para>
    /// The pipeline starts both sources in the SAME slot and at the same time (<c>Task.WhenAll</c>, with
    /// the same offset of 0-5 % of the transfer tick as the single upload in F-M587). Therefore
    /// this method does not throw: an error or a refusal at this source comes back as a result and
    /// does not end the sending to the other (F-M629).
    /// </para>
    /// <para>
    /// Only the gates of THIS source stand here: "the container already lies with it" (<c>HasPack</c> per
    /// source), its remembered refusal with an identical fingerprint (F-M644), its unchanged
    /// fingerprint (F-M466), its switch (F-M495, in the recipient of the second source) and its own
    /// container form — SubDL builds its zip itself from single files, tvsubtitles.net takes ONE zip
    /// in the season slot.
    /// </para>
    /// <para>
    /// F-M649: if the source reaches its hourly limit, NO verdict and no refusal is
    /// written — the pair stays open, the next run takes it on.
    /// </para>
    /// </summary>
    /// <param name="plan">The collected container (from <see cref="FillAsync"/>).</param>
    /// <param name="source">The source to which this container goes.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What became of THIS sending.</returns>
    public async Task<PackSend> SendAsync(PackPlan plan, string source, CancellationToken ct)
    {
        var key = (plan.ImdbId, plan.Season, plan.Lang, plan.Hi);
        var ordered = plan.Ordered;
        if (ordered.Count == 0)
        {
            return new PackSend(source, PackSendOutcome.Skipped, "no member");
        }

        var first = ordered[0];

        // F-M647: "already lies with THIS source" — the second reason why a pair stays without a container,
        // and the only one that did not already prevent the extraction in FillAsync.
        // F-M895: the same gate as in FillAsync — the version must fit, otherwise the season is open.
        if (_registry != null && _registry.HasPack(
                plan.ImdbId, plan.Season, plan.Lang, plan.Hi, source,
                SeasonSignature?.Invoke(plan.ImdbId, plan.Season)))
        {
            return new PackSend(source, PackSendOutcome.Skipped, "already up as a pack");
        }

        // F-M396: a pack that is already up with exactly these members is not sent again. The fill-only
        // plan has its own guard, but the buffer path had none — so a season whose row says "packed"
        // could still go up a second time just because something was queued for it. Same members and
        // same release means there is nothing new in the container; a NEW episode changes the set and
        // the pack is legitimately sent.
        var recorded = _registry?.GetPack(plan.ImdbId, plan.Season, plan.Lang, plan.Hi, source);
        if (recorded != null)
        {
            // F-M644 (operator specification 20.11.2026: "... singles immediately, pack later"): the source has
            // refused this container once before. As long as the members are the same — the
            // fingerprint is exactly that —, it is not offered again: the refusal is the verdict
            // of the source about THIS content, and a second attempt would get the same answer.
            // It is checked BEFORE the fingerprint memo (F-M466), because its row "nothing is re-sent"
            // would name the wrong reason here: it was very much sent, only refused.
            if (!string.IsNullOrWhiteSpace(recorded.RefusalReason)
                && !string.IsNullOrEmpty(recorded.Fingerprint)
                && string.Equals(recorded.Fingerprint, plan.Fingerprint, StringComparison.Ordinal))
            {
                return new PackSend(
                    source,
                    PackSendOutcome.Skipped,
                    $"refused {recorded.RefusedAt?.ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture) ?? "?"} ({ShortRefusal(recorded.RefusalReason!)})");
            }

            // F-M466 (memo per season + language with a fingerprint): the stored fingerprint is the
            // answer to "is this the pack we already built?". Equal means same members in the same
            // shape — nothing to re-derive, nothing to re-send. A row from before the column existed
            // carries null and falls through to the member comparison below.
            if (!string.IsNullOrEmpty(recorded.Fingerprint)
                && string.Equals(recorded.Fingerprint, plan.Fingerprint, StringComparison.Ordinal))
            {
                return new PackSend(source, PackSendOutcome.Skipped, $"fingerprint {plan.Fingerprint} unchanged, nothing is re-sent");
            }

            string want = string.Join(",", ordered.Select(c => c.Episode).OrderBy(e => e));
            bool sameMembers = string.Equals(recorded.Episodes, want, StringComparison.Ordinal);
            bool sameRelease = string.IsNullOrEmpty(recorded.ReleaseName)
                || string.Equals(recorded.ReleaseName, first.ReleaseName, StringComparison.Ordinal);
            if (sameMembers && sameRelease)
            {
                return new PackSend(source, PackSendOutcome.Skipped, "already up with these members");
            }
        }

        if (_config.DryRun)
        {
            // A dry run answers the question the switch asks — which seasons WOULD go up as a pack —
            // without writing anything to either source.
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] DRY-RUN would upload season pack {Name} — {Count} episode(s), {Imdb} S{Season} [{Lang}], Ef/Ee {From}-{To}, source {Source}",
                plan.Name, ordered.Count, key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi),
                ordered.Min(c => c.Episode), ordered.Max(c => c.Episode), source);
            return new PackSend(source, PackSendOutcome.WouldSend, "dry run");
        }

        // F-M687: the container goes as an ORDER to the engine of THIS source. No name comparison any more:
        // the registry says which engine carries the key, and the capabilities of the engine say whether
        // the order carries the finished container (tvst) or the member files (SubDL).
        Sources.ISourceEngine? engine = _sources?.ByKey(source);
        if (engine is null)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] season pack skipped — {Imdb} S{Season} [{Lang}]: no engine for {Source}, nothing is sent (F-M687).",
                key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi), source);
            return new PackSend(source, PackSendOutcome.Skipped, "no engine for this source");
        }

        Sources.SourcePackRequest vorbereitet = PackRequest is null
            ? NeutralPackRequest(plan, engine)
            : await PackRequest(plan, engine, ct).ConfigureAwait(false);

        if (vorbereitet.Request is null)
        {
            // A gate of the run says no (switch, language, TMDb, title ladder): no error, no
            // evidence, and the other source keeps trying untouched (F-M629/F-M648).
            return new PackSend(source, PackSendOutcome.Skipped, vorbereitet.Refusal ?? "no request");
        }

        // F-M1030 (operator, 14.12.2026: "take the zip file and count the contents"): the number of
        // subtitles comes from the container that REALLY goes out — not from `ordered.Count`.
        // The plan knows how many episodes it wanted to collect; what is counted is what the archive
        // carries. A fully built zip (tvst) is opened for that; if the source builds its
        // container itself from the member files (SubDL), the members with content are
        // its entries. Both cases stand in ONE function (`UploadCount`), so that run and
        // test bench do not drift apart.
        var (_, behaelterUntertitel) = UploadCount.ForDeliveredContainer(
            vorbereitet.Request.Bytes,
            vorbereitet.Request.Members.Count(m => m.Bytes is { Length: > 0 }));
        LogUtil.Detail(
            _config.LogMode,
            _logger,
            "[Sub Scribe-D] container counted \"{Imdb} S{Season} [{Lang}]\" — {Subs} subtitle(s) (source {Source}, members {Members}, body {Body} B)",
            key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi), behaelterUntertitel, source,
            vorbereitet.Request.Members.Count, vorbereitet.Request.Bytes.Length);

        // F-M646: the container announces itself BEFORE it goes out — built, how many episodes, under which
        // name. The row after the sending stands further below in the success case.
        if (engine.Capabilities.TakesPrebuiltPack)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] season pack built — {Imdb} S{Season} [{Lang}]: {Count} episode(s) as one .zip {Zip}, sending to {Source} (F-M646)",
                key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi), plan.TvstFiles.Count, plan.Name + ".zip", source);
        }

        // BOOKKEEPING (stays): the single ids that stand next to the container above exist only where
        // the source keeps single submissions (SubDL ids). That is a statement about our inventory,
        // not about the transport — therefore here and not in the sending (F-M585, F-M412, F-M429).
        if (!engine.Capabilities.TakesPrebuiltPack)
        {
            // F-M585 (operator order 17.11.2026: "Subdl allows single uploads that are at the same time
            // part of a season pack"): the single uploads are NOT deleted. Until
            // here F-M391 applied — "the pack is the only carrier", the singles were removed before the pack via
            // /user/deletePublishedSubtitle. SubDL allows both; the pack now steps BESIDE the
            // singles. The ids of the singles are SubDL identifiers; the tvst container has none, there the
            // question "deletable?" does not arise at all and the rows of the SubDL pack do not belong to it.
            var absorbed = ordered
                .Where(x => !string.IsNullOrWhiteSpace(x.AbsorbedSingleId))
                .Select(x => (Episode: x.Episode, Id: x.AbsorbedSingleId!))
                .ToList();
            // F-M412 (operator order 02.11.2026): "it must say whether we uploaded it and whether we
            // es loeschen koennen". The state answers both: the row says whether we uploaded the single,
            // and its SubDL id says whether we can delete it. A member without that id is named here, so
            // a pack never leaves a duplicate behind silently.
            var undeletable = ordered
                .Where(x => string.IsNullOrWhiteSpace(x.AbsorbedSingleId))
                .Select(x => $"S{key.Season:00}E{x.Episode:00}")
                .ToList();
            if (undeletable.Count > 0)
            {
                LogUtil.Normal(
                    _logger,
                    // F-M653 (operator question 20.11.2026: "I wonder whether we did not already have all that"):
                    // the old wording claimed "uploaded by us, but not deletable". Under F-M429 the
                    // pack goes out FIRST, the single uploads follow — for the pack build there is thus no
                    // single row yet and therefore no identifier. On 19.11.2026 that applied to 274 of 274 packs,
                    // never to one with an identifier. The row now names the reason instead of a fault.
                    "[Sub Scribe] season pack {Imdb} S{Season} [{Lang}]: {Count} member(s) have no single id yet ({Episodes}) — the pack goes up first, its singles follow and only then can their ids be recorded (F-M429, F-M391).",
                    key.ImdbId, key.Season, key.Lang, undeletable.Count, string.Join(", ", undeletable.Take(6)));
            }

            // F-M585: no delete call any more. What is up as a single stays up — it is named
            // nevertheless, so that the log tells the truth about the season.
            if (absorbed.Count > 0)
            {
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack {Imdb} S{Season} [{Lang}]: {Count} member(s) stay up as singles beside the pack (ids {Ids}, F-M585).",
                    key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi), absorbed.Count,
                    string.Join(",", absorbed.Take(8).Select(x => x.Id)));
            }
        }

        // F-M734: if the order carries the title question, the ladder runs here (F-M608) — the container is
        // built, but it only goes out once the title stands. The same container is thereby offered
        // several times, not rebuilt; if the title fails for good, the lock stops the next run
        // BEFORE the build (F-M643). A disturbance closes nothing (F-M610), evidence without a readable
        // identifier closes the pair instead of the title (F-M603).
        Sources.SourceSendAnswer antwort;
        if (vorbereitet.Request.EnsureTitle)
        {
            string titelId = !string.IsNullOrWhiteSpace(key.ImdbId)
                ? key.ImdbId
                : (first.TmdbId ?? string.Empty);

            var (mitTitel, gelungen, _) = await TitleLadder.FahreAsync(
                    source,
                    titelId,
                    () => engine.SendAsync(vorbereitet.Request, ct),
                    a => a.Title.Resolved,
                    a => a.Title.Reason ?? a.Reason,
                    a => a.Title.Settled,
                    a => a.Title.State == Sources.SourceTitleState.Unclear,
                    () => { },
                    _config.DryRun,
                    _config.LogMode,
                    _logger,
                    ct)
                .ConfigureAwait(false);

            antwort = mitTitel;

            if (!gelungen)
            {
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack {Imdb} S{Season} [{Lang}]: the title does not stand ({State}) — the built container is not sent (F-M643/F-M734)",
                    key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi), antwort.Title.State);
                return new PackSend(source, PackSendOutcome.Skipped,
                    "title " + antwort.Title.State + " — the built container is not sent (F-M643)");
            }

            if (antwort.Title.Settled)
            {
                // F-M643: a season slot is addressed via the number — without it there is no slot,
                // thus no mark either. The pair stays open, the other source tries untouched.
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack {Imdb} S{Season} [{Lang}]: created, the id is not readable ({State}) — a season slot needs the id, nothing sent (F-M643/F-M603)",
                    key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi), antwort.Title.State);
                return new PackSend(source, PackSendOutcome.Skipped,
                    "created, the id is not readable — a season slot needs the id (F-M643)");
            }

            if (antwort.Title.State == Sources.SourceTitleState.Created
                && antwort.Title.TitleId is { Length: > 0 } neueKennung
                && int.TryParse(neueKennung, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int serienNummer)
                && serienNummer > 0)
            {
                // The title was new: the number belongs in the inventory, so that the next run has it.
                _registry.MarkAndFlush(() =>
                {
                    foreach (Candidate m in ordered)
                    {
                        _registry.SetTvstShowId(m.MediaHash, m.Item?.Path, serienNummer);
                    }
                });
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack {Imdb} S{Season} [{Lang}]: show {Id} written to the store for {Count} member(s) (F-M501/F-M734)",
                    key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi), serienNummer, ordered.Count);
            }
        }
        else
        {
            antwort = await engine.SendAsync(vorbereitet.Request, ct).ConfigureAwait(false);
        }

        UploadResult result = UploadResult.FromAnswer(antwort);

        if (result.Verdict == UploadVerdict.NoVerdict)
        {
            // F-M649 (operator order 20.11.2026: "hourly quota is no verdict"): the
            // hourly limit of a source is a wall, not a refusal. NO verdict and
            // no refusal is written, the pair stays open, and the next run takes it
            // on. Before, this case ran into the error branch: "SEASON PACK FAILED" and a
            // failed container, although nobody had refused anything.
            bool kontingent = string.Equals(result.Reason, "upload-hourly-cap", StringComparison.Ordinal);
            return new PackSend(
                source,
                PackSendOutcome.LeftOpen,
                kontingent
                    ? "hourly budget spent — no verdict is written, the pair stays open for the next run (F-M649)"
                    : $"no answer ({ShortReason(result.Reason)}) — no verdict is written, the pair stays open for the next run (F-M649)");
        }

        if (!result.Ok && result.SourceAccepted)
        {
            // F-M603: the source accepted, but named no identifier — evidence enough, no error.
            result = UploadResult.Success(result.SourceId);
        }

        if (!result.Ok)
        {
            // F-M644 (operator specification 20.11.2026: "It is not a bad policy after all. Singles immediately, pack
            // later."): the source refused the container because exactly this content already stands there.
            // That is a verdict about THIS content and not a disturbance — it is stored with the fingerprint
            // so that the next run does not offer it again. The singles of this season
            // are untouched by it: in the full run they go up in the single phase anyway.
            if (string.Equals(result.Reason, "duplicate-content", StringComparison.Ordinal))
            {
                const string Grund = "the source already holds this container (duplicate)";
                DateTime jetzt = DateTime.UtcNow;
                if (_registry != null)
                {
                    // F-M650: the signature of the season belongs to the refusal — it is the condition under
                    // which it applies on the next run without collecting. It is fetched HERE (the same
                    // call as in FillAsync), because the refusal applies at exactly this moment.
                    _registry.MarkAndFlush(() => _registry.RecordPackRefusal(
                        key.ImdbId, key.Season, key.Lang, key.Hi, Grund, plan.Fingerprint, source,
                        signature: SeasonSignature?.Invoke(key.ImdbId, key.Season)));
                }

                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack refused — {Imdb} S{Season} [{Lang}]: {Reason} at {Source} on {Date}; the verdict is stored with the fingerprint of these members, so this container is not offered again (F-M644).",
                    key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi), Grund, source,
                    jetzt.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
                return new PackSend(source, PackSendOutcome.Refused, "duplicate upload", SinglesFallback: true);
            }

            // The one unproven step is the container itself (does SubDL take a zip here?). A refusal
            // at that step must not cost the season its subtitles, so it falls back to singles; a
            // rate limit or a real failure leaves the positions due for the next run.
            bool containerRefused = result.Reason != null && result.Reason.StartsWith("pack-file-refused", StringComparison.Ordinal);
            if (containerRefused)
            {
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack refused ({Reason}) — {Imdb} S{Season} [{Lang}] stays single.",
                    result.Reason ?? "skipped", key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi));
                return new PackSend(source, PackSendOutcome.Refused, $"container refused ({result.Reason})", SinglesFallback: true);
            }

            if (result.SkippedItem)
            {
                // The site did not take the container because ONE of its preconditions says no
                // (F-M495/F-M538/F-M501/F-M608) — no error, no evidence, and the other source
                // keeps trying untouched (F-M629).
                return new PackSend(source, PackSendOutcome.Skipped, ShortReason(result.Reason));
            }

            _countFailed(ordered.Count);
            _logger.LogError("[Sub Scribe] SEASON PACK FAILED {Imdb} S{Season} [{Lang}]: {Reason}", key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi), result.Reason);
            return new PackSend(source, PackSendOutcome.Failed, $"send failed ({ShortReason(result.Reason)})");
        }

        // F-M687: if the source takes the finished container (an archive in the season slot), the row is
        // done with that: F-M642 writes it HERE (before, the endpoint wrote it, which had seen the zip itself)
        // — the episodes come from the container that the coordinator has just sent, and
        // are not guessed (F-M466). This site names no identifier (F-M612).
        if (engine.Capabilities.TakesPrebuiltPack)
        {
            var imZip = Api.TvSubtitlesClient.EpisodesInZip(plan.TvstZip);
            _registry?.MarkAndFlush(() => _registry.RecordPack(
                key.ImdbId,
                key.Season,
                key.Lang,               // Sprache des Behälters, in der Schreibweise des Laufs
                key.Hi,
                plan.Releases[0],
                packId: null,
                imZip,
                absorbedIds: null,
                fingerprint: null,
                source: source,
                // F-M895: the version of the season belongs on the note — it is the comparison value
                // of the gate on the next run.
                seasonSignature: SeasonSignature?.Invoke(key.ImdbId, key.Season)));

            _registry?.MarkAndFlush(() => _registry.SetPackTmdbId(
                key.ImdbId, key.Season, key.Lang, key.Hi, source, first.TmdbId));

            foreach (var candidate in ordered)
            {
                _reportDone(candidate.ItemId);
            }

            // F-M759: the container is ONE season pack. If the counter for that is connected, its
            // episodes no longer count as subtitles — otherwise two rows would describe the same delivery.
            if (_countPackUploaded != null)
            {
                _countPackUploaded($"{key.ImdbId} S{key.Season} [{key.Lang}]", behaelterUntertitel);
            }
            else
            {
                _countUploaded($"{key.ImdbId} S{key.Season} [{key.Lang}]", behaelterUntertitel);
            }

            // F-M646: the second message of the container — after the sending, with name and episodes.
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] season pack sent — {Imdb} S{Season} [{Lang}]: {Zip}, {Count} episode(s) as one container in the season slot, Ef/Ee {From}-{To}, {Source} (F-M646)",
                key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi), plan.Name + ".zip", ordered.Count,
                ordered.Min(c => c.Episode), ordered.Max(c => c.Episode), source);
            return new PackSend(source, PackSendOutcome.Sent, "one zip in the season slot");
        }

        // The Upload API answers a completed upload with {"status":true,"message":"subtitle sent for
        // review"} — no id. The pack's identity in our own rows is therefore the pack NAME when the
        // response carries no id: it is unique per season and content, and it is what the
        // postprocessing pass can match against /user/mySubtitles.
        // F-M414 (measured 02.11.2026, probe pack id 376481): the upload answer carries no id — it
        // says "subtitle sent for review" — but /user/mySubtitles lists the entry seconds later with
        // its UploadId. The pack asks for it the same way a single does, matched by the release name
        // it was uploaded under and the season it covers.
        string? packId = result.SourceId;
        if (string.IsNullOrWhiteSpace(packId))
        {
            packId = await ResolveOwnPackIdAsync(releases: plan.Releases, key, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(packId))
            {
                // F-M976 (operator order 11.12.2026: "As soon as it has been uploaded, set the mark
                // uploaded and later, should we get an identifier, replace it with that"):
                // The mark says "uploaded" — but it does NOT carry the pack name as an identifier.
                // Until 12.4.2.90 the pack name fell in here; thereby every mark had a handle that
                // was none, and the gate could not tell it from a real identifier.
                _logger.LogWarning(
                    "[Sub Scribe] no pack id for {Imdb} S{Season} [{Lang}] — the note says uploaded and stays without an id, it can be replaced later (F-M976).",
                    key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi));
            }
        }

        // F-M585: the pack evidence does NOT belong on the episode row. Until here this loop wrote
        // `Uploaded` plus the pack id into every member row — after that "uploaded" was a single
        // boolean for three facts (single, only in the pack, both), and the episode row
        // lost its own single id to the pack id. The pack now stands alone in the packs row
        // (PackId + Episodes = the ticked-off episodes); the episode row remains exclusively the
        // single upload. Only the progress is still reported.
        foreach (var candidate in ordered)
        {
            _reportDone(candidate.ItemId);
        }

        // F-M390: the pack is now a fact in the store, not an inference from the subtitle rows. One row
        // per season + language + variant, updated in place — it is what stops the fill-only pass from
        // rebuilding the same pack on every run.
        _registry?.MarkAndFlush(() => _registry.RecordPack(
            key.ImdbId,
            key.Season,
            key.Lang,
            key.Hi,
            first.ReleaseName,
            packId,
            ordered.Select(x => x.Episode),
            // F-M655: the source is named EXPRESSLY. Until 12.2.0.14 the parameter had the
            // default value `subdl` — a forgotten argument would have stored a tvst pack as a SubDL pack
            // without anything turning red anywhere.
            source,
            absorbedIds: null,
            plan.Fingerprint,
            // F-M895: the version of the season — "is that still the same container?".
            seasonSignature: SeasonSignature?.Invoke(key.ImdbId, key.Season)));

        // F-M681: the TMDb identifier of the title belongs on the pack row — it was missing on EVERY pack,
        // because `RecordPack` never accepted it. The catch-up is a write of its own.
        _registry?.MarkAndFlush(() => _registry.SetPackTmdbId(
            key.ImdbId, key.Season, key.Lang, key.Hi, source, first.TmdbId));

        // F-M759: the same handle as above — an accepted container is a season pack.
        if (_countPackUploaded != null)
        {
            _countPackUploaded($"{key.ImdbId} S{key.Season} [{key.Lang}]", behaelterUntertitel);
        }
        else
        {
            _countUploaded($"{key.ImdbId} S{key.Season} [{key.Lang}]", behaelterUntertitel);
        }

        LogUtil.Normal(
            _logger,
            "[Sub Scribe] SEASON PACK {Name} — {Count} episode(s), {Imdb} S{Season} [{Lang}], Ef/Ee {From}-{To}, id {Id}",
            plan.Name, ordered.Count, key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi),
            ordered.Min(c => c.Episode), ordered.Max(c => c.Episode), packId ?? "-");
        return new PackSend(source, PackSendOutcome.Sent, "container accepted");
    }

    /// <summary>
    /// F-M647: build the one fact from the collected members, from which BOTH containers
    /// arise — name, releases, fingerprint and the file names in both forms.
    /// </summary>
    /// <param name="key">Pair.</param>
    /// <param name="group">The members.</param>
    /// <returns>The plan.</returns>
    private static PackPlan PlanOf(
        (string ImdbId, int Season, string Lang, bool Hi) key, List<Candidate> group, bool withTvstZip)
    {
        var ordered = group.OrderBy(c => c.Episode).ToList();

        // F-M378 (measured 01.11.2026): SubDL reads season and episode out of each file's OWN name —
        // `tt0000002.S01E01.<hash>.EN.srt` comes back as (s=1, e=1), `01 The Emperor's Peace.en.srt`
        // as (s=0, e=1). A member that names a season makes the whole submission an episode range
        // (episode_from/episode_end set, full_season=false, i.e. no pack). The members therefore
        // carry the episode NUMBER AND TITLE and no season, which is also how the seasoned
        // uploaders' packs are built inside.
        var subdlFiles = ordered
            .Select(c => (FileName: SeasonPack.MemberFileName(key.Season, c.Episode, c.Item?.Name, key.Lang, key.Hi), Srt: c.Srt))
            .ToList();

        // F-M643: the entries of the tvst container carry the EPISODE FILE NAMES — the same name that
        // the single upload of the episode sends (`…S01E03.<hash>.EN.srt`). The site reads the
        // episode number from the entry name; here the season is EXPRESSLY wanted, because
        // it is not SubDL but the season slot of the site that takes the container.
        var tvstFiles = ordered
            .Select(c => (
                FileName: SeasonPack.NeutralFileName(
                    true, key.ImdbId, key.Season, c.Episode, key.Lang,
                    ContentHashRegistry.ComputeHash(c.Srt), key.Hi),
                Srt: c.Srt))
            .ToList();

        // F-M466: the fingerprint over the members IS the pack's identity — it already sits in the
        // name, and it is stored on the memo row so a later run answers "same pack?" in one compare
        // instead of re-deriving the member list. Computed once, used for the name, the guard and the
        // memo. Both containers carry the same content, thus the same fingerprint.
        string fingerprint = SeasonPack.PackHash(subdlFiles.Select(f => ContentHashRegistry.ComputeHash(f.Srt)));

        return new PackPlan(
            key.ImdbId,
            key.Season,
            key.Lang,
            key.Hi,
            ordered,
            subdlFiles,
            tvstFiles,
            PackReleases(ordered, key),
            SeasonPack.Name(key.ImdbId, key.Season, fingerprint, key.Lang, key.Hi),
            fingerprint,
            // F-M647: the second container stands BEFORE the slot — built from the same members, so that
            // in the tick only the sending remains.
            withTvstZip ? BuildZip(tvstFiles) : null);
    }

    /// <summary>F-M442: a container carries ONE source — quality and frame rate apply to the whole season.</summary>
    /// <param name="group">The members.</param>
    /// <returns>True when all members share the same source and frame rate and none is forced.</returns>
    private static bool Uniform(IReadOnlyList<Candidate> group)
        => group.Select(c => c.Quality).Distinct().Count() == 1
           && group.Select(c => c.Framerate).Distinct().Count() == 1
           && !group.Any(c => c.Forced);

    /// <summary>F-M487: which members stem from a download of one of our sources.</summary>
    /// <param name="group">The members.</param>
    /// <param name="season">Season (for the label of the episode).</param>
    /// <returns>The episode labels, empty when none is affected.</returns>
    private List<string> MembersFromOurSources(IReadOnlyList<Candidate> group, int season)
        => _registry == null
            ? new List<string>()
            : group
                .Where(c => _registry.IsDownloadedFromAnySource(ContentHashRegistry.ComputeHash(c.Srt)))
                .Select(c => $"S{season:00}E{c.Episode:00}")
                .ToList();

    /// <summary>F-M647: the sources of a slot as one sentence for the log.</summary>
    /// <param name="sources">The sources.</param>
    /// <returns>"subdl and tvst".</returns>
    private string JoinSources(IReadOnlyList<string> sources)
    {
        var names = sources.Select(ShortName).ToList();
        return names.Count switch
        {
            0 => "none",
            1 => names[0],
            _ => string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1],
        };
    }

    /// <summary>F-M648: the short name of a source for the one row per pair.</summary>
    /// <param name="source">The source key.</param>
    /// <returns>"subdl" or "tvst".</returns>
    private string ShortName(string source)
        => _sources?.ByKey(source)?.Capabilities.Short ?? source;

    /// <summary>F-M644: a remembered refusal in the words of the row (reason, not sentence).</summary>
    /// <param name="reason">The stored reason.</param>
    /// <returns>"duplicate upload" or the stored reason.</returns>
    private static string ShortRefusal(string reason)
        => reason.Contains("duplicate", StringComparison.OrdinalIgnoreCase) ? "duplicate upload" : reason;

    /// <summary>
    /// F-M650: a standing refusal in the words of the row — source, date, reason
    /// ("subdl refused 20.11.2026 (duplicate upload)").
    /// </summary>
    /// <param name="imdbId">Series.</param>
    /// <param name="season">Season.</param>
    /// <param name="lang">Language of the container.</param>
    /// <param name="hi">HI variant of the container.</param>
    /// <param name="source">The source whose row is read.</param>
    /// <returns>The reason in the form that the one row per pair names.</returns>
    private string DescribePackRefusal(string imdbId, int season, string lang, bool hi, string source)
    {
        var row = _registry?.GetPack(imdbId, season, lang, hi, source);
        string datum = row?.RefusedAt?.ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture) ?? "?";
        string grund = string.IsNullOrWhiteSpace(row?.RefusalReason) ? "refused" : ShortRefusal(row!.RefusalReason!);
        return $"{source} refused {datum} ({grund})";
    }

    /// <summary>F-M648: the short reason of a refusal of the source, as the row names it.</summary>
    /// <param name="reason">The reason from the sending.</param>
    /// <returns>Short form.</returns>
    private static string ShortReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return "skipped";
        }

        if (reason.StartsWith("second-source-show-", StringComparison.Ordinal))
        {
            return "no show id (" + reason["second-source-show-".Length..] + ")";
        }

        return reason switch
        {
            "second-source-switched-off" => "upload switch off",
            "second-source-no-language" => "the site has no such language",
            "second-source-no-tmdb-id" => "no TMDb id",
            "second-source-no-series-record" => "no series record at TMDb",
            "second-source-title-closed" => "title closed",
            "second-source-title-no-verdict" => "title not resolved",
            "second-source-episodes-only" => "episodes only",
            "duplicate-content" => "duplicate upload",
            "no-imdb" => "no IMDb id",
            _ => reason,
        };
    }

    /// <summary>
    /// F-M372: the buffer path. A container that this season has collected itself goes via
    /// the same two steps as the planned one — collecting has already happened here, so only
    /// <see cref="SendAsync"/> (F-M647), so that there are NOT two sending paths.
    /// </summary>
    private async Task UploadAsync(
        (string ImdbId, int Season, string Lang, bool Hi) key,
        List<Candidate> group,
        IReadOnlyList<int> aired,
        CancellationToken ct,
        string source,
        bool uploadSinglesOnRefusal = true)
    {
        var ordered = group.OrderBy(c => c.Episode).ToList();

        // A pack carries one release, one quality, one frame rate. Mixed sources are not a pack —
        // they are episodes that happen to share a season.
        // The release names differ per episode by nature ("Show.S01E03.1080p" vs "...E04..."), and
        // SubDL stores them as an ARRAY — so a pack carries all of them. What must not differ is the
        // SOURCE: quality and frame rate describe the whole season, and a container can only claim one.
        if (!Uniform(ordered))
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] season pack skipped — {Imdb} S{Season} [{Lang}]: the episodes do not share one source, they stay single.",
                key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi));
            if (uploadSinglesOnRefusal)
            {
                await UploadSinglesAsync(ordered, source, ct).ConfigureAwait(false);
            }

            return;
        }

        var ergebnis = await SendAsync(
            PlanOf(key, ordered, withTvstZip: TakesPrebuiltPack(source)), source, ct).ConfigureAwait(false);
        if (ergebnis.SinglesFallback && uploadSinglesOnRefusal)
        {
            await UploadSinglesAsync(ordered, source, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// F-M414: the SubDL upload id of this pack, read back from <c>/user/mySubtitles</c>. The list
    /// names the entry after the release (pack: "…S01…", single: "…S01E08…") and states the language
    /// in words ("Turkish"), so the match runs over the release name first and falls back to IMDb
    /// id, season and language, newest first.
    /// </summary>
    private async Task<string?> ResolveOwnPackIdAsync(
        IReadOnlyList<string> releases, (string ImdbId, int Season, string Lang, bool Hi) key, CancellationToken ct)
    {
        // F-M732: account bookkeeping via the second, narrow contract — the coordinator no longer calls the
        // source client itself; which source it asks is said by the registry.
        var pflege = _sources?.Maintenance.Count > 0 ? _sources.Maintenance[0] : null;
        if (pflege == null)
        {
            _logger.LogDebug("[Sub Scribe] no source offers its submissions — pack id unknown (F-M414).");
            return null;
        }

        IReadOnlyList<Sources.SourceSubmission>? entries;
        try
        {
            // F-M587: page 1 only — the API ignores page/per_page, page 2 repeats page 1.
            var antwort = await pflege
                .ListAsync(new Sources.SourceSubmissionQuery(MaxPages: 1), ct)
                .ConfigureAwait(false);
            entries = antwort.Ok ? antwort.Submissions : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            // F-M1170: a client timeout while READING the account's own list is no reason to end the
            // whole run — the pack id stays unknown and the sending decides on its own.
            _logger.LogDebug("[Sub Scribe] mySubtitles did not answer in time — pack id unknown (F-M1170).");
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Sub Scribe] could not read mySubtitles for the pack id.");
            return null;
        }

        var byRelease = entries?.FirstOrDefault(e => releases.Any(r => MatchesRelease(e.Name, r)));
        byRelease ??= entries?
            .Where(e => string.Equals(e.ImdbId, key.ImdbId, StringComparison.OrdinalIgnoreCase)
                        && e.Season == key.Season && GleicheSprache(e.Language, key.Lang))
            .OrderByDescending(e => e.CreatedAtUtc)
            .FirstOrDefault();

        if (byRelease != null)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] pack id {Id} taken from mySubtitles for {Imdb} S{Season} [{Lang}] — without it the pack could never be matched against the account's own list.",
                byRelease.Handle, key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi));
            return byRelease.Handle;
        }

        // F-M432: same fallback as the single path — once SubDL has published everything, the submission
        // list is empty and the pack id has to come from the published list, matched by its release name.
        IReadOnlyList<Sources.SourceSubmission>? published;
        try
        {
            var antwort = await pflege
                .ListAsync(new Sources.SourceSubmissionQuery(Published: true, MaxPages: 2), ct)
                .ConfigureAwait(false);
            published = antwort.Ok ? antwort.Submissions : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            // F-M1170: same rule for the published list — a timeout is no run abort.
            _logger.LogDebug("[Sub Scribe] myPublishedSubtitles did not answer in time — pack id unknown (F-M1170).");
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Sub Scribe] could not read myPublishedSubtitles for the pack id.");
            return null;
        }

        var publishedMatch = published?.FirstOrDefault(e => releases.Any(r => MatchesRelease(e.Name, r)));
        if (publishedMatch == null)
        {
            return null;
        }

        // F-M435: the published list carries the entry id next to the upload id — the entry id is the
        // one /user/deletePublishedSubtitle takes, so that is what the pack row is written with.
        LogUtil.Normal(
            _logger,
            "[Sub Scribe] pack entry id {Id} taken from myPublishedSubtitles for {Imdb} S{Season} [{Lang}] (upload id {UploadId}) — the submission list knows nothing, the published list names it (F-M432/F-M435).",
            publishedMatch.Handle, key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi), publishedMatch.EntryHandle);
        return publishedMatch.Handle;
    }

    /// <summary>
    /// F-M732: the boundary delivers the language in our ISO spelling, the key carries the code
    /// of the source — both sides are brought to ISO, then compared.
    /// </summary>
    /// <param name="quelleSprache">The language of the row.</param>
    /// <param name="unserCode">The code from the key.</param>
    /// <returns>True when both mean the same.</returns>
    private static bool GleicheSprache(string? quelleSprache, string? unserCode)
    {
        if (string.IsNullOrWhiteSpace(quelleSprache) || string.IsNullOrWhiteSpace(unserCode))
        {
            return true;
        }

        string a = Language.LanguageMapper.Canonical(quelleSprache)
                   ?? Language.LanguageMapper.Canonical(quelleSprache)
                   ?? quelleSprache;
        string b = Language.LanguageMapper.Canonical(unserCode)
                   ?? Language.LanguageMapper.Canonical(unserCode)
                   ?? unserCode;
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>F-M414: the entry's release name carries ours, extension and case aside.</summary>
    private static bool MatchesRelease(string? entryName, string? ours)
    {
        if (string.IsNullOrWhiteSpace(entryName) || string.IsNullOrWhiteSpace(ours))
        {
            return false;
        }

        string a = System.IO.Path.GetFileNameWithoutExtension(entryName.Trim());
        string b = System.IO.Path.GetFileNameWithoutExtension(ours.Trim());
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
               || a.Contains(b, StringComparison.OrdinalIgnoreCase)
               || b.Contains(a, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>F-M414: "Turkish" and "TR" are the same language; both spellings come over the wire.</summary>
    private static bool SameLanguage(string? entryLanguage, string? ours)
    {
        if (string.IsNullOrWhiteSpace(entryLanguage) || string.IsNullOrWhiteSpace(ours))
        {
            return true;
        }

        if (string.Equals(entryLanguage, ours, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string? mapped = LanguageMapper.MapToSubdlName(entryLanguage);
        return string.Equals(mapped, ours, StringComparison.OrdinalIgnoreCase)
               || entryLanguage.StartsWith(ours, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// F-M374: SubDL titles a pack after the FIRST entry of `releases`, so it carries the season
    /// release — "…S01E05…" reduced to "…S01…", never the episode and never a mixture of groups.
    /// </summary>
    /// <param name="ordered">Candidates in episode order.</param>
    /// <param name="key">Buffer key.</param>
    /// <returns>Release list with the season label up front.</returns>
    private static List<string> PackReleases(List<Candidate> ordered, (string ImdbId, int Season, string Lang, bool Hi) key)
    {
        Candidate first = ordered[0];
        string? built = SeasonPack.MediaRelease(
            SeriesNameOf(first.Item),
            key.ImdbId,
            key.Season,
            first.Quality,
            first.VideoWidth,
            first.VideoHeight,
            first.VideoCodec,
            SeasonPack.ReleaseGroup(first.ReleaseName));

        return new List<string>
        {
            SeasonPack.PackRelease(
                ordered.Select(c => c.ReleaseName),
                SeriesNameOf(first.Item),
                key.ImdbId,
                key.Season,
                key.Lang,
                key.Hi,
                built)
        };
    }

    /// <summary>
    /// Jellyfin's series name for an episode item, when it has one.
    /// </summary>
    /// <param name="item">Episode item.</param>
    /// <returns>Series name or null.</returns>
    private static string? SeriesNameOf(BaseItem item)
        => item is Episode episode && !string.IsNullOrWhiteSpace(episode.SeriesName)
            ? episode.SeriesName
            : null;

    /// <summary>
    /// F-M643: the container of the second source as ONE zip. The entries are the episode file names from
    /// <c>files</c> (the same name that a single upload of the episode sends); the text goes in unchanged
    /// — no line ending is rewritten, so that the container carries the same content as the
    /// singles that stand next to it (F-M585).
    /// </summary>
    /// <param name="files">File name and text per episode, in episode order.</param>
    /// <returns>The bytes of the zip.</returns>
    private static byte[] BuildZip(IReadOnlyList<(string FileName, string Srt)> files)
    {
        using var stream = new System.IO.MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(
                   stream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files)
            {
                var entry = archive.CreateEntry(file.FileName, System.IO.Compression.CompressionLevel.Optimal);
                using var writer = new System.IO.StreamWriter(entry.Open(), new System.Text.UTF8Encoding(false));
                writer.Write(file.Srt);
            }
        }

        return stream.ToArray();
    }

    /// <summary>
    /// F-M644/F-M585: the singles of this season after the container was refused. F-M687: they too
    /// go as an ORDER to the engine of the source — the identifier of the medium and the content stand on
    /// the candidate, the source comes from the key. What the order returns is interpreted in ONE place
    /// (<see cref="UploadResult.FromAnswer"/>).
    /// </summary>
    /// <param name="group">The members of the season.</param>
    /// <param name="source">The source to which the singles go.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    private async Task UploadSinglesAsync(List<Candidate> group, string source, CancellationToken ct)
    {
        Sources.ISourceEngine? engine = _sources?.ByKey(source);
        if (engine is null)
        {
            _logger.LogWarning(
                "[Sub Scribe] season pack {Source}: no engine for the singles fallback, nothing is sent (F-M687).", source);
            return;
        }

        foreach (var c in group.OrderBy(x => x.Episode))
        {
            ct.ThrowIfCancellationRequested();
            var neutral = SeasonPack.NeutralFileName(true, c.ImdbId, c.Season, c.Episode, c.Lang, ContentHashRegistry.ComputeHash(c.Srt), c.HearingImpaired);
            // F-M1030: the body that goes out is the source of the number — not the assumption "one
            // subtitle per episode". An SRT is one; if a container with two versions came, it counts
            // two. The same count as with the container and with the download.
            byte[] einzelKoerper = System.Text.Encoding.UTF8.GetBytes(c.Srt);
            Sources.SourceSendAnswer antwort = await engine.SendAsync(
                new Sources.SourceSendRequest
                {
                    Bytes = einzelKoerper,
                    FileName = neutral,
                    Language = c.Lang,
                    HearingImpaired = c.HearingImpaired,
                    ReleaseName = c.ReleaseName,
                    Quality = c.Quality,
                    Framerate = c.Framerate ?? string.Empty,
                    Target = new Sources.SourceSendTarget(
                        IsSeries: true,
                        Title: SeriesNameOf(c.Item) ?? string.Empty,
                        ImdbId: c.ImdbId,
                        TmdbId: c.TmdbId,
                        Season: c.Season,
                        Episode: c.Episode),
                    AsPack = false,
                },
                ct).ConfigureAwait(false);
            UploadResult result = UploadResult.FromAnswer(antwort);

            if (result.Ok)
            {
                var candidate = c;
                _registry.MarkAndFlush(() => _registry.MarkEmbed(
                    candidate.MediaHash, candidate.SubPos, candidate.Lang, candidate.HearingImpaired,
                    SubtitleStatus.Uploaded, contentHash: ContentHashRegistry.ComputeHash(candidate.Srt),
                    forced: candidate.Forced));
                _countUploaded($"{c.ImdbId} S{c.Season} [{c.Lang}]", UploadCount.SubtitlesIn(einzelKoerper));
                _reportDone(c.ItemId);
                LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe] UPLOADED {File} [{Lang}]", neutral, c.Lang);
                continue;
            }

            if (result.SkippedItem)
            {
                LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe] SKIP {File} [{Lang}] — {Reason}", neutral, c.Lang, result.Reason ?? "skipped");
                continue;
            }

            _countFailed(1);
            _logger.LogError("[Sub Scribe] UPLOAD FAILED {File} [{Lang}]: {Reason}", neutral, c.Lang, result.Reason);
        }
    }

    /// <summary>
    /// F-M687: the neutral container order when no recipient is wired (tests,
    /// legacy callers). It carries exactly what the plan knows: the container and its members, language,
    /// variant, pack names and releases. What only the run knows (series title, year, number of the site)
    /// is deliberately missing here — and `Target.MediaId` stays empty, so that the engine resolves by its own
    /// rule instead of guessing.
    /// </summary>
    /// <param name="plan">The collected container.</param>
    /// <param name="engine">The engine to which it goes (for the container form).</param>
    /// <returns>The order.</returns>
    private static Sources.SourcePackRequest NeutralPackRequest(
        PackPlan plan, Sources.ISourceEngine engine)
    {
        var first = plan.Ordered[0];

        return new Sources.SourcePackRequest(new Sources.SourceSendRequest
        {
            Bytes = engine.Capabilities.TakesPrebuiltPack
                ? plan.TvstZip ?? BuildZip(plan.TvstFiles)
                : Array.Empty<byte>(),
            FileName = engine.Capabilities.TakesPrebuiltPack ? plan.Name + ".zip" : plan.Name,
            Language = plan.Lang,
            HearingImpaired = plan.Hi,
            ReleaseName = engine.Capabilities.TakesPrebuiltPack ? plan.Releases[0] : plan.Name,
            Releases = plan.Releases,
            Quality = first.Quality,
            Framerate = first.Framerate ?? string.Empty,
            Target = new Sources.SourceSendTarget(
                IsSeries: true,
                ImdbId: plan.ImdbId,
                TmdbId: first.TmdbId,
                Season: plan.Season,
                Episode: plan.Ordered.Max(c => c.Episode)),
            AsPack = true,

            // The members always travel along: a source that does not need them does not read them.
            Members = plan.SubdlFiles
                .Select((file, i) => new Sources.SourcePackMember(
                    file.FileName,
                    i < plan.Ordered.Count ? plan.Ordered[i].Episode : 0,
                    System.Text.Encoding.UTF8.GetBytes(file.Srt)))
                .ToList(),
        });
    }
}
