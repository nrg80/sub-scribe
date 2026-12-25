using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// F-M389 (operator order 02.11.2026): supplies the missing episode of a season that is otherwise
/// ready for a pack.
/// <para>
/// A complete season used to dissolve into single uploads as soon as one of its episodes was not
/// part of the current run — the episode was up already, so there was nothing to send for it, and
/// the pack lost its eighth member. The filler closes that gap: for an episode nobody has queued,
/// it returns the candidate a pack may carry, built from the subtitle that is already on SubDL.
/// </para>
/// <para>
/// The contract is deliberately narrow and fail-closed. A filler returns a candidate ONLY when the
/// text it extracted passes the same gates the single upload path applies AND its content is
/// already known to the registry — that is the proof that it was uploaded before. Anything else is
/// <c>null</c>: an invented episode, a QA-failed subtitle or a never-uploaded track must never
/// enter a pack, because the pack claims to be the complete season.
/// </para>
/// </summary>
public interface IPackFiller
{
    /// <summary>
    /// Builds the pack candidate for one aired episode of a season, from the subtitle the library
    /// already holds for it.
    /// </summary>
    /// <param name="imdbId">Series IMDb id — the season is identified by this and the season number.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number that no candidate of the buffer covers.</param>
    /// <param name="lang">SubDL language code the pack is built for.</param>
    /// <param name="hearingImpaired">HI/SDH variant the pack is built for.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The candidate, or null when this episode cannot join the pack.</returns>
    Task<SeasonPackCoordinator.Candidate?> FillAsync(
        string imdbId, int season, int episode, string lang, bool hearingImpaired, CancellationToken ct);

    /// <summary>
    /// F-M659: true when the last fill returned null because the extraction pass itself failed, not
    /// because the content is missing. Such a null must not become a stored refusal.
    /// </summary>
    bool LastFillInconclusive { get; }

    /// <summary>
    /// F-M1010: true when the last <see cref="EpisodeCannotJoin"/> was rejected for a reason that
    /// holds equally for every language of the season (the episode is not in the library).
    /// </summary>
    bool LastCannotJoinIndependentOfLanguage { get; }

    /// <summary>
    /// F-M442 (operator 04.11.2026): the source facts of an aired episode — quality and frame rate,
    /// read WITHOUT extracting anything. The coordinator asks them before the first fill, so a season
    /// of mixed sources is refused without pulling a single text out of a container.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <returns>Quality and frame rate, null where the library cannot answer.</returns>
    (string? Quality, string? Framerate) SourceFacts(string imdbId, int season, int episode);

    /// <summary>
    /// F-M433 (operator order 03.11.2026, "wieso geht Tracker einzeln hoch?"): says whether the episode's
    /// FILE carries an embedded track of this language and variant.
    /// <para>
    /// The store only knows what was already uploaded or observed, so a season whose texts are going up
    /// for the FIRST time is unknown to it — the completeness gate read that as "the language is missing"
    /// and refused the pack, while the single phase uploaded every episode straight from its file. The
    /// file is the better witness and looking at the stream list costs no extraction.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <param name="lang">SubDL language code.</param>
    /// <param name="hearingImpaired">HI/SDH variant.</param>
    /// <returns>True when at least one embedded track of that language and variant exists.</returns>
    bool FileCarriesLanguage(string imdbId, int season, int episode, string lang, bool hearingImpaired);

    /// <summary>
    /// F-M1175: the same question for a WHOLE season, answered from the written census instead of from
    /// a live look at every file. The census is read once (ffprobe on the container's header, no text
    /// decoded), stays valid until a file changes and is the only file witness the pack decision uses.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="aired">Aired episode numbers.</param>
    /// <param name="lang">SubDL language code.</param>
    /// <param name="hearingImpaired">HI/SDH variant.</param>
    /// <param name="carried">How many aired episodes the census finds with that language.</param>
    /// <param name="missing">The episodes the census misses, comma separated, "-" when none.</param>
    /// <returns>True when every aired episode carries it.</returns>
    bool SeasonCensusCarries(string imdbId, int season, IReadOnlyList<int> aired, string lang, bool hearingImpaired, out int carried, out string missing);

    /// <summary>
    /// F-M433: the language pairs the files of a season carry. The pack plan starts from the store's
    /// languages; this adds the ones only the files know, so a first-time season can still be a pack.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <returns>The pairs found in the files of that season.</returns>
    IReadOnlyCollection<(string Language, bool HearingImpaired)> FileLanguages(string imdbId, int season);

    /// <summary>
    /// F-M600 (operator approval 18.11.2026: "yes"): can this episode not join the pack at all, and
    /// for a reason the store already knows? The question is asked without any extraction — only the
    /// file's track list and the verdicts in the store. Purpose: a pack that fails on a single episode
    /// should not extract the episodes before it first. Measured 18.11.2026: 8 attempts,
    /// 45.7 s, **0 packs** — the most expensive (tt9737326) needed 20 s, because only episode 3 tripped the gate.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <param name="lang">SubDL language code.</param>
    /// <param name="hearingImpaired">HI/SDH variant.</param>
    /// <param name="reason">Why the episode cannot join, when it cannot.</param>
    /// <returns>True when the store and the stream list already prove the episode cannot join.</returns>
    bool EpisodeCannotJoin(string imdbId, int season, int episode, string lang, bool hearingImpaired, out string reason);
}
