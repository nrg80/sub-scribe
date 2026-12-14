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
    /// F-M647 (Betreiber-Vorgabe 20.11.2026: „ein Slot je Paar, darin beide Quellen"): der Inhalt
    /// EINES Staffel-Packs — EINMAL eingesammelt und EINMAL beurteilt, danach von JEDER Quelle des
    /// Slots versendet.
    /// <para>
    /// Was hier steht, ist die gemeinsame Tatsache: die Mitglieder in Folgenreihenfolge, ihre Namen in
    /// BEIDEN Formen — SubDL trägt ausdrücklich KEINE Staffel im Mitgliedsnamen (F-M378), tvsubtitles.net
    /// liest die Folgennummer aus dem Namen und bekommt sie deshalb mit (F-M643) —, dazu Pack-Name,
    /// Releases und der Fingerabdruck des Inhalts. Nur was eine Quelle EIGENES hat, entscheidet
    /// <see cref="SendAsync"/>.
    /// </para>
    /// </summary>
    /// <param name="ImdbId">Serie.</param>
    /// <param name="Season">Staffel.</param>
    /// <param name="Lang">Sprache des Behälters.</param>
    /// <param name="Hi">HI-Variante des Behälters — nie gemischt.</param>
    /// <param name="Ordered">Die Mitglieder in Folgenreihenfolge.</param>
    /// <param name="SubdlFiles">Mitgliedsnamen für SubDL (ohne Staffel).</param>
    /// <param name="TvstFiles">Folgen-Dateinamen für den Zip der zweiten Quelle (mit Staffel).</param>
    /// <param name="Releases">Die Release-Liste des Behälters, Staffelform zuerst (F-M374).</param>
    /// <param name="Name">Der Pack-Name ohne Endung.</param>
    /// <param name="Fingerprint">F-M466: der Fingerabdruck der Mitglieder.</param>
    /// <param name="TvstZip">
    /// F-M647: der Behälter der zweiten Quelle, FERTIG gebaut — er entsteht vor dem Slot aus denselben
    /// Mitgliedern wie die SubDL-Dateiliste, damit beide Behältnisse im selben Takt rausgehen und nicht
    /// das eine im Versand des anderen entsteht. Null, wenn die zweite Quelle nicht im Slot ist.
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

    /// <summary>F-M647: was aus dem Versand an EINE Quelle geworden ist.</summary>
    public enum PackSendOutcome
    {
        /// <summary>Der Behälter ist bei dieser Quelle durch.</summary>
        Sent,

        /// <summary>Der Trockenlauf hat ihn beschrieben statt gesendet.</summary>
        WouldSend,

        /// <summary>Diese Quelle hat ihn nicht versandt — eines ihrer eigenen Tore sagt nein (F-M648).</summary>
        Skipped,

        /// <summary>Die Quelle hat ihn abgelehnt (Behälter oder Dublette) — die andere Quelle ist unberührt.</summary>
        Refused,

        /// <summary>Kein Urteil: kein Versand, kein Store-Eintrag, das Paar bleibt offen (F-M649).</summary>
        LeftOpen,

        /// <summary>Der Versand ist gescheitert — ohne Ablehnung, ohne Urteil.</summary>
        Failed,
    }

    /// <summary>
    /// F-M647: das Ergebnis eines Versands. Die Pipeline fasst die Ergebnisse des Slots zu EINER Zeile
    /// je Paar zusammen (F-M648) — deshalb trägt jeder Versand nur seinen kurzen Grund.
    /// </summary>
    /// <param name="Source">Die Quelle dieses Versands.</param>
    /// <param name="Outcome">Was daraus geworden ist.</param>
    /// <param name="Detail">Der kurze Grund für die Zeile („upload switch off", „refused 20.11.2026 (duplicate upload)").</param>
    /// <param name="SinglesFallback">
    /// True, wenn die Einzel dieser Staffel den abgelehnten Behälter ersetzen dürfen (F-M644, F-M442).
    /// Der Füll-Pfad reicht nichts nach — dort ist alles schon oben.
    /// </param>
    public sealed record PackSend(string Source, PackSendOutcome Outcome, string Detail, bool SinglesFallback = false)
    {
        /// <summary>True, wenn der Behälter diese Quelle erreicht hat (Trockenlauf eingeschlossen).</summary>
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
    /// F-M687: die Engines dieses Laufs — der Versand fragt sie nach dem Schlüssel der Quelle, statt
    /// einen Namen zu vergleichen. Ohne Registry (Prüfungen, Alt-Aufrufer) gibt es keinen Versand.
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
            // F-M656: die Quelle des Puffers wird genannt — der Puffer ist der SubDL-Weg,
            // der tvst-Behaelter geht ueber den Endpunkt (F-M642).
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
                // F-M656: die Quelle des Puffers wird genannt — der Puffer ist der SubDL-Weg, der
                // tvst-Behälter geht über den Endpunkt (F-M642).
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
            // BUCHHALTUNG (bleibt): der Puffer-Pfad ist der Weg, der EINE Quelle kennt — er sammelt und
            // sendet je (Staffel, Sprache, Variante) für SubDL (die drei `PackEntity.SubdlSource` oben).
            // Der Schlüssel sagt damit, wohin die Einzel gehen; kein Vergleich, sondern die Quelle dieses
            // Wegs.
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
    /// F-M611 (Operator-Anweisung 18.11.2026: „1x ist ok. Dann verdict und status speichern, wenn der
    /// status sich ändert, neu versuchen ein pack zu bilden"): die Signatur der Staffel — Luftzahl plus
    /// Groesse und Speicherdatum jeder Folgedatei. Solange sie gleich bleibt, wird ein gefälltes
    /// „kein Pack"-Urteil befolgt; aendert sie sich, wird neu geprueft.
    /// </summary>
    public Func<string, int, string>? SeasonSignature { get; set; }

    /// <summary>
    /// F-M611: der Grund, aus dem dieser Füllversuch keinen Pack ergab — null, wenn er aufging oder
    /// nichts zu tun war. Der Aufrufer schreibt ihn als Urteil in den Store.
    /// </summary>
    public string? LastRefusal { get; private set; }

    /// <summary>
    /// F-M1010: wahr, wenn der Grund dieses Fehlschlags nichts mit der Sprache zu tun hat — eine Folge,
    /// die gar nicht in der Bibliothek liegt, fehlt fuer JEDE Sprache gleich. Solche Urteile gehoeren an
    /// die Staffel, nicht an das Paar: gemessen am 13.12.2026 standen 408 Paar-Urteile fuer 100 Staffeln,
    /// und jede Sprache hat denselben fehlenden Film noch einmal gesucht.
    /// </summary>
    public bool LastRefusalIndependentOfLanguage { get; private set; }

    /// <summary>
    /// F-M648: der Grund, aus dem das Paar ohne Behälter blieb, WENN er noch nicht auf der
    /// Normal-Stufe steht (etwa ein gespeichertes Urteil, das bisher nur auf Detail stand). Die
    /// Pipeline schreibt daraus ihre eine Zeile je Paar. Leer, wenn der Grund schon geschrieben wurde.
    /// </summary>
    public string? LastSkipReason { get; private set; }

    /// <summary>
    /// F-M647: sammelt die Mitglieder EINES Paares und fällt die Inhaltsurteile — EINMAL für alle
    /// Quellen des Slots.
    /// <para>
    /// Die Urteile, die hier fallen, gelten dem INHALT und damit beiden Quellen gemeinsam (F-M648):
    /// Staffel nicht vollständig, Sprache nicht in jeder ausgestrahlten Folge, Folge N kann nicht
    /// mitmachen, Qualität/Bildrate nicht einheitlich, Text stammt aus einem Download einer unserer
    /// Quellen (F-M487), HI/plain getrennt. Jedes davon fiel bis 12.2.0.8 zweimal — einmal je Quelle,
    /// in zwei getrennten Phasen. Die Extraktion läuft ebenfalls einmal.
    /// </para>
    /// <para>
    /// Was eine Quelle EIGENES hat, entscheidet der Slot: „der Behälter liegt bei ihr schon"
    /// (<c>HasPack</c> je Quelle) und „ihre Ablehnung steht mit unveränderter Signatur" (F-M650)
    /// schließen sie schon hier aus, bevor irgendetwas gesammelt wird; im Versand entscheidet
    /// <see cref="SendAsync"/> über ihren Upload-Schalter
    /// (F-M495), ihre gemerkte Ablehnung (F-M644, mit Signatur seit F-M650) und ihre eigenen Vorbedingungen (tvst: Sprache, TMDb-Kennung, Serieneintrag,
    /// geschlossener Titel; SubDL: das Dubletten-Verdikt der Quelle selbst).
    /// </para>
    /// <para>
    /// F-M389 (operator order 02.11.2026, revised the same day): the members of a season the queue no
    /// longer touches come from <see cref="IPackFiller"/>, which runs the single path's gates and
    /// demands the content be known — a pack is never INVENTED. A season that cannot be completed from
    /// what is up sends nothing at all, and this step re-sends no singles when a container is refused:
    /// those subtitles are already on the source.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Serie.</param>
    /// <param name="season">Staffel.</param>
    /// <param name="lang">Sprache des Behälters.</param>
    /// <param name="hi">HI-Variante des Behälters.</param>
    /// <param name="sources">
    /// Die Quellen, die in diesem Slot senden dürfen. Sie entscheiden, ob überhaupt entpackt wird:
    /// erst wenn JEDE von ihnen den Behälter schon hat, ist hier nichts zu tun (F-M647).
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// Der fertige Plan, oder null — dann nennt <see cref="LastRefusal"/> das gespeicherte Urteil und
    /// <see cref="LastSkipReason"/> den Grund, der noch nicht auf der Normal-Stufe steht.
    /// </returns>
    // F-M1022 (Stufe 2 des Konzeptpapiers, erster Schritt): die Staffel-Phase messen, BEVOR ein
    // Zustandsspeicher gebaut wird. Gemessen 13.12.2026: rund 1.300 Entscheidungen je Lauf, jede etwa
    // 0,8 s — ohne Messung waere jeder Umbau geraten. Die Zaehler messen nur.
    private static long _hasPackTicks, _hasPackN, _sprachTorTicks, _sprachTorN,
        _vollTicks, _vollN, _gleichTicks, _gleichN, _fuellTicks, _fuellN;

    /// <summary>F-M1022: setzt die Messung zurueck (Beginn eines Laufs).</summary>
    public static void ResetPhaseStats()
    {
        _hasPackTicks = _hasPackN = _sprachTorTicks = _sprachTorN = 0;
        _vollTicks = _vollN = _gleichTicks = _gleichN = _fuellTicks = _fuellN = 0;
    }

    /// <summary>F-M1022: eine ganze Entscheidung, wie sie der Lauf sieht.</summary>
    /// <param name="ticks">Dauer in Ticks.</param>
    public static void NoteFill(long ticks)
    {
        _fuellTicks += ticks;
        _fuellN++;
    }

    /// <summary>F-M1022: die Messung als Text fuer die Abschlusszeile.</summary>
    /// <returns>Zahlen, oder null wenn nichts gemessen wurde.</returns>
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
        // F-M647: die Frage gilt jetzt JE QUELLE. Erst wenn JEDE Quelle des Slots den Behälter hat,
        // wird nicht entpackt; hat ihn nur eine, sammelt der Slot für die andere.
        // F-M650: die Liste der Quellen OHNE Behälter wird einmal gebaut — das HasPack-Tor und das
        // Ablehnungs-Tor darunter arbeiten auf derselben Liste.
        //
        // F-M895 (Betreiber-Entscheidung 03.12.2026): das Tor fragt ab jetzt nach der FASSUNG. Der
        // Zettel fuehrt — liegt fuer eine Quelle ein Urteil vor, das fuer eine andere Fassung der
        // Staffel geschrieben wurde (Folgen getauscht, neue Folge da), gilt es fuer diesen Lauf nicht,
        // und der Zettel DIESER Quelle wird zurueckgesetzt. Geloescht wird nichts: das Urteil faellt,
        // die Mitglieder-Zeile bleibt.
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
                // Ein Urteil, das steht, aber eine andere Fassung beschreibt: zuruecksetzen. `GetPack`
                // liefert die Zeile auch dann, wenn nur noch die Mitglieder stehen.
                if (_registry.GetPack(imdbId, season, lang, hi, quelle) is not { } alteZeile
                    || !string.IsNullOrWhiteSpace(alteZeile.RefusalReason))
                {
                    continue;
                }

                // F-M975: die Marke ist da, aber ohne Kennung — sie schliesst die Staffel nicht mehr.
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

        // F-M741 (Befund 24.11.2026): eine Quelle, die diese Sprache NICHT fuehrt, ist keine FEHLENDE
        // Quelle. Bisher stand die Sprachauskunft nur im Sende-Schritt (F-M538): der Sammler entpackte
        // die ganze Staffel fuer eine Quelle, die den Behaelter nie annehmen kann, und warf ihn danach
        // weg. Gemessen an einem Tag: 633 Zeilen „the collector builds it for tvst", davon 42 Paare in
        // Sprachen, die tvsubtitles nicht fuehrt (ID, BN, HR …), und tt32020831 neunmal je Sprache.
        // Kein Urteil schloss das Paar, weil nie etwas abgelehnt wurde — es blieb fuer immer offen.
        // Die Tafel der Quelle ist ein fester Wert; sie VOR dem Sammeln zu fragen kostet nichts.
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
                // Alle Quellen ohne Behaelter fuehren diese Sprache nicht — es gibt nichts zu bauen und
                // nichts zu entpacken. Bisher lief dieser Fall in das HasPack-Tor darueber und meldete
                // „already up as a pack", obwohl die andere Quelle den Behaelter nie hatte.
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

        // F-M611/F-M650: die Signatur der Staffel — Luftzahl plus Groesse und Speicherdatum jeder
        // Folgedatei. Sie wird EINMAL geholt und traegt hier zwei Tore: die stehende Ablehnung einer
        // Quelle (F-M650) und das gespeicherte Inhaltsurteil (F-M611).
        string? fillSignatur = fassungJetzt ?? SeasonSignature?.Invoke(imdbId, season);

        // F-M650: eine ABGELEHNTE Quelle ist geschlossen, solange die Signatur dieselbe ist. Die
        // Ablehnung (F-M644) traegt ihren Grund, ihr Datum und — neu — die Signatur, auf der sie
        // beruht. Damit steht das Urteil VOR dem Sammeln fest: bis 12.2.0.9 wurde fuer ein abgelehntes
        // Paar trotzdem jede Folge entpackt, nur um am Ende „fingerprint unchanged, nothing is re-sent“
        // zu melden. Bleibt keine Quelle offen, wird nichts gesammelt und nichts entpackt.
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
                // EINE Zeile je Paar (F-M648): sie nennt das Paar und JE QUELLE den Grund. Sie steht
                // hier auf der Normal-Stufe, deshalb bleibt LastSkipReason leer — sonst schriebe die
                // Pipeline daraus eine zweite Zeile fuer dasselbe Paar.
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack skipped — {Imdb} S{Season} [{Lang}]: no source left open — {Reasons}, signature unchanged, nothing is extracted (F-M650).",
                    imdbId, season, SeasonPack.LangTag(lang, hi), string.Join("; ", geschlossen));
                LastSkipReason = null;
                return null;
            }

            if (geschlossen.Count > 0)
            {
                // Ein Teil des Slots ist zu, der Rest sammelt: der Behälter entsteht fuer die offenen
                // Quellen. Auf Detail, weil das Paar seine eine Zeile erst mit dem Versand bekommt.
                LogUtil.Detail(
                    _logger,
                    "[Sub Scribe] season pack — {Imdb} S{Season} [{Lang}]: {Closed} of {Missing} missing source(s) stand refused with an unchanged signature ({Reasons}); the collector builds it for {Remaining} (F-M650).",
                    imdbId, season, SeasonPack.LangTag(lang, hi), geschlossen.Count, fehlt.Count,
                    string.Join("; ", geschlossen), JoinSources(offen));
            }
        }

        // F-M611: steht das Urteil „kein Pack" schon, und hat sich an den Dateien nichts geaendert, wird
        // gar nicht erst entpackt. Genau dafuer gibt es die Signatur.
        // F-M657: gefragt werden BEIDE Namensraeume — der des Sammlers (|fill) und der des Plans.
        int bekannt = _registry is null ? 0 : _registry.EpisodesWithLanguage(imdbId, season, lang, hi).Count;
        if (!string.IsNullOrEmpty(fillSignatur)
            && Registry.PackSeasonStore.StillImpossibleAny(
                imdbId, season, SeasonPack.LangTag(lang, hi), fillSignatur!, bekannt,
                out string altGrund, out _))
        {
            // F-M651 (Operator-Befund 20.11.2026: „Ist schon unstrukturiert"): hier stand zusaetzlich
            // eine eigene Zeile „unchanged since the last judgement — nothing extracted". Sie sagte
            // dasselbe wie die eine Zeile je Paar, nur in einer zweiten Formulierung — im Lauf vom
            // 20.11. hatten 379 von 382 stillgelegten Paaren BEIDE Zeilen. Der Grund reist jetzt
            // ausschliesslich ueber LastSkipReason in die eine Zeile je Paar (F-M648); nichts wird
            // doppelt geschrieben.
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
                // episode went up as a single, straight from its file. So the files are asked before the
                // pack is dropped; looking at a stream list costs no extraction, which is why F-M416's
                // saving still holds for the case it was meant for (no track at all).
                var carried = new HashSet<int>();
                foreach (int episode in SeasonPack.AiredNumbers(aired))
                {
                    ct.ThrowIfCancellationRequested();
                    if (_filler.FileCarriesLanguage(imdbId, season, episode, lang, hi))
                    {
                        carried.Add(episode);
                    }
                }

                if (!SeasonPack.IsComplete(aired, carried))
                {
                    LogUtil.Normal(
                        _logger,
                        "[Sub Scribe] season pack skipped — {Imdb} S{Season} [{Lang}]: {Have} of {Aired} episode(s) carry this language in the store and {Carried} of {Aired} in their own file — no pack for it, this pass sends nothing.",
                        imdbId, season, SeasonPack.LangTag(lang, hi), withLanguage.Count, aired.Count, carried.Count);
                    Refuse(imdbId, season, lang, hi, "the files do not carry this language in every aired episode");
                    return null;
                }

                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack planned from the files — {Imdb} S{Season} [{Lang}]: the store knows {Have} of {Aired}, but all {Carried} file(s) carry the language themselves (F-M433).",
                    imdbId, season, SeasonPack.LangTag(lang, hi), withLanguage.Count, aired.Count, carried.Count);
            }
        }

        // F-M442 (operator 04.11.2026, "Verbesserungsvorschläge 1 bis 4"): quality and frame rate are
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

        // F-M600 (Operator-Freigabe 18.11.2026: „Ja", nach der Messung „8 Versuche, 45,7 s, 0 Packs"):
        // bevor die erste Folge entpackt wird, fragt der Pack den Store, ob eine Folge ohnehin nicht
        // beitreten kann — keine Spur dieser Sprache, oder alle Spuren schon gesperrt. Ein Pack, der an
        // Episode 3 scheitert, hat vorher Episode 1 und 2 umsonst entpackt (tt9737326: 20 s). Der Grund
        // wird genannt, damit die Zeile nicht wie ein stiller Ausfall aussieht.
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
                // F-M659: war der Durchlauf selbst kaputt (ffmpeg-Exit, auch einzeln), ist das ein
                // Umstand des Laufs und KEIN Urteil — dann wird kein Merker geschrieben, sonst
                // sperrt ein einmaliger Extraktionsfehler das Paar fuer alle kuenftigen Laeufe.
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
        // construction. F-M648: das ist ein Urteil über den INHALT und gilt beiden Quellen — es steht
        // deshalb hier und nicht mehr im Versand (vorher fiel es einmal je Quelle).
        var ausQuellen = MembersFromOurSources(group, season);
        if (ausQuellen.Count > 0)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] season pack refused — {Imdb} S{Season} [{Lang}]: {Count} member(s) came from a download of one of our sources ({Episodes}); a pack is never built around those (F-M487).",
                imdbId, season, SeasonPack.LangTag(lang, hi), ausQuellen.Count, string.Join(", ", ausQuellen.Take(5)));
            return null;
        }

        // F-M687: welche Behälterform eine Quelle nimmt, sagt ihre Engine (Fähigkeit „nimmt den fertigen
        // Behälter"). Ohne Registry (Prüfungen, Alt-Aufrufer) bleibt der bekannte Schlüssel — das ist
        // dann eine Aussage über den PLAN, nicht über einen Versandweg.
        return PlanOf(key, group, quellen.Any(TakesPrebuiltPack));
    }

    /// <summary>
    /// F-M687: nimmt die Quelle dieses Schlüssels den fertigen Behälter (ein Archiv)? Die Frage geht an
    /// die Registry; ohne Registry wird der bekannte Schlüssel gelesen (Buchhaltung der Behälterform).
    /// </summary>
    /// <param name="source">Der Quellenschlüssel.</param>
    /// <returns>Wahr, wenn diese Quelle ein Archiv erwartet.</returns>
    private bool TakesPrebuiltPack(string source)
        => _sources?.ByKey(source)?.Capabilities.TakesPrebuiltPack
            ?? string.Equals(source, PackEntity.TvSubtitlesSource, StringComparison.Ordinal);



    /// <summary>F-M611/F-M657: das Urteil „kein Pack" wird mit Signatur gespeichert, damit der naechste Lauf nicht wieder entpackt. Der Namensraum steht EINMAL im Store.</summary>
    private const string FillTagSuffix = Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.FillTagSuffix;

    /// <summary>
    /// F-M687 (vorher F-M643): der Versand eines Staffel-Behälters geht als AUFTRAG an die Engine der
    /// Quelle — für jede Quelle des Slots derselbe Weg. Der Koordinator sammelt, prüft und baut; die
    /// Frage „was braucht DIESE Quelle für ihre Nutzlast" (Serientitel, Jahr, Seriennummer, Tore)
    /// beantwortet der LAUF, weil nur er sie kennt. Ist der Empfänger nicht gesetzt, wird der Auftrag
    /// hier gebaut (Suite, Alt-Aufrufer) — gesendet wird er in beiden Fällen an derselben Stelle.
    /// </summary>
    public Func<PackPlan, Sources.ISourceEngine, CancellationToken, Task<Sources.SourcePackRequest>>? PackRequest { get; set; }

    /// <summary>
    /// F-M643: was der Pack der zweiten Quelle zu uebergeben hat — der fertige Behälter und alles, was
    /// der Versand ueber die Staffel sagen muss. Der Empfaenger loest den Serientitel auf und sendet;
    /// was er dafuer braucht, steht hier und wird nicht aus dem Zip geraten.
    /// </summary>
    /// <param name="ImdbId">Serie.</param>
    /// <param name="TmdbId">TMDb-Kennung der Serie, wenn bekannt.</param>
    /// <param name="Season">Staffel.</param>
    /// <param name="Lang">Sprache des Behälters (eine Sprache je Pack).</param>
    /// <param name="Hi">HI-Variante des Behälters — nie gemischt.</param>
    /// <param name="ZipName">Dateiname des Behälters; muss auf <c>.zip</c> enden.</param>
    /// <param name="Zip">Die Bytes des Behälters.</param>
    /// <param name="Episodes">Die Folgen im Behälter, aufsteigend.</param>
    /// <param name="Release">Der Pack-Name fuer das Release-Feld der Seite.</param>
    /// <param name="Quality">Dokumentierter Qualitaetscode der Staffel (F-M344).</param>
    /// <param name="MediaHash">Medien-Hash einer Folge — die Seriennummer wird darueber im Store gesucht.</param>
    /// <param name="MediaPath">Pfad einer Folge — Rueckfall fuer die Seriennummer (F-M517).</param>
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
    /// F-M611: merkt einen Fehlschlag und schreibt ihn als Urteil in den Store. Ohne das wurde dieselbe
    /// Staffel am 18.11.2026 <b>17 Mal an einem Tag</b> entpackt und jedes Mal an derselben Folge
    /// abgebrochen — der Befund war bekannt, nur nicht gespeichert.
    /// </summary>
    /// <param name="imdbId">Serie.</param>
    /// <param name="season">Staffel.</param>
    /// <param name="lang">Sprache.</param>
    /// <param name="hi">HI-Variante.</param>
    /// <param name="reason">Warum kein Pack entsteht.</param>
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

            // F-M1010: ein sprachunabhaengiger Grund gilt fuer die GANZE Staffel. Er wird zusaetzlich an
            // die Staffel geschrieben, damit der naechste Lauf sie im ersten Schritt fallen laesst (F-M604)
            // statt je Sprache erneut dieselbe fehlende Folge zu suchen.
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
    /// F-M647/F-M648: sendet den EINEN Behälter an EINE Quelle.
    /// <para>
    /// Die Pipeline startet beide Quellen in DEMSELBEN Slot und gleichzeitig (<c>Task.WhenAll</c>, mit
    /// demselben Versatz von 0-5 % des Transfertakts wie der Einzelupload in F-M587). Deshalb wirft
    /// diese Methode nicht: ein Fehler oder eine Absage bei dieser Quelle kommt als Ergebnis zurück und
    /// beendet den Versand an die andere nicht (F-M629).
    /// </para>
    /// <para>
    /// Hier stehen nur die Tore DIESER Quelle: „der Behälter liegt bei ihr schon" (<c>HasPack</c> je
    /// Quelle), ihre gemerkte Ablehnung mit identischem Fingerabdruck (F-M644), ihr unveränderter
    /// Fingerabdruck (F-M466), ihr Schalter (F-M495, im Empfänger der zweiten Quelle) und ihre eigene
    /// Behälterform — SubDL baut seinen Zip selbst aus Einzeldateien, tvsubtitles.net nimmt EINEN Zip
    /// in den Staffel-Slot.
    /// </para>
    /// <para>
    /// F-M649: erreicht die Quelle ihr Stundentakt-Limit, wird KEIN Urteil und keine Ablehnung
    /// geschrieben — das Paar bleibt offen, der nächste Lauf nimmt es sich vor.
    /// </para>
    /// </summary>
    /// <param name="plan">Der eingesammelte Behälter (aus <see cref="FillAsync"/>).</param>
    /// <param name="source">Die Quelle, an die dieser Behälter geht.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Was aus DIESEM Versand geworden ist.</returns>
    public async Task<PackSend> SendAsync(PackPlan plan, string source, CancellationToken ct)
    {
        var key = (plan.ImdbId, plan.Season, plan.Lang, plan.Hi);
        var ordered = plan.Ordered;
        if (ordered.Count == 0)
        {
            return new PackSend(source, PackSendOutcome.Skipped, "no member");
        }

        var first = ordered[0];

        // F-M647: „liegt bei DIESER Quelle schon" — der zweite Grund, aus dem ein Paar ohne Behälter
        // bleibt, und der einzige, der die Extraktion nicht schon in FillAsync verhindert hat.
        // F-M895: dasselbe Tor wie in FillAsync — die Fassung muss passen, sonst ist die Staffel offen.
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
            // F-M644 (Betreiber-Vorgabe 20.11.2026: „... Einzeln sofort, Pack später"): die Quelle hat
            // diesen Behälter schon einmal abgelehnt. Solange die Mitglieder dieselben sind — der
            // Fingerabdruck ist genau das —, wird er nicht erneut angeboten: die Absage ist das Urteil
            // der Quelle über DIESEN Inhalt, und ein zweiter Versuch bekäme dieselbe Antwort.
            // Geprüft wird VOR dem Fingerabdruck-Memo (F-M466), weil dessen Zeile „nichts wird erneut
            // gesendet" hier den falschen Grund nennte: gesendet wurde sehr wohl, nur abgelehnt.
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

        // F-M687: der Behälter geht als AUFTRAG an die Engine DIESER Quelle. Kein Namensvergleich mehr:
        // die Registry sagt, welche Engine den Schlüssel führt, und die Fähigkeiten der Engine sagen, ob
        // der Auftrag den fertigen Behälter trägt (tvst) oder die Mitgliedsdateien (SubDL).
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
            // Ein Tor des Laufs sagt nein (Schalter, Sprache, TMDb, Titel-Leiter): kein Fehler, kein
            // Beleg, und die andere Quelle versucht es unberührt weiter (F-M629/F-M648).
            return new PackSend(source, PackSendOutcome.Skipped, vorbereitet.Refusal ?? "no request");
        }

        // F-M1030 (Betreiber, 14.12.2026: „Zip datei nehmen inhalte zählen"): die Zahl der
        // Untertitel kommt aus dem Behaelter, der WIRKLICH rausgeht — nicht aus `ordered.Count`.
        // Der Plan weiss, wie viele Folgen er einsammeln wollte; gezaehlt wird, was das Archiv
        // traegt. Ein fertig gebauter Zip (tvst) wird dafuer geoeffnet; baut die Quelle ihren
        // Behaelter selbst aus den Mitgliedsdateien (SubDL), sind die Mitglieder mit Inhalt
        // seine Eintraege. Beide Faelle stehen in EINER Funktion (`UploadCount`), damit Lauf und
        // Pruefstand nicht auseinanderlaufen.
        var (_, behaelterUntertitel) = UploadCount.ForDeliveredContainer(
            vorbereitet.Request.Bytes,
            vorbereitet.Request.Members.Count(m => m.Bytes is { Length: > 0 }));
        LogUtil.Detail(
            _config.LogMode,
            _logger,
            "[Sub Scribe-D] container counted \"{Imdb} S{Season} [{Lang}]\" — {Subs} subtitle(s) (source {Source}, members {Members}, body {Body} B)",
            key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi), behaelterUntertitel, source,
            vorbereitet.Request.Members.Count, vorbereitet.Request.Bytes.Length);

        // F-M646: der Behaelter nennt sich, BEVOR er rausgeht — gebaut, wie viele Folgen, unter welchem
        // Namen. Die Zeile nach dem Versand steht im Erfolgsfall weiter unten.
        if (engine.Capabilities.TakesPrebuiltPack)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] season pack built — {Imdb} S{Season} [{Lang}]: {Count} episode(s) as one .zip {Zip}, sending to {Source} (F-M646)",
                key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi), plan.TvstFiles.Count, plan.Name + ".zip", source);
        }

        // BUCHHALTUNG (bleibt): die Einzel-Ids, die neben dem Behälter oben stehen, gibt es nur dort, wo
        // die Quelle Einzelabgaben führt (SubDL-Kennungen). Das ist eine Aussage über unseren Bestand,
        // keine über den Transport — deshalb hier und nicht im Versand (F-M585, F-M412, F-M429).
        if (!engine.Capabilities.TakesPrebuiltPack)
        {
            // F-M585 (Operator-Anweisung 17.11.2026: „Subdl erlaubt Einzeluploads die gleichzeitig
            // bestandteil eines staffelpacks sind"): die Einzel-Uploads werden NICHT geloescht. Bis
            // hierher galt F-M391 — „der Pack ist der einzige Traeger", die Einzel wurden vor dem Pack per
            // /user/deletePublishedSubtitle entfernt. SubDL erlaubt beides; der Pack tritt jetzt NEBEN die
            // Einzel. Die Ids der Einzel sind SubDL-Kennungen; der tvst-Behälter hat keine, dort steht
            // die Frage „deletable?" gar nicht und die Zeilen des SubDL-Packs gehoeren nicht zu ihm.
            var absorbed = ordered
                .Where(x => !string.IsNullOrWhiteSpace(x.AbsorbedSingleId))
                .Select(x => (Episode: x.Episode, Id: x.AbsorbedSingleId!))
                .ToList();
            // F-M412 (operator order 02.11.2026): "da muss stehen ob wir es hochgeladen haben und ob wir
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
                    // F-M653 (Operator-Frage 20.11.2026: „ich wunder mich ob wir das nicht schon alles hatten"):
                    // die alte Formulierung behauptete „uploaded by us, but not deletable". Unter F-M429 geht
                    // der Pack ZUERST raus, die Einzeluploads folgen — zum Packbau gibt es also noch keine
                    // Einzelzeile und damit keine Kennung. Am 19.11.2026 traf das auf 274 von 274 Packs zu,
                    // nie auf einen mit Kennung. Die Zeile nennt jetzt den Grund statt einer Schuld.
                    "[Sub Scribe] season pack {Imdb} S{Season} [{Lang}]: {Count} member(s) have no single id yet ({Episodes}) — the pack goes up first, its singles follow and only then can their ids be recorded (F-M429, F-M391).",
                    key.ImdbId, key.Season, key.Lang, undeletable.Count, string.Join(", ", undeletable.Take(6)));
            }

            // F-M585: kein Loeschaufruf mehr. Was als Einzel oben ist, bleibt oben — genannt wird es
            // trotzdem, damit das Log die Wahrheit ueber die Staffel erzaehlt.
            if (absorbed.Count > 0)
            {
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack {Imdb} S{Season} [{Lang}]: {Count} member(s) stay up as singles beside the pack (ids {Ids}, F-M585).",
                    key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi), absorbed.Count,
                    string.Join(",", absorbed.Take(8).Select(x => x.Id)));
            }
        }

        // F-M734: trägt der Auftrag die Titel-Frage, fährt hier die Leiter (F-M608) — der Behälter ist
        // gebaut, aber er geht erst raus, wenn der Titel steht. Derselbe Behälter wird dabei mehrfach
        // angeboten, nicht neu gebaut; scheitert der Titel endgültig, hält die Sperre den nächsten Lauf
        // VOR dem Bau an (F-M643). Eine Stoerung schliesst nichts (F-M610), ein Beleg ohne lesbare
        // Kennung schliesst das Paar statt den Titel (F-M603).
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
                // F-M643: ein Staffel-Slot wird über die Nummer adressiert — ohne sie gibt es keinen Slot,
                // also auch keine Marke. Das Paar bleibt offen, die andere Quelle versucht es unberührt.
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
                // Der Titel war neu: die Nummer gehört in den Bestand, damit der nächste Lauf sie hat.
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
            // F-M649 (Operator-Anweisung 20.11.2026: „Stundenkontingent ist kein Urteil"): das
            // Stundentakt-Limit einer Quelle ist eine Wand, keine Ablehnung. Es wird KEIN Urteil und
            // keine Ablehnung geschrieben, das Paar bleibt offen, und der naechste Lauf nimmt es sich
            // vor. Vorher lief dieser Fall in den Fehlerzweig: „SEASON PACK FAILED" und ein
            // fehlgeschlagener Behälter, obwohl niemand etwas abgelehnt hatte.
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
            // F-M603: die Quelle hat angenommen, aber keine Kennung genannt — Beleg genug, kein Fehler.
            result = UploadResult.Success(result.SourceId);
        }

        if (!result.Ok)
        {
            // F-M644 (Betreiber-Vorgabe 20.11.2026: „Ist ja keine schlechte Politik. Einzeln sofort, Pack
            // später."): die Quelle hat den Behälter abgelehnt, weil genau dieser Inhalt schon dort steht.
            // Das ist ein Urteil über DIESEN Inhalt und keine Störung — es wird mit dem Fingerabdruck
            // gespeichert, damit der nächste Lauf ihn nicht wieder anbietet. Die Einzel dieser Staffel
            // sind davon unberührt: sie gehen (im vollen Lauf) in der Einzel-Phase ohnehin hoch.
            if (string.Equals(result.Reason, "duplicate-content", StringComparison.Ordinal))
            {
                const string Grund = "the source already holds this container (duplicate)";
                DateTime jetzt = DateTime.UtcNow;
                if (_registry != null)
                {
                    // F-M650: die Signatur der Staffel gehoert zur Absage — sie ist die Bedingung, unter
                    // der sie beim naechsten Lauf ohne Sammeln gilt. Sie wird HIER geholt (derselbe
                    // Aufruf wie in FillAsync), weil die Absage in genau diesem Augenblick gilt.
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
                // Die Seite hat den Behälter nicht genommen, weil EINE ihrer Vorbedingungen nein sagt
                // (F-M495/F-M538/F-M501/F-M608) — kein Fehler, kein Beleg, und die andere Quelle
                // versucht es unberührt weiter (F-M629).
                return new PackSend(source, PackSendOutcome.Skipped, ShortReason(result.Reason));
            }

            _countFailed(ordered.Count);
            _logger.LogError("[Sub Scribe] SEASON PACK FAILED {Imdb} S{Season} [{Lang}]: {Reason}", key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi), result.Reason);
            return new PackSend(source, PackSendOutcome.Failed, $"send failed ({ShortReason(result.Reason)})");
        }

        // F-M687: nimmt die Quelle den fertigen Behälter (ein Archiv im Staffel-Slot), ist die Zeile
        // damit durch: F-M642 schreibt sie HIER (vorher schrieb sie der Endpunkt, der den Zip selbst
        // gesehen hat) — die Folgen kommen aus dem Behälter, den der Koordinator gerade gesendet hat, und
        // werden nicht geraten (F-M466). Eine Kennung nennt diese Seite nicht (F-M612).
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
                // F-M895: die Fassung der Staffel gehoert an den Zettel — sie ist der Vergleichswert
                // des Tores beim naechsten Lauf.
                seasonSignature: SeasonSignature?.Invoke(key.ImdbId, key.Season)));

            _registry?.MarkAndFlush(() => _registry.SetPackTmdbId(
                key.ImdbId, key.Season, key.Lang, key.Hi, source, first.TmdbId));

            foreach (var candidate in ordered)
            {
                _reportDone(candidate.ItemId);
            }

            // F-M759: der Behälter ist EIN Season pack. Ist der Zähler dafür angeschlossen, zählen seine
            // Folgen NICHT mehr als Untertitel — sonst beschrieben zwei Zeilen dieselbe Lieferung.
            if (_countPackUploaded != null)
            {
                _countPackUploaded($"{key.ImdbId} S{key.Season} [{key.Lang}]", behaelterUntertitel);
            }
            else
            {
                _countUploaded($"{key.ImdbId} S{key.Season} [{key.Lang}]", behaelterUntertitel);
            }

            // F-M646: die zweite Meldung des Behälters — nach dem Versand, mit Namen und Folgen.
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
                // F-M976 (Betreiber-Anweisung 11.12.2026: „Sobald hochgeladen wurde die Markierung
                // uploaded setzen und später, sollten wir eine Kennung erhalten, durch diese ersetzen"):
                // Die Marke sagt „hochgeladen" — sie traegt aber NICHT den Pack-Namen als Kennung.
                // Bis 12.4.2.90 fiel hier der Pack-Name ein; damit hatte jede Marke einen Griff, der
                // keiner war, und das Tor konnte sie nicht von einer echten Kennung unterscheiden.
                _logger.LogWarning(
                    "[Sub Scribe] no pack id for {Imdb} S{Season} [{Lang}] — the note says uploaded and stays without an id, it can be replaced later (F-M976).",
                    key.ImdbId, key.Season, SeasonPack.LangTag(key.Lang, key.Hi));
            }
        }

        // F-M585: der Pack-Beleg gehoert NICHT auf die Folgezeile. Bis hierher schrieb diese Schleife
        // `Uploaded` plus die Pack-Id in jede Mitgliedszeile — danach war „hochgeladen" ein einziger
        // Wahrheitswert fuer drei Sachverhalte (Einzel, nur im Pack, beides), und die Folgezeile
        // verlor ihre eigene Einzel-Id an die Pack-Id. Der Pack steht jetzt allein in der packs-Zeile
        // (PackId + Episodes = die abgehakten Folgen); die Folgezeile bleibt ausschliesslich der
        // Einzel-Upload. Nur der Fortschritt wird weiter gemeldet.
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
            // F-M655: die Quelle wird AUSDRUECKLICH genannt. Bis 12.2.0.14 hatte der Parameter den
            // Vorgabewert `subdl` — ein vergessenes Argument haette einen tvst-Pack als SubDL-Pack
            // gespeichert, ohne dass irgendwo etwas rot wird.
            source,
            absorbedIds: null,
            plan.Fingerprint,
            // F-M895: die Fassung der Staffel — „ist das noch derselbe Behaelter?".
            seasonSignature: SeasonSignature?.Invoke(key.ImdbId, key.Season)));

        // F-M681: die TMDb-Kennung des Titels gehoert an die Pack-Zeile — sie fehlte an JEDEM Pack,
        // weil `RecordPack` sie nie entgegennahm. Der Nachzug ist ein eigener Schreibvorgang.
        _registry?.MarkAndFlush(() => _registry.SetPackTmdbId(
            key.ImdbId, key.Season, key.Lang, key.Hi, source, first.TmdbId));

        // F-M759: derselbe Griff wie oben — ein angenommener Behälter ist ein Season pack.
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
    /// F-M647: aus den gesammelten Mitgliedern die eine Tatsache bauen, aus der BEIDE Behälter
    /// entstehen — Name, Releases, Fingerabdruck und die Dateinamen in beiden Formen.
    /// </summary>
    /// <param name="key">Paar.</param>
    /// <param name="group">Die Mitglieder.</param>
    /// <returns>Der Plan.</returns>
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

        // F-M643: die Eintraege des tvst-Behälters tragen die FOLGEN-DATEINAMEN — derselbe Name, den
        // der Einzel-Upload der Folge sendet (`…S01E03.<hash>.EN.srt`). Die Seite liest die
        // Folgennummer aus dem Eintragsnamen; hier ist die Staffel AUSDRUECKLICH erwuenscht, weil
        // nicht SubDL, sondern der Staffel-Slot der Seite den Behälter aufnimmt.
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
        // memo. Beide Behälter tragen denselben Inhalt, also denselben Fingerabdruck.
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
            // F-M647: der zweite Behälter steht VOR dem Slot — gebaut aus denselben Mitgliedern, damit
            // im Takt nur noch gesendet wird.
            withTvstZip ? BuildZip(tvstFiles) : null);
    }

    /// <summary>F-M442: ein Behälter trägt EINE Quelle — Qualität und Bildrate gelten der ganzen Staffel.</summary>
    /// <param name="group">Die Mitglieder.</param>
    /// <returns>True, wenn alle Mitglieder dieselbe Quelle und Bildrate teilen und keins erzwungen ist.</returns>
    private static bool Uniform(IReadOnlyList<Candidate> group)
        => group.Select(c => c.Quality).Distinct().Count() == 1
           && group.Select(c => c.Framerate).Distinct().Count() == 1
           && !group.Any(c => c.Forced);

    /// <summary>F-M487: welche Mitglieder aus einem Download einer unserer Quellen stammen.</summary>
    /// <param name="group">Die Mitglieder.</param>
    /// <param name="season">Staffel (für das Etikett der Folge).</param>
    /// <returns>Die Folgen-Etiketten, leer wenn keins betroffen ist.</returns>
    private List<string> MembersFromOurSources(IReadOnlyList<Candidate> group, int season)
        => _registry == null
            ? new List<string>()
            : group
                .Where(c => _registry.IsDownloadedFromAnySource(ContentHashRegistry.ComputeHash(c.Srt)))
                .Select(c => $"S{season:00}E{c.Episode:00}")
                .ToList();

    /// <summary>F-M647: die Quellen eines Slots als ein Satz für das Log.</summary>
    /// <param name="sources">Die Quellen.</param>
    /// <returns>„subdl and tvst".</returns>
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

    /// <summary>F-M648: der kurze Name einer Quelle für die eine Zeile je Paar.</summary>
    /// <param name="source">Der Quellenschlüssel.</param>
    /// <returns>„subdl" oder „tvst".</returns>
    private string ShortName(string source)
        => _sources?.ByKey(source)?.Capabilities.Short ?? source;

    /// <summary>F-M644: eine gemerkte Absage in Worten der Zeile (Grund, nicht Satz).</summary>
    /// <param name="reason">Der gespeicherte Grund.</param>
    /// <returns>„duplicate upload" oder der gespeicherte Grund.</returns>
    private static string ShortRefusal(string reason)
        => reason.Contains("duplicate", StringComparison.OrdinalIgnoreCase) ? "duplicate upload" : reason;

    /// <summary>
    /// F-M650: eine stehende Ablehnung in Worten der Zeile — Quelle, Datum, Grund
    /// („subdl refused 20.11.2026 (duplicate upload)").
    /// </summary>
    /// <param name="imdbId">Serie.</param>
    /// <param name="season">Staffel.</param>
    /// <param name="lang">Sprache des Behälters.</param>
    /// <param name="hi">HI-Variante des Behälters.</param>
    /// <param name="source">Die Quelle, deren Zeile gelesen wird.</param>
    /// <returns>Der Grund in der Form, die die eine Zeile je Paar nennt.</returns>
    private string DescribePackRefusal(string imdbId, int season, string lang, bool hi, string source)
    {
        var row = _registry?.GetPack(imdbId, season, lang, hi, source);
        string datum = row?.RefusedAt?.ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture) ?? "?";
        string grund = string.IsNullOrWhiteSpace(row?.RefusalReason) ? "refused" : ShortRefusal(row!.RefusalReason!);
        return $"{source} refused {datum} ({grund})";
    }

    /// <summary>F-M648: der kurze Grund einer Absage der Quelle, wie ihn die Zeile nennt.</summary>
    /// <param name="reason">Der Grund aus dem Versand.</param>
    /// <returns>Kurzform.</returns>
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
    /// F-M372: der Puffer-Pfad. Ein Behälter, den diese Staffel selbst gesammelt hat, geht über
    /// dieselben zwei Schritte wie der geplante — sammeln ist hier schon geschehen, also nur noch
    /// <see cref="SendAsync"/> (F-M647), damit es NICHT zwei Versandwege gibt.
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
        // F-M732: Kontobuchhaltung ueber den zweiten, schmalen Vertrag — der Koordinator ruft den
        // Quellen-Client nicht mehr selbst; welche Quelle sie fragt, sagt die Registry.
        var pflege = _sources?.Maintenance.Count > 0 ? _sources.Maintenance[0] : null;
        if (pflege == null)
        {
            _logger.LogDebug("[Sub Scribe] no source offers its submissions — pack id unknown (F-M414).");
            return null;
        }

        IReadOnlyList<Sources.SourceSubmission>? entries;
        try
        {
            // F-M587: nur Seite 1 — die API ignoriert page/per_page, Seite 2 wiederholt Seite 1.
            var antwort = await pflege
                .ListAsync(new Sources.SourceSubmissionQuery(MaxPages: 1), ct)
                .ConfigureAwait(false);
            entries = antwort.Ok ? antwort.Submissions : null;
        }
        catch (OperationCanceledException)
        {
            throw;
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
        catch (OperationCanceledException)
        {
            throw;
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
    /// F-M732: die Grenze liefert die Sprache in unserer ISO-Schreibweise, der Schluessel traegt den Code
    /// der Quelle — beide Seiten werden auf ISO gebracht, dann verglichen.
    /// </summary>
    /// <param name="quelleSprache">Die Sprache der Zeile.</param>
    /// <param name="unserCode">Der Code aus dem Schluessel.</param>
    /// <returns>True, wenn beide dasselbe meinen.</returns>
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
    /// F-M643: der Behälter der zweiten Quelle als EIN Zip. Die Einträge sind die Folgen-Dateinamen aus
    /// <c>files</c> (derselbe Name, den ein Einzel-Upload der Folge sendet); der Text geht unverändert
    /// hinein — kein Zeilenende wird umgeschrieben, damit der Behälter denselben Inhalt trägt wie die
    /// Einzel, die daneben stehen (F-M585).
    /// </summary>
    /// <param name="files">Dateiname und Text je Folge, in Folgenreihenfolge.</param>
    /// <returns>Die Bytes des Zips.</returns>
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
    /// F-M644/F-M585: die Einzel dieser Staffel, nachdem der Behälter abgelehnt wurde. F-M687: auch sie
    /// gehen als AUFTRAG an die Engine der Quelle — die Kennung des Mediums und der Inhalt stehen am
    /// Kandidaten, die Quelle kommt aus dem Schlüssel. Was der Auftrag zurückgibt, wird an EINER Stelle
    /// gedeutet (<see cref="UploadResult.FromAnswer"/>).
    /// </summary>
    /// <param name="group">Die Mitglieder der Staffel.</param>
    /// <param name="source">Die Quelle, an die die Einzel gehen.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Eine Aufgabe.</returns>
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
            // F-M1030: der Koerper, der rausgeht, ist die Quelle der Zahl — nicht die Annahme "ein
            // Untertitel je Folge". Ein SRT ist einer; kaeme ein Behaelter mit zwei Fassungen, zaehlt
            // er zwei. Dieselbe Zaehlung wie beim Behaelter und beim Download.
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
    /// F-M687: der neutrale Behälter-Auftrag, wenn kein Empfänger verdrahtet ist (Prüfungen,
    /// Alt-Aufrufer). Er trägt genau das, was der Plan weiß: den Behälter und seine Mitglieder, Sprache,
    /// Variante, Pack-Namen und Releases. Was nur der Lauf weiß (Serientitel, Jahr, Nummer der Seite),
    /// fehlt hier absichtlich — und `Target.MediaId` bleibt leer, damit die Engine nach ihrer eigenen
    /// Regel auflöst statt zu raten.
    /// </summary>
    /// <param name="plan">Der eingesammelte Behälter.</param>
    /// <param name="engine">Die Engine, an die er geht (für die Behälterform).</param>
    /// <returns>Der Auftrag.</returns>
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

            // Die Mitglieder reisen immer mit: eine Quelle, die sie nicht braucht, liest sie nicht.
            Members = plan.SubdlFiles
                .Select((file, i) => new Sources.SourcePackMember(
                    file.FileName,
                    i < plan.Ordered.Count ? plan.Ordered[i].Episode : 0,
                    System.Text.Encoding.UTF8.GetBytes(file.Srt)))
                .ToList(),
        });
    }
}
