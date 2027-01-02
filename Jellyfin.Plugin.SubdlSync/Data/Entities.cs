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

namespace Jellyfin.Plugin.SubScribe.Data;

/// <summary>
/// The four states a subtitle can be in. Everything else is derived.
/// <para>
/// There is deliberately no "settled"/"done" state: "is this position finished?" is answered by
/// the presence of one of the three stored states below. The previous model carried a separate
/// settled row next to the outcome row, which duplicated every verdict and forced every reader
/// to know both layers.
/// </para>
/// </summary>
public static class SubtitleStatus
{
    /// <summary>The subtitle was uploaded to SubDL.</summary>
    public const string Uploaded = "uploaded";

    /// <summary>The subtitle was not accepted. <see cref="SubtitleState.Reason"/> says by whom and why.</summary>
    public const string Rejected = "rejected";

    /// <summary>The subtitle was downloaded from SubDL.</summary>
    public const string Downloaded = "downloaded";

    /// <summary>
    /// ST-08: the track was SEEN, no verdict exists. Written by whoever reads the streams or the
    /// directory without doing anything about it (seeder scan, download pipeline) — it records the
    /// file fact (language, HI) and deliberately claims nothing else.
    /// <para>
    /// Needed because the embedded area had exactly ONE writer (the upload pipeline), so with
    /// <c>UploadEnabled=false</c> — the shipped default — no embedded row existed at all. A reader
    /// that depends on that area (the HI question, ST-07) then answered "HI absent" forever for a
    /// container that already carried the track, and nothing could ever correct it.
    /// </para>
    /// <para>
    /// NOT terminal by design: <see cref="SubtitleStatus.Uploaded"/> and
    /// <see cref="SubtitleStatus.Rejected"/> are verdicts that close a position, an observation is
    /// not. Every terminality check must keep filtering for the verdict values, otherwise this state
    /// would mark work as done that was never attempted.
    /// </para>
    /// </summary>
    public const string Observed = "observed";

    /// <summary>Nothing recorded yet. Never stored — absence of a row.</summary>
    public const string Pending = "pending";
}

/// <summary>
/// Why a subtitle was rejected. Stored in <see cref="SubtitleState.Reason"/> so the verdict itself
/// stays one state (<see cref="SubtitleStatus.Rejected"/>).
/// <para>
/// The distinction that matters operationally is WHO rejected: a remote rejection is final and
/// unactionable, a local quality rejection means the file itself could be improved, and a
/// self-echo rejection only says "we already uploaded this pair in this run".
/// </para>
/// </summary>
public static class RejectReason
{
    // --- rejected by SubDL (remote, final) ---
    /// <summary>SubDL already holds this exact subtitle content.</summary>
    public const string DuplicateRemote = "duplicate-remote";

    /// <summary>SubDL reports identical content.</summary>
    public const string DuplicateContent = "duplicate-content";

    // --- rejected by our own quality gates ---
    /// <summary>Below the 2 KB floor.</summary>
    public const string TooSmall = "too-small";

    /// <summary>Fewer than 30 cues.</summary>
    public const string TooFewCues = "too-few-cues";

    /// <summary>Detected content language does not match the tag (suffix carries the detail).</summary>
    public const string LanguageMismatch = "lang-mismatch";

    /// <summary>Timings unparseable, non-monotonic or implausible.</summary>
    public const string BadStructure = "bad-structure";

    /// <summary>Cue span does not match the item runtime.</summary>
    public const string RuntimeMismatch = "runtime-mismatch";

    // --- rejected because the stream carries no usable language tag ---
    public const string UndOff = "und-off";

    /// <summary>Untagged stream, too little text to detect a language.</summary>
    public const string UndTooSmall = "und-too-small";

    /// <summary>
    /// UP-40 (operator decision 17.11.2026: variant B): the extraction of this track
    /// failed — no verdict about the subtitle, but about access to it. The rejection
    /// stands in the existing store (no field of its own, no schema step) and counts as
    /// outdated after seven days: then the track gets its next attempt.
    /// </summary>
    public const string ExtractionFailed = "extraction-failed";

    /// <summary>
    /// UP-37 (operator instruction 17.11.2026: "The track should then be closed for tvsubtitles or mst,
    /// the pair. Unsupported language or so"): none of the enabled sources carries this
    /// language. tvsubtitles.net offers 24 languages (en, es, fr, de, br, ru, ua, it, gr, ar, hu, pl, tr,
    /// nl, pt, sv, da, fi, ko, cn, jp, bg, cz, ro) — Norwegian, Slovak or Estonian are not
    /// among them, neither in the language filter nor as a flag (measured 17.11.2026: <c>sk.gif</c>/<c>no.gif</c>
    /// answer 404, <c>de.gif</c> 200). Without this verdict the log named the pair in every run
    /// as still "still open for tvsubtitles" (1.316 DUE rows, 104 of them for Norwegian).
    /// </summary>
    public const string UnsupportedLanguage = "unsupported-language";

    /// <summary>Untagged stream, language could not be detected.</summary>
    public const string UndDetectionFailed = "und-detection-failed";

    /// <summary>Language tag could not be mapped to a SubDL language.</summary>
    public const string UnmappedLanguage = "unmapped-language";

    // --- rejected by our own self-echo guard ---
    /// <summary>This (file, language, HI) pair was already uploaded in this run.</summary>
    public const string SelfEcho = "duplicate-self-echo";

    // --- download side: a candidate was fetched, screened and discarded ---
    /// <summary>A download candidate was fetched and failed a gate. The gate is the reason suffix.</summary>
    public const string CandidateRejected = "candidate-rejected";
}

/// <summary>
/// Compatibility record for the database itself (area 0). Exactly one row, updated on startup.
/// <para>
/// Read at startup to answer "can I safely touch this file?". A data file written by a NEWER
/// plugin version than the one running must not be modified — the newer version may rely on
/// fields this build does not know, and writing would silently drop them.
/// </para>
/// </summary>
/// ST-14: structural changes are NOT migrated. An unrecognised schema version is ignored
/// rather than rewritten; the database reset is the intended path.
public class MetaEntity
{
    /// <summary>Fixed primary key.</summary>
    public string Id { get; set; } = "db";

    /// <summary>
    /// Structure version of this data file. Bumped by hand whenever the shape of the stored
    /// documents changes in a way an older build could not handle.
    /// </summary>
    // ST-14: raised by hand whenever the stored shape changes; a higher value disables writing.
    public int SchemaVersion { get; set; }

    /// <summary>Plugin version that wrote this file last.</summary>
    public string? PluginVersion { get; set; }

    /// <summary>Jellyfin server version, for diagnosing API-related breakage.</summary>
    public string? JellyfinVersion { get; set; }

    /// <summary>When this record was last written.</summary>
    public DateTime Updated { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Area 2: one row per video file, keyed by the stable OSHash/media hash.
/// <para>
/// The embedded subtitle streams of this file live in <see cref="TrackEntity"/> with this
/// hash as their parent — they have no existence of their own, which is why they are stored
/// beneath the file rather than beside it.
/// </para>
/// </summary>
/// ST-12: one record per video file, keyed by a random, immutable FileId (ST-21). For a series episode
/// the stored ids are the SHOW ids, never episode or season ids.
/// ST-12: state is split by the kind of thing described - tracks live under their video file,
/// sidecars carry their own record, and the file record holds path, ids and the derived aggregates.
/// ST-21: until schema 21 the OSHash was the key. A hash describes the CONTENT; a newly tagged
/// container thereby got a new identity together with new track identifiers, although file and tracks were the same.
/// Since schema 22 the identifier is random and immutable, the hash a property beside it.
public class FileEntity
{
    /// <summary>
    /// ST-20: the primary key — <c>#yyyyy</c>, five characters from the alphabet with a leading
    /// <c>#</c>. Random, unique, immutable.
    /// </summary>
    public string FileId { get; set; } = string.Empty;

// ST-20

    /// <summary>
    /// ST-21: the OSHash (size plus the first and last 64 KB). It is the property by which the file
    /// is RECOGNISED — not its identity: if the hash stays the same, it is the same file; if it
    /// changes, the row keeps its identifier and gets a new hash.
    /// </summary>
    public string? OsHash { get; set; }

    /// <summary>Date name (not the full path), for the osHash check against name and path.</summary>
    public string? FileName { get; set; }

    /// <summary>File size in bytes at the last sighting.</summary>
    public long? Size { get; set; }

    /// <summary>File mtime in unix seconds at the last sighting.</summary>
    public long? MtimeUnix { get; set; }

    /// <summary>When the row was first written (UTC).</summary>
    public DateTime Created { get; set; } = DateTime.UtcNow;

    /// <summary>Latest known absolute path to the media file.</summary>
    public string? Path { get; set; }

    /// <summary>Jellyfin item ID, when available.</summary>
    public string? JellyfinItemId { get; set; }

    /// <summary>IMDb ID (ttNNNNNNNN). For series this is the SHOW id, never an episode id.</summary>
    public string? ImdbId { get; set; }

    /// <summary>TMDb ID. For series this is the SHOW id, never an episode or season id.</summary>
    public string? TmdbId { get; set; }

    /// <summary>
    /// TM-15 (operator instruction 15.11.2026: "Tvst show number into the store, same level as tvshow
    /// id from tmdb and tmdb"): the number under which the show is listed at tvsubtitles.net —
    /// the same level as <see cref="TmdbId"/> and <see cref="ImdbId"/>, because it answers the same question:
    /// which show IS this file.
    /// <para>
    /// It is determined ONCE (exact TMDb title in the site's show list or, if the show is
    /// missing there, after creating it) and read afterwards instead of searched again. Null means "not yet
    /// determined" — never "no number present": the resolution only writes what it has really seen,
    /// and a failure leaves the field empty.
    /// </para>
    /// </summary>
    public string? TvstShowId { get; set; }

    /// <summary>
    /// TM-14 (schema 14, user order 15.11.2026 "What is what, resolution via tmdb"): the number under
    /// which the FILM is listed at moviesubtitles.org — the same level as <see cref="TmdbId"/>,
    /// <see cref="ImdbId"/> and <see cref="TvstShowId"/>, because it answers the same question: which
    /// film IS this file.
    /// <para>
    /// It is determined ONCE (TMDb title plus TMDb year in the site's search, compared tightly) and
    /// read afterwards instead of searched again. Null means "not yet determined" — never "no number
    /// present": only what the site has really named is written.
    /// </para>
    /// </summary>
    public string? MsubMovieId { get; set; }

    /// <summary>SubDL release ID (sd_id) when known.</summary>
    public string? SdId { get; set; }

    /// <summary>True for series episodes, false for movies.</summary>
    public bool IsSeries { get; set; }

    /// <summary>Season number (series only).</summary>
    public int? Season { get; set; }

    /// <summary>Episode number (series only).</summary>
    public int? Episode { get; set; }

    /// <summary>Languages present in this file, comma separated and sorted. Derived from the embedded tracks.</summary>
    public string? LanguagesAvailable { get; set; }

    /// <summary>
    /// When every embedded subtitle of this file reached a terminal state (uploaded or rejected).
    /// <para>
    /// Explicitly NOT "the video file was uploaded" — the video file never leaves this machine.
    /// Only subtitle data travels to SubDL.
    /// </para>
    /// </summary>
    // UP-04: the upload-side completion mark; a file whose embedded side is complete is skipped.
    public DateTime? SubtitlesUploadedAt { get; set; }

    // ST-19 (21.11.2026): the affiliation stamp per source (UP-36) and the track signature (UP-36) stood
    // here as `CompleteSubdl`/`CompleteTvSubtitles`/`CompleteMsub`/`CompleteSignature`. They have moved into the
    // marker matrix (`Kind = file`, signature in the field `Fingerprint`) and are NO longer
    // kept here: a verdict has exactly one place (ST-19).

    // ST-06 (user decision 02.10.2026): the download-side completion mark is GONE.
    //
    // `SubtitlesDownloadedAt` (a timestamp) and `SubtitlesDownloadedLanguages` (a comma-separated
    // language list, later carrying `:hi` tokens) used to sit here. They were a second truth beside
    // the rows that describe the subtitles, and the two drifted: the reader that decided whether to
    // WRITE the mark and the reader that trusted it asked for different evidence, so a variant
    // embedded in the container kept the mark from ever being written and the item was re-downloaded
    // on every pass (41 downloads in one run against a 50/day limit, 35 marks withheld, the same
    // content hash for three consecutive days).
    //
    // Completeness is derived instead, on every ask, from the files and the embedded rows
    // (`Registry.SubtitleCoverage`). Nothing needs invalidating when a subtitle is deleted because
    // nothing was ever stored as "done" — and the hearing-impaired variant is judged as what it is:
    // its own subtitle datum, with its own language and its own flag.

    /// <summary>Last time a SubDL search ran for this file.</summary>
    public DateTime? LastSearchUtc { get; set; }

    /// <summary>Target-language list the last search was made for.</summary>
    public string? LastSearchLanguages { get; set; }

    /// <summary>
    /// DL-28: last time a search for this file came back EMPTY — no candidate from any source.
    /// An empty answer is re-asked on a longer clock than the configured refetch interval, so a
    /// library full of titles no source carries does not spend its whole search budget on the same
    /// empty questions at every run. Cleared by any search that does return something.
    /// </summary>
    public DateTime? LastSearchEmptyUtc { get; set; }

    /// <summary>
    /// SR-28: the set of sources with which the last search stamp was written — the sum of the
    /// enabled, wired sources of both media kinds, joined alphabetically
    /// (`"moviesubtitles,os,subdl,tvsubtitles"`). The stamp therefore no longer says only "asked",
    /// but "asked, with these sources": if a source is added, one drops out or one is
    /// switched on anew, the stored fingerprint no longer matches the situation and the cadence
    /// runs from the start for this item. Null for rows from before this column — those are
    /// treated by the cadence alone, as before.
    /// </summary>
    public string? LastSearchSources { get; set; }

    /// <summary>
    /// RS-17: per source, the time at which IT last queried this entry, as
    /// <c>key=ticks</c> separated by semicolons. The overall stamp only says "when last" — if a
    /// source is missing in a run, it does not come about at all, and nobody knows who has already
    /// seen the entry.
    /// </summary>
    public string? LastSearchPerSource { get; set; }

    /// <summary>Last time this media record was seen/updated.</summary>
    public DateTime LastSeen { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Shared state fields of a subtitle record, in both areas 2 and 3.
/// </summary>
public abstract class SubtitleState
{
    /// <summary>Two or three letter language code.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>
    /// Hearing-impaired / SDH variant.
    /// <para>
    /// ST-06 (user decision 02.10.2026): the stored value is THREE-valued, not two. A row must say
    /// <c>true</c> or <c>false</c> EXPLICITLY; <c>null</c> means "this row does not say". The
    /// distinction is the whole point: a document store has no schema, so a row written before this
    /// field existed reads back as a default, and a default that looks like a decision is how a
    /// missing fact becomes a false claim. An explicit <c>false</c> is a statement (this subtitle is
    /// NOT the variant); a <c>null</c> is a gap that a backfill may fill and no reader may read.
    /// </para>
    /// </summary>
    public bool? HearingImpaired { get; set; }

    /// <summary>
    /// ST-06 (user decision 02.10.2026): the track is FORCED — it carries the lines of
    /// foreign-language scenes, not the film's dialogue.
    /// <para>
    /// An Eigenschaft OF THIS DATUM, exactly like <see cref="HearingImpaired"/>, and stored the same
    /// three-valued way (ST-06): <c>true</c> / <c>false</c> are statements, <c>null</c> is a row
    /// that does not say. It never counts as coverage, so a language whose only track is forced stays
    /// open and is searched for (ST-07).
    /// </para>
    /// <para>
    /// Unlike the hearing-impaired flag it is not bilateral: Jellyfin reports it on its streams, but
    /// SubDL has no forced counterpart — no search filter, no response field, and 0 of 22 candidates
    /// named it when measured live on 02.10.2026. So a forced datum is OBSERVED, never sought,
    /// fetched or uploaded. Recording it is what stops it from being mistaken for the film's
    /// dialogue.
    /// </para>
    /// </summary>
    public bool? Forced { get; set; }

    /// <summary>MD5 of the normalized SRT content, in SubDL's own format. Null when the content was never read.</summary>
    public string? ContentHash { get; set; }

    /// <summary>One of <see cref="SubtitleStatus"/>. Absence of a row means pending.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Rejection reason (one of <see cref="RejectReason"/>, suffixes allowed), else null.</summary>
    public string? Reason { get; set; }

    /// <summary>When <see cref="Status"/> was last set.</summary>
    public DateTime StatusAt { get; set; } = DateTime.UtcNow;

    // ST-19 (21.11.2026): `SubdlId` stood here as "SubDL upload or download id this verdict refers
    // to". Exactly that is kept by the marker matrix as `SourceId` (entry/find) and `UploadId` (submission);
    // the column was the second copy of the same statement and is removed (ST-19/ST-19).

    /// <summary>
    /// TM-12 (operator order 15.11.2026): where this subtitle CAME FROM — <c>subdl</c> or
    /// <c>tvsubtitles</c>. Null means "this row does not say" (an older row, or a file nobody fetched),
    /// which is why it is never guessed. This value is what keeps the two sources apart: a subtitle
    /// fetched from one source is never uploaded to the other (TM-12).
    /// </summary>
    public string? Origin { get; set; }

    /// <summary>
    /// TM-12: the source's OWN id for this subtitle — the tvsubtitles.net subtitle id (for example
    /// <c>170678</c>) or the SubDL entry id. Together with <see cref="Origin"/> it names the original
    /// exactly, so a later check can quote it instead of describing it.
    /// <para>
    /// ST-19 (step B, 22.11.2026): THE COLUMN IS GONE. A foreign id stands since schema 23 in
    /// <c>reference</c> (<c>DownloadSourceId</c>), addressed via the subject's own identifier — it
    /// is thereby evidence PER SOURCE instead of a field on the row, and <c>Origin</c> remains what it
    /// always was: the source name, that is origin, not a verdict.
    /// </para>
    /// </summary>
    // ST-19: `OriginId` stood here until schema 22.

    // ST-19 (21.11.2026): the nine marker columns per source and direction (`SubdlDownloadId`,
    // `SubdlUploadId`, `SubdlUploadedAt`, the same for tvsubtitles and moviesubtitles) stood here and
    // on the sidecars. They have moved into the marker matrix (anchor = media hash, kind = `track` or
    // `track-hi`, `SourceId` = fetch id, `UploadId` = submission id, `ClosedAt` = submission time) and
    // are NO longer kept here: a verdict has exactly one place (ST-19).
    // ST-19 (21.11.2026): the same holds for `SubdlId`. The column stood here and on the sidecars and
    // repeated what the matrix keeps as `SourceId`/`UploadId` — it is removed together with the field. What
    // remains is the origin alone (`Origin`/`OriginId`); it says WHERE the text came from, not what
    // the source has judged about it.
}

/// <summary>
/// Area 2, beneath the file: one row per embedded subtitle stream.
/// <para>
/// The key is (media hash, stream position) because that IS the identity of an embedded track —
/// it has no name and no independent existence. Two streams of one file can share a language
/// (a normal and an SDH variant, or two releases), so the language alone must never identify the
/// row; conflating them is what made one rejected stream block all its siblings.
/// </para>
/// </summary>
/// ST-12: one record per embedded subtitle stream, keyed by a random TrackId that is unique within its
/// file (ST-21). Two streams of one file can share a language (a normal and an SDH variant); the
/// position stays a column because it is how a caller addresses the stream today.
public class TrackEntity : SubtitleState
{
    /// <summary>
    /// ST-20: the primary key — <c>#yyyyy#zzz</c>: the file id, a <c>#</c> and three characters. The
    /// three characters are unique within the file; the file id stands in the same column, so
    /// the id is globally unique and readable.
    /// </summary>
    public string TrackId { get; set; } = string.Empty;

    /// <summary>
    /// ST-20: the file the track belongs to — DERIVED from <see cref="TrackId"/>, not
    /// stored. A column of its own would be the same statement a second time, and two statements can
    /// differ.
    /// </summary>
    public string FileId
    {
        get => ScribeIds.FileOf(TrackId);
    }

// ST-19

    /// <summary>
    /// ST-21: the TRACK NUMBER per file — from ONE number space for embedded tracks and sidecars,
    /// assigned on first sight, never issued anew and never reused. It is NOT the
    /// ffmpeg index: ffmpeg counts only what currently lies in the container, and sidecars stand in between.
    /// The index is derived at runtime (<see cref="TrackNumbers.FfmpegIndex"/>).
    /// </summary>
    public int TrackNumber { get; set; }

    /// <summary>
    /// The OSHash of the file the track belongs to — the address under which the callers
    /// keep it today (ST-08). It is a property of the file and is carried langs on a re-hash.
    /// </summary>
    public string MediaHash { get; set; } = string.Empty;

    /// <summary>ffmpeg stream position (0:s:N) as last observed — a property, never the identity.</summary>
    public int SubPos { get; set; }

    /// <summary>ST-21: when the row was first written (UTC).</summary>
    public DateTime Created { get; set; }

    /// <summary>ST-21: when the track was last seen in its file (UTC).</summary>
    public DateTime LastSeen { get; set; }

    /// <summary>
    /// When language DETECTION last ran for this position, or null when it never did.
    /// <para>
    /// Detection is the expensive half of the gate (extraction plus classification), and for a
    /// track the detector cannot classify the answer never changes. Recording the attempt is what
    /// lets the next scan skip it instead of re-opening the media file: the seeder's cheap
    /// pre-check only asks whether an untagged track EXISTS, and a track that stays untagged
    /// passes that question forever. Per TRACK, not per file — a file can have one unresolved
    /// track beside forty settled ones.
    /// </para>
    /// <para>
    /// A tag write gives the file a new hash and therefore fresh rows, which is the one event
    /// that should retry. Set by the gate, read by the gate and by the refresh worker.
    /// </para>
    /// </summary>
    public DateTime? DetectionAttemptedAt { get; set; }

    /// <summary>How the last detection attempt ended — one of <see cref="DetectionOutcome"/>, else null.</summary>
    public string? DetectionOutcome { get; set; }

    /// <summary>
    /// DL-26 (operator order 02.01.2027): cached result of the download-gate chain for this text track.
    /// The value is null until the gate runs, then either "ok" or the short failure reason produced
    /// by <see cref="Qa.QaGates.DownloadGateFailure"/>. Cached per file hash + stream position + language
    /// so the expensive extraction/classification only happens once per media file version.
    /// </summary>
    public string? GateVerdict { get; set; }

    /// <summary>DL-26: when the cached gate verdict was measured. Null while the track is untested.</summary>
    public DateTime? GateMeasuredAt { get; set; }

    /// <summary>DL-26: number of cues seen when the gate ran. Diagnostic only.</summary>
    public int? CueCount { get; set; }

    /// <summary>DL-26: number of characters in the extracted text when the gate ran. Diagnostic only.</summary>
    public int? CharCount { get; set; }

}

/// <summary>
/// How a per-track language detection attempt ended. Stored on the embedded track row alongside
/// <see cref="TrackEntity.DetectionAttemptedAt"/>.
/// </summary>
public static class DetectionOutcome
{
    /// <summary>A language was detected and written into the container.</summary>
    public const string Resolved = "resolved";

    /// <summary>The track held no text at all, so there was nothing to classify.</summary>
    public const string NoText = "no-text";

    /// <summary>The track held less text than the 2 KB floor — a verdict would be garbage.</summary>
    public const string TooSmall = "too-small";

    /// <summary>The classifier returned no confident verdict for the text it was given.</summary>
    public const string Failed = "failed";
}

/// <summary>
/// Area 3: one row per loose .srt sidecar file.
/// <para>
/// Keyed by the normalized CONTENT hash rather than by name or language. That is what makes a
/// sidecar an independent thing: the same subtitle text stays "known" when the file is renamed
/// or moved, and two sidecars that share a language but differ in content stay two rows instead
/// of collapsing into one. The filename is kept for reference only and deliberately plays no part
/// in the identity.
/// </para>
/// </summary>
/// ST-12: one record per loose .srt file, addressed by the normalized content hash (ST-09), so a
/// sidecar stays known after a rename or a move, and two sidecars differing in text stay two rows.
/// ST-21: the IDENTITY is the track identifier, not the content: a sidecar is "this subtitle track
/// of this file", its display is <c>0000-yyyyy-zzz</c> — it deliberately carries NO pack (no packs
/// are built from sidecars), but shares its file's number space with the embedded tracks.
public class SidecarEntity : SubtitleState
{
    /// <summary>
    /// ST-20: the primary key — <c>#yyyyy&amp;zzz</c>: the file id, a <c>&amp;</c> and three characters
    /// from the file's shared number space. The <c>&amp;</c> is not a character of the alphabet, so
    /// a sidecar can never collide with an embedded track of the same file.
    /// </summary>
    public string TrackId { get; set; } = string.Empty;

    /// <summary>ST-20: the host file — DERIVED from <see cref="TrackId"/>, not stored.</summary>
    public string FileId
    {
        get => ScribeIds.FileOf(TrackId);
    }

    // ST-21: a sidecar belongs to NO pack — no packs are built from sidecars, and
    // a `pack_track` row for it would claim a membership that does not exist.

    /// <summary>ST-21: the track number from the host file's shared number space.</summary>
    public int TrackNumber { get; set; }

    /// <summary>When the row was first written (UTC).</summary>
    public DateTime Created { get; set; } = DateTime.UtcNow;

    /// <summary>Last time this sidecar was seen on disk (UTC).</summary>
    public DateTime LastSeen { get; set; } = DateTime.UtcNow;

    /// <summary>File name (not the full path) of the sidecar, for diagnostics.</summary>
    public string? FileName { get; set; }

    /// <summary>Media hash of the file this sidecar sits next to (address, not identity).</summary>
    public string MediaHash { get; set; } = string.Empty;

    /// <summary>Full path of the sidecar as last seen, for diagnostics.</summary>
    public string? Path { get; set; }

    /// <summary>IMDb id of the media, for lookups that do not know the media hash.</summary>
    public string? ImdbId { get; set; }

    /// <summary>TMDb id of the media (show id for series).</summary>
    public string? TmdbId { get; set; }

    /// <summary>True when the parent file is a series episode.</summary>
    public bool IsSeries { get; set; }

    /// <summary>Season number of the parent file (series only).</summary>
    public int? Season { get; set; }

    /// <summary>Episode number of the parent file (series only).</summary>
    public int? Episode { get; set; }
}

/// <summary>
/// ST-12/DL-16/ST-19: the discarded download candidates stood until schema 22 in a separate
/// table (<c>rejected_candidates</c>, key <c>item|language|subdl-id</c>). They have merged into
/// <see cref="BadAppleEntity"/> with ST-19 — the same statement ("this foreign entry was bad"),
/// but addressed via the store's SUBJECT instead of a Jellyfin item id, and with the foreign
/// identifier in the place where it is explicitly allowed.
/// </summary>
/// <summary>DL-16: what a report needs about the candidate that failed, as stored.</summary>
/// <param name="NId">Subtitle report id.</param>
/// <param name="Finding">Bare finding.</param>
/// <param name="ReleaseName">Release name as SubDL lists it.</param>
public sealed record ReportFacts(string NId, string Finding, string ReleaseName, string? Member = null);

/// <summary>
/// Area 1: OSHash cache entry mapping a media path to its computed hash.
/// <para>
/// Pure cache — losing it costs a recomputation and nothing else, which is why it is keyed by
/// path while every other area is keyed by a hash.
/// </para>
/// </summary>
public class OshashEntity
{
    /// <summary>Absolute media path as primary key.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Computed OSHash value.</summary>
    public string Hash { get; set; } = string.Empty;

    /// <summary>File size at time of hashing.</summary>
    public long Size { get; set; }

    /// <summary>Last hash computation timestamp.</summary>
    public DateTime Updated { get; set; } = DateTime.UtcNow;

    /// <summary>File mtime (unix seconds) the hash was computed against.</summary>
    public long MtimeUnix { get; set; }
}

/// <summary>
/// Generic key/value counters with optional expiration (retry and QA-fail budgets).
/// </summary>
public class CounterEntity
{
    /// <summary>Database-assigned auto-id. No longer the identity — see the Key above.</summary>
    public int Id { get; set; }

    /// <summary>Counter key, namespaced, e.g. "not-found:tt1234567".</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Current integer value.</summary>
    public int Value { get; set; }

    /// <summary>Optional expiration (UTC). Null = never.</summary>
    public DateTime? Expires { get; set; }

    /// <summary>Last update timestamp.</summary>
    public DateTime Updated { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// High-level pipeline run bookkeeping.
/// </summary>
public class PipelineRunEntity
{
    /// <summary>Legacy auto-assigned id from the previous document store.</summary>
    public int Id { get; set; }

    /// <summary>Direction: download, upload or both.</summary>
    public string Direction { get; set; } = string.Empty;

    /// <summary>Trigger source: scheduled, manual, event.</summary>
    public string Trigger { get; set; } = string.Empty;

    /// <summary>Run start time.</summary>
    public DateTime Started { get; set; } = DateTime.UtcNow;

    /// <summary>Run end time; null while running.</summary>
    public DateTime? Ended { get; set; }

    /// <summary>Number of items queued.</summary>
    public int ItemsTotal { get; set; }

    /// <summary>Number of items terminal.</summary>
    public int ItemsDone { get; set; }
}

/// <summary>
/// Cumulative subtitle counters shown in the configuration GUI.
/// <para>
/// These used to live in the plugin configuration XML (LG-03), which meant they were stored next to
/// user settings while the data they describe lives in the database — so a database reset left them
/// untouched and the display drifted away from the data it claimed to report (measured 25.09.2026:
/// after a reset the database held 311 uploaded rows while the display still said 743). They now live
/// in the database, which makes them part of the same reset and incapable of drifting.
/// </para>
/// <para>
/// Single row, fixed key <c>"status"</c> — this is a running total, not a per-item record.
/// </para>
/// </summary>
public class StatusStatsEntity
{
    /// <summary>Fixed primary key.</summary>
    public string Id { get; set; } = "status";

    /// <summary>Total subtitles uploaded since <see cref="SinceUtc"/>.</summary>
    public long Uploaded { get; set; }

    /// <summary>Total subtitles downloaded since <see cref="SinceUtc"/>.</summary>
    public long Downloaded { get; set; }

    /// <summary>
    /// CF-17 (operator order 26.11.2026: "Season packs uploaded should count under seasonpacks only,
    /// no longer under subtitles. A zip is a seasonpack"): season packs uploaded since
    /// <see cref="SinceUtc"/>. One accepted container is
    /// ONE pack, however many episodes it carries — and those episodes are no longer counted as
    /// subtitles, so the two rows never describe the same delivery twice.
    /// </summary>
    public long SeasonPacksUploaded { get; set; }

    /// <summary>
    /// CF-17: season packs downloaded since <see cref="SinceUtc"/> — counted per ARCHIVE, not per
    /// episode: the one fetched zip is one pack, and the further episodes served from that same zip
    /// count neither as a pack nor as a subtitle.
    /// </summary>
    public long SeasonPacksDownloaded { get; set; }

    /// <summary>
    /// SR-34 (operator instruction 12.12.2026: two rows that explicitly show files/subs):
    /// the number of SUBTITLES that sat in the stored individual files. The neighbouring column counts
    /// the FILES — one fetch can be a container with several SRTs, which is why the two
    /// numbers diverge and are shown as "files/subs".
    /// </summary>
    public long DownloadedSubs { get; set; }

    /// <summary>
    /// : the second number of the upload direction (operator, 12.12.2026: "And please
    /// balance it the same way for upload"). As in the download direction, files and subtitles are not the same:
    /// a season pack is one file with many subtitles.
    /// </summary>
    public long UploadedSubs { get; set; }

    /// <summary>
    /// SR-34: the same for the season packs — subtitles in the stored archive, not served
    /// episodes.
    /// </summary>
    public long SeasonPackSubs { get; set; }

    /// <summary>
    /// LG-05: the subtitles IN the uploaded containers — the second number of the row
    /// "Season packs uploaded (files/subs)".
    /// </summary>
    public long SeasonPackSubsUploaded { get; set; }

    /// <summary>
    /// LG-04: candidates FETCHED and then thrown away, per direction — every reject path, not the QA
    /// gates alone. Renamed from <c>QaRejectedDownload</c> when the meaning widened: a fetched
    /// candidate discarded because its content was already known, or because no usable bytes came
    /// back, spends a request just like a gate rejection does. Reconciles with the day's quota:
    /// requests = saved + rejected. Nothing that was never fetched is counted.
    /// </summary>
    public long RejectedDownload { get; set; }

    /// <summary>
    /// unmapped language, self-echo, duplicate-remote, forced (ST-06). Same rule as the download:
    /// one field, every reject path.
    /// </summary>
    public long RejectedUpload { get; set; }

    /// <summary>
    /// LG-03: downloaded subtitles that were FITTED to their audio track — the correction applied,
    /// not merely offered. The volume counter counts subtitles that arrived; this one counts the ones
    /// the run had to move, which is why it is reported next to the corrections and not next to the
    /// volume. Download only: the upload direction has no audio fit.
    /// </summary>
    public long FittedToAudio { get; set; }

    /// <summary>
    /// UP-51 (operator finding 07.12.2026: "0x autosync is in the statistics... does that count the
    /// textsyncs?"): downloaded subtitles that were FITTED against the file's own embedded
    /// subtitle track. The second way of measuring the fit (DL-19) had no counter up to here: the
    /// statistics showed only `FittedToAudio`, and a run with 24 text fits and 0 audio fits therefore
    /// reported 0. Own bucket, own row — the reader should see WHICH measurement took effect.
    /// </summary>
    public long FittedToSubtitle { get; set; }

    /// <summary>
    /// SR-26 (Betreiber-Anweisung 09.12.2026: „Bescheid"): the reasons behind
    /// <see cref="RejectedDownload"/>, as a JSON object (<c>{"qa":2,"content-known":1}</c>).
    /// <para>
    /// The sum alone could not answer "what were the two?", and three of the five counting sites in
    /// the download run wrote no log line of their own. The column carries the breakdown beside the
    /// sum so the statistics answer the question themselves.
    /// </para>
    /// </summary>
    public string RejectedReasons { get; set; } = "{}";

    /// <summary>
    /// DL-16 (operator order 10.11.2026: "New statistics field download: broken subtitle reported to
    /// SubDL after Auto-Sync"): subtitles this run reported to SubDL as broken — a file that failed
    /// its content gates or answered empty TWICE, and whose report the portal confirmed. It sits
    /// directly behind the Auto-Sync row because it belongs to the same story: the fit measures the
    /// file, and when the measurement says the upload is broken, this is where the answer goes. Only
    /// an accepted report counts; a deferred or refused one is not a report.
    /// </summary>
    public long BrokenReported { get; set; }

    /// <summary>
    /// LG-05: media FILES whose language codes were written by the seeder's allocation pass — not a
    /// download and not an upload. One count is one file that got at least one real tag where it had
    /// switch or a detector that could not decide all leave it at 0. Collapsed to one per file on
    /// purpose — a file with three tags is one file edited, and that is the question the line
    /// answers. It belongs on the status row because the row otherwise reports only what entered the
    /// library, never that the library itself was rewritten.
    /// </summary>
    public long LanguageCodesAllocated { get; set; }

    /// <summary>
    /// TM-27 (operator order 01.01.2027: "Jellyfin ids corrected als Statistikzaehler"): Jellyfin
    /// library items whose IMDb/TMDb ids were corrected by the library id worker. The worker tests
    /// each item's ids against TMDb by title and year and writes the corrected pair back to Jellyfin;
    /// this counter rises by the number of real corrections, not by the number tested. It is neither a
    /// download nor an upload — it is an edit the seeder's companion worker made to the library metadata.
    /// </summary>
    public long IdsCorrected { get; set; }

    /// <summary>Start of the counting period; set by "Reset statistics", null before first use.</summary>
    public DateTime? SinceUtc { get; set; }

    /// <summary>Last time a counter changed.</summary>
    public DateTime Updated { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// The LAST run of one worker (scheduled task), one row per worker.
/// <para>
/// Deliberately not a run HISTORY: the key is the worker's own task key, so a new run overwrites the
/// previous row and the area can never grow. A history would need a retention policy and a prune
/// path; the question this answers — "when did each worker last run, and how did it end?" — needs
/// exactly one row per worker.
/// </para>
/// <para>
/// Stored in the DATA FILE rather than in memory: the previous status lived in static fields, so a
/// Jellyfin restart reset it to "never run" and the GUI claimed a task had never executed minutes
/// after it had (measured 30.09.2026). A database row survives a restart and is wiped by a database
/// reset, which is the honest scope for it.
/// </para>
/// </summary>
public class WorkerRunEntity
{
    /// <summary>The worker's task key — the row's own primary key, so it can never duplicate.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Display name of the worker as Jellyfin shows it.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Run start (UTC); null for a worker that has not run yet.</summary>
    public DateTime? Started { get; set; }

    /// <summary>Run end (UTC); null while the worker is still running.</summary>
    public DateTime? Ended { get; set; }

    /// <summary>
    /// How the run ended: <c>ok</c>, <c>failed</c>, <c>cancelled</c>, <c>skipped</c> (disabled or
    /// deferred by the global run lock) or <c>never</c> for a worker that has not run yet.
    /// <para>
    /// One word, and the GUI shows it as-is. It used to render as a sentence plus a parenthesised
    /// detail, which the user rejected outright: "one worker, one indicator, one date, one end status"
    /// (30.09.2026).
    /// </para>
    /// </summary>
    public string Outcome { get; set; } = "never";

    /// <summary>
    /// Detailed summary of the run, kept for diagnosis and the status endpoint. NOT shown in the
    /// Workers section: that line carries only light, date and outcome. Retained because it is the
    /// only durable trace of what a run actually did once the log has rotated.
    /// </summary>
    public string Detail { get; set; } = string.Empty;

    /// <summary>
    /// True when this run was a dry run, so the GUI can say so without the outcome line carrying a
    /// sentence. A dry run's numbers are hypothetical, and a reader who cannot see the flag would
    /// take the run for a real one — but the note belongs beside the outcome, not in the detail text.
    /// </summary>
    public bool DryRun { get; set; }
}

/// <summary>
/// ST-22 (operator order 02.11.2026): one row per season pack this plugin published, keyed by the
/// season it covers — "&lt;imdb&gt;|S&lt;season&gt;|&lt;lang&gt;|&lt;hi|plain&gt;".
/// <para>
/// WHY IT EXISTS: a pack could only ever be built while every episode of the season was still in the
/// run's upload queue. Once the episodes had gone up individually the season could never become a
/// pack again, because nothing persisted the fact that it had been attempted — a later run would
/// either repeat the same pack forever or never try again. The row is that fact: it says which
/// season, in which language and variant, was packed, under which release, with which members, and
/// which single uploads it absorbed.
/// </para>
/// <para>
/// The absorbed ids are kept deliberately. Folding singles into a pack means deleting them from
/// SubDL, and a deletion with no record is a deletion nobody can audit or undo; with the ids on the
/// row the plugin can name what it removed and put it back when a pack upload fails after them.
/// </para>
/// </summary>
public class PackEntity
{
    /// <summary>SR-05: the source that carries the pack — SubDL builds its containers itself.</summary>
    public const string SubdlSource = "subdl";

    /// <summary>SR-05: the second source that has known season packs since SR-05.</summary>
    public const string TvSubtitlesSource = "tvsubtitles";

    /// <summary>
    /// ST-20: the primary key — <c>[xxxx]</c>, four characters in square brackets. Random, unique,
    /// immutable. The brackets are the mark of the level and are not in the alphabet.
    /// </summary>
    public string PackId { get; set; } = string.Empty;

    /// <summary>
    /// ST-22/SR-05: the SEASON KEY — "&lt;imdb&gt;|S&lt;season&gt;|&lt;lang&gt;|&lt;hi|plain&gt;|&lt;source&gt;".
    /// From ST-21 on it is NO longer the identity but the address under which the callers ask for the container
    /// ("is there a row for this season, language, variant and source?"). It remains uniquely
    /// indexed, so that "one container per season/language/variant/source" still holds.
    /// <para>
    /// SR-05: the source stands in the key. Before, there was exactly
    /// one pack per (season, language, variant), because only SubDL built containers; two sources therefore shared one row, and the second
    /// pack would have overwritten the first.
    /// </para>
    /// </summary>
    public string SeasonKey { get; set; } = string.Empty;

    /// <summary>
    /// SR-05: the source the row belongs to (<see cref="SubdlSource"/> or
    /// <see cref="TvSubtitlesSource"/>). Rows from before the column count as
    /// <see cref="SubdlSource"/> — back then SubDL was the only source with packs.
    /// </summary>
    public string Source { get; set; } = SubdlSource;

    /// <summary>Series IMDb id the pack was built for.</summary>
    public string ImdbId { get; set; } = string.Empty;

    /// <summary>Season number.</summary>
    public int Season { get; set; }

    /// <summary>SubDL language code of the pack.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>
    /// Hearing-impaired variant of the pack: <c>true</c>/<c>false</c> are statements, <c>null</c> is a
    /// row that does not say (same three-valued convention as <see cref="SubtitleState.HearingImpaired"/>).
    /// </summary>
    public bool? HearingImpaired { get; set; }

    /// <summary>Release name the pack carries — one release for the whole season, never a mixture.</summary>
    public string? ReleaseName { get; set; }

    /// <summary>ST-21: TMDb id of the series, the same level as the IMDb id.</summary>
    public string? TmdbId { get; set; }

    /// <summary>
    /// ST-21: signature of the members (DL-12/SR-06) — "is this still the same season?". It stands on the
    /// container, because it is a property of its members; the source's VERDICT stands in
    /// <c>upload</c> (ST-19).
    /// </summary>
    public string? Signature { get; set; }

    /// <summary>ST-21: mtime of the newest member file in unix seconds, to which <see cref="Signature"/> belongs.</summary>
    public long? MtimeUnix { get; set; }

    /// <summary>ST-21: how many episodes the pack carries (the count behind <see cref="Episodes"/>).</summary>
    public int EpisodeCount { get; set; }

    /// <summary>Episode numbers the pack carries, comma separated and ascending ("1,2,3").</summary>
    public string Episodes { get; set; } = string.Empty;

    /// <summary>
    /// SubDL ids of the single uploads that were folded into this pack and deleted afterwards, comma
    /// separated. Empty when the pack was built from fresh uploads only.
    /// </summary>
    public string? AbsorbedIds { get; set; }

    /// <summary>
    /// ST-19 (21.11.2026): the container identifier of the source (`PackId`), the members' fingerprint
    /// (`Fingerprint`), the rejection (`RefusalReason`/`RefusedAt`/`RefusedSignature`) and the verdict
    /// `UploadedAt` stood here. They moved into the marker matrix (`Kind = pack`, `SourceId` =
    /// container identifier, `ClosedAt` = verdict, `Fingerprint`, `RefusalReason`/`RefusedAt`/
    /// `RefusalSignature`) and from schema 23 on (ST-19) into the table `upload` respectively
    /// `reference`. This row carries only the MEMBERS — release, episodes, absorbed
    /// individual ids — which are no verdict of a source.
    /// </summary>

    /// <summary>When the row was first written (UTC).</summary>
    public DateTime Created { get; set; } = DateTime.UtcNow;

    /// <summary>When the row last changed (UTC).</summary>
    public DateTime Updated { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// ST-19: ONE pack as the readers see it — the members from the <c>packs</c> row and the verdict
/// from the marker matrix.
/// <para>
/// WHY A TYPE OF ITS OWN: since ST-19 the verdict stands only in <c>source_matrix</c>, the members
/// (release, episodes, absorbed identifiers) continue in <c>packs</c>. Whoever asks "is this container up?" or
/// "why was it rejected?" needs both — and as ONE answer, not as two queries
/// writing happens via <c>ContentHashRegistry.RecordPack</c>/<c>RecordPackRefusal</c>.
/// </para>
/// </summary>
public sealed class PackView
{
    /// <summary>The key of the <c>packs</c> row (show, season, language, variant, source).</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>The source of the container (<see cref="PackEntity.SubdlSource"/> or <see cref="PackEntity.TvSubtitlesSource"/>).</summary>
    public string Source { get; set; } = PackEntity.SubdlSource;

    /// <summary>Show of the container.</summary>
    public string ImdbId { get; set; } = string.Empty;

    /// <summary>Staffel.</summary>
    public int Season { get; set; }

    /// <summary>Language of the container.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>HI variant of the container (three-valued, ST-06).</summary>
    public bool? HearingImpaired { get; set; }

    /// <summary>Release that the container carries.</summary>
    public string? ReleaseName { get; set; }

    /// <summary>Episodes of the container, comma-separated and ascending.</summary>
    public string Episodes { get; set; } = string.Empty;

    /// <summary>The individual identifiers that have been absorbed into this container.</summary>
    public string? AbsorbedIds { get; set; }

    /// <summary>ST-22/ST-19: the identifier of the container AT THE SOURCE (matrix <c>SourceId</c>); null while none is known.</summary>
    public string? PackId { get; set; }

    /// <summary>DL-12/ST-19: fingerprint of the members (matrix <c>Fingerprint</c>) — "is this the same container?".</summary>
    public string? Fingerprint { get; set; }

    /// <summary>SR-06/ST-19: the reason why the source rejected the container; null while nothing was rejected.</summary>
    public string? RefusalReason { get; set; }

    /// <summary>SR-06/ST-19: when it was rejected (UTC).</summary>
    public DateTime? RefusedAt { get; set; }

    /// <summary>SR-06/ST-19: the season signature the rejection rests on.</summary>
    public string? RefusedSignature { get; set; }

    /// <summary>SR-06/ST-19: when the container really went through (matrix <c>ClosedAt</c>); null on rejection.</summary>
    public DateTime? UploadedAt { get; set; }

    /// <summary>True when a matrix row exists for this container at all (verdict or refusal).</summary>
    public bool HasVerdict { get; set; }
}

/// <summary>
/// ST-19 (operator concept §5, 22.11.2026): THE VERDICT OF A SOURCE ABOUT A SUBJECT — table
/// <c>upload</c>.
/// <para>
/// WHAT A ROW MEANS: "this source decided thus about this subject". The subject is
/// one of the four things that carry an identifier (<c>pack</c>, <c>file</c>, <c>track</c>, <c>sidecar</c>),
/// and stands as <see cref="SubjectId"/>; the source is a VALUE in a field, no table per source —
/// a fourth source produces rows, not columns.
/// </para>
/// <para>
/// WHY "CLOSED" IS NO FIELD: <c>UploadedAt</c> set means closed, and nothing else.
/// A yes/no field of its own beside it would be a second statement about the same thing, and two statements
/// can differ. A refusal is no verdict but its opposite — it therefore stands with
/// reason, time and the signature it rests on in the same row, and <c>UploadedAt</c>
/// stays empty.
/// </para>
/// </summary>
public class UploadEntity
{
    /// <summary>
    /// The identifier of the SUBJECT — <c>PackId</c> (4 characters), <c>FileId</c> (5) or <c>TrackId</c> (3).
    /// Which level is meant is said by the table in which the identifier stands; writing the level into the
    /// identifier would be a second truth.
    /// </summary>
    public string SubjectId { get; set; } = string.Empty;

    /// <summary>The source — <c>subdl</c>, <c>tvsubtitles</c> or <c>moviesubtitles</c>.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>When the source accepted the subject (UTC). Set = closed.</summary>
    public DateTime? UploadedAt { get; set; }

    /// <summary>When the source rejected (UTC); null when it was never rejected.</summary>
    public DateTime? RefusedAt { get; set; }

    /// <summary>The reason the source named.</summary>
    public string? RefusedReason { get; set; }

    /// <summary>
    /// SR-06: the signature a REFUSAL rests on (for a pack the season signature). It is the
    /// reason why a rejected pair does not have to be collected anew on every run: if it is the same
    /// on the next run, the verdict is already settled.
    /// </summary>
    public string? RefusalSignature { get; set; }

    /// <summary>
    /// Content signature this verdict belongs to — for a file the track signature (UP-36), for a pack
    /// the members' hash (DL-12). It stands on the VERDICT, not on the subject: a file can be closed for one
    /// source and open for another, and every closure applies to a different
    /// content state.
    /// </summary>
    public string? Fingerprint { get; set; }

    /// <summary>Modification time of the file in Unix seconds to which <see cref="Fingerprint"/> belongs.</summary>
    public long? MtimeUnix { get; set; }

    /// <summary>When the row was last written (UTC) — diagnostics, not a verdict.</summary>
    public DateTime Written { get; set; } = DateTime.UtcNow;

    /// <summary>The composite key of the row (subject and source) — only for the store.</summary>
    public string Key => SubjectId + "|" + Source;
}

/// <summary>
/// ST-19: THE EVIDENCE OF A SOURCE ABOUT A SUBJECT — table <c>reference</c>. The only place where
/// a FOREIGN identifier may stand (exception: <see cref="BadAppleEntity"/>, see there).
/// <para>
/// WHY SEPARATE FROM THE VERDICT: "the source accepted" and "the content came from entry 3758706"
/// are two different statements with two different histories. A fetch carries an id long
/// before anything is uploaded, and a submission can supply an id afterwards when the verdict
/// has long been settled. In one row, every such later delivery would have to overwrite the other.
/// </para>
/// <para>
/// THE FIVE IDENTIFIERS ARE DIFFERENT THINGS: <see cref="DownloadSourceId"/> (foreign entry from which
/// the content came), <see cref="UploadedId"/> (our submission), <see cref="ItemId"/> (Jellyfin),
/// <see cref="SdId"/> (the source's season/release id) and <see cref="Url"/> (for tvsubtitles the
/// page, when the id alone is not enough).
/// </para>
/// </summary>
public class ReferenceEntity
{
    /// <summary>The identifier of the subject (see <see cref="UploadEntity.SubjectId"/>).</summary>
    public string SubjectId { get; set; } = string.Empty;

    /// <summary>The source at which these identifiers apply.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>The foreign entry from which the content came.</summary>
    public string? DownloadSourceId { get; set; }

    /// <summary>Our submission at this source.</summary>
    public string? UploadedId { get; set; }

    /// <summary>The identifier of the Jellyfin item the content belongs to.</summary>
    public string? ItemId { get; set; }

    /// <summary>The source's season/release id (<c>sd_id</c> for SubDL).</summary>
    public string? SdId { get; set; }

    /// <summary>The page of the entry, where a bare identifier is not enough (tvsubtitles.net).</summary>
    public string? Url { get; set; }

    /// <summary>When the row was last written (UTC) — diagnostics.</summary>
    public DateTime Written { get; set; } = DateTime.UtcNow;

    /// <summary>The composite key of the row — only for the store.</summary>
    public string Key => SubjectId + "|" + Source;
}

/// <summary>
/// ST-19: ONE BAD DOWNLOAD — table <c>badapple</c>. The only place where a foreign
/// identifier may stand BESIDE the evidence.
/// <para>
/// WHY THE FOREIGN ID IS EXPLICITLY ALLOWED HERE: the report to the source names exactly this
/// number. "One of our entries is flawed" cannot be reported; "entry 380011 has 0 bytes" can.
/// That is why this row carries <see cref="SourceId"/> — and only this table, only for this purpose.
/// </para>
/// <para>
/// ST-12/DL-16: the store is at the same time the download side's memory — a candidate that
/// was fetched once and discarded is not fetched twice. <see cref="Kind"/> keeps the old
/// distinction: <c>qa</c> excludes the candidate, <c>empty</c> only notes that the package
/// delivered nothing (a one-off failure must not burn a candidate forever).
/// </para>
/// </summary>
public class BadAppleEntity
{
    /// <summary>The state "not yet reported".</summary>
    public const string ReportStateOpen = "open";

    /// <summary>The state "the source accepted the report".</summary>
    public const string ReportStateReported = "reported";

    /// <summary>The identifier of the subject — for a discarded candidate the file it was fetched for.</summary>
    public string SubjectId { get; set; } = string.Empty;

    /// <summary>The source whose entry is flawed.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>The number of the foreign entry — explicitly allowed here, because the report names it.</summary>
    public string SourceId { get; set; } = string.Empty;

    /// <summary>
    /// ST-36: the name of the subtitle WITHIN the foreign entry — empty for a single download.
    /// <para>
    /// Operator decision 22.11.2026, word for word: "Keep it for subs, individually and in the pack". A bad
    /// download is an INDIVIDUAL subtitle, whether it came alone or in a season pack: this
    /// column names the file in the foreign container (e.g.
    /// <c>Sample Show - 2x05 - Episode Title.WEB.GRP.en.srt</c>), empty for a single download.
    /// </para>
    /// <para>
    /// WHY IT BELONGS TO THE KEY: only with it is the consumption counted per SUB instead of per ENTRY —
    /// two broken subtitles of the same pack are two rows, and a bad sub burns only
    /// itself, not the whole pack.
    /// </para>
    /// </summary>
    public string Member { get; set; } = string.Empty;

    /// <summary>The language for which the entry was fetched (the candidate is spent per language).</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Why it was discarded (one of the constants from <see cref="RejectReason"/>, suffixes allowed).</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>The finding as it would go to the source ("downloads with 0 bytes", "no usable cues").</summary>
    public string Finding { get; set; } = string.Empty;

    /// <summary>DL-16: the subtitle's report id at the source, when the search named one.</summary>
    public string NId { get; set; } = string.Empty;

    /// <summary>DL-16: the release name as the source keeps it — the report names the package with both.</summary>
    public string ReleaseName { get; set; } = string.Empty;

    /// <summary>
    /// UP-51 (Betreiber-Befund 07.12.2026: „2 you can see the episode impacted. 1 not so much"):
    /// the media file against which the finding was measured — full name, unabridged. Without it,
    /// a report about a season pack names only the pack name, and the recipient has to look for the episode.
    /// </summary>
    public string MediaFile { get; set; } = string.Empty;

    /// <summary>DL-16: <c>qa</c> or <c>empty</c> — the two kinds of consumption (see class description).</summary>
    public string Kind { get; set; } = "qa";

    /// <summary>DL-16: when the report was accepted by the source; null = (not yet) reported.</summary>
    public DateTime? ReportedAt { get; set; }

    /// <summary>The report state as a word — <c>open</c> or <c>reported</c>.</summary>
    public string ReportState { get; set; } = ReportStateOpen;

    /// <summary>When the row was last written (UTC) — diagnostics.</summary>
    public DateTime Written { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The composite key of the row (subject, source, foreign identifier, member) — only for the
    /// store. ST-36: the member belongs to it, otherwise a bad subtitle from one
    /// pack would overwrite the next one of the same entry.
    /// </summary>
    public string Key => SubjectId + "|" + Source + "|" + SourceId + "|" + Member;
}

/// <summary>
/// ST-19 (operator correction 22.11.2026): THE MEMBERSHIP OF A PACK — table <c>pack_track</c>.
/// <para>
/// The operator says: "The pack is its own id <c>[xxxx]</c> and owns an array of its tracks."
/// An array in a row would be a text field nobody can query; as a mapping table it is
/// the same array, only row by row: one row per (container, track), both as real identifiers.
/// </para>
/// <para>
/// WHY NOT A FIELD ON THE TRACK: a field <c>PackId</c> on <c>track</c> claims that a track belongs
/// to exactly one container — and on the upgrade this value came from the FILE, which carries tracks in many
/// languages. Measured on the real store, that pulled all 315 tracks into the EN-HI pack, while the packs for
/// FR, PT and ES stayed empty. The membership is a statement of the CONTAINER about its members;
/// that is why it stands here and not there.
/// </para>
/// </summary>
public class PackTrackEntity
{
    /// <summary>ST-20: the identifier of the container — <c>[xxxx]</c>.</summary>
    public string PackId { get; set; } = string.Empty;

    /// <summary>
    /// ST-20: the identifier of the embedded track — <c>#yyyyy#zzz</c>. A sidecar is never a member
    /// (no packs are built from sidecars).
    /// </summary>
    public string TrackId { get; set; } = string.Empty;

    /// <summary>When the membership was entered (UTC).</summary>
    public DateTime Added { get; set; } = DateTime.UtcNow;

    /// <summary>The composite key of the row — only for the store.</summary>
    public string Key => PackId + "|" + TrackId;
}
