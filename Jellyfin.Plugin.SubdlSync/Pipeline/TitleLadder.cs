using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// TM-18 (operator requirement 19.11.2026: "after the fourth failure the title is closed";
/// shortened to two attempts on 29.11.2026):
/// the retry ladder around the title question. It is the ONE place that counts and closes — whoever
/// uses it only decides WHAT an attempt is.
/// <para>
/// It lives here and not in the flow, because two places need it: the single submission (there the
/// attempt is the send job for one episode) and the season container (there the attempt is the same
/// job, only with the finished zip — it only goes out once the title is in place, SR-05/SR-14).
/// </para>
/// <para>
/// It only counts judgements: a disturbance (no judgement, e.g. 429 or 5xx) does NOT count as a failure and
/// closes nothing (TM-18); a proof without a readable identifier is likewise no failure, but
/// closes the PAIR (TM-18).
/// </para>
/// </summary>
internal static class TitleLadder
{
    /// <summary>The pauses between the attempts; the last value applies to every further attempt.</summary>
    internal static readonly int[] PauseDurationsMs = { 2000, 4000, 8000 };

    /// <summary>
    /// TM-18: drives the ladder and reports what happened.
    /// </summary>
    /// <typeparam name="T">What an attempt returns (the job's response).</typeparam>
    /// <param name="source">The source key — it is part of the lock key.</param>
    /// <param name="titleId">The identifier of the title in question.</param>
    /// <param name="versuch">One attempt: the send job with the title question.</param>
    /// <param name="gelungen">Is the title in place? Then the ladder is done.</param>
    /// <param name="reason">The attempt's plain text for log and lock.</param>
    /// <param name="schonBelegt">TM-18/TM-18: proven, but without a readable identifier — no failure.</param>
    /// <param name="stoerung">TM-18: no judgement — no failure, closes nothing.</param>
    /// <param name="zwischenZug">What to do before every further attempt (e.g. clear a run cache).</param>
    /// <param name="trockenlauf">A dry run drives exactly one attempt and closes nothing.</param>
    /// <param name="logMode">How loudly the run logs.</param>
    /// <param name="logger">The log.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The last attempt's result, whether the title is in place, and whether it was closed.</returns>
    internal static async Task<(T Ergebnis, bool Gelungen, bool IsFinished)> FahreAsync<T>(
        string source,
        string titleId,
        Func<Task<T>> currentAttempt,
        Func<T, bool> gelungen,
        Func<T, string?> reason,
        Func<T, bool>? alreadyOccupied,
        Func<T, bool>? stoerung,
        Action betweenAttempts,
        bool dryRun,
        Jellyfin.Plugin.SubScribe.Configuration.LogLevelMode logMode,
        ILogger logger,
        CancellationToken ct)
    {
        T result = default!;
        string? lastReason = null;
        bool lastFault = false;

        // ST-46: if the lock has expired and the probe is running, then exactly ONE attempt. Otherwise a
        // probe would drive the full ladder again, and the title would be closed after a week just as
        // before — only with more effort.
        int attempts = dryRun
            ? 1
            : Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.IsProbe(source, titleId)
                ? 1
                : Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.ClosingAttempt;

        // TM-21: the shelf must not close a title. If not a single attempt during the run was actually
        // asked — every answer came from the shelf — then that is no judgement about the
        // title, but stale information. Then it is counted, but not closed.
        long fromPreviousShelf = Api.ApiSearchCache.ServedFromShelf;
        long requestsBefore = Api.ApiSearchCache.NetworkRequests;

        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            if (attempt > 1)
            {
                int pause = PauseDurationsMs[Math.Min(attempt - 2, PauseDurationsMs.Length - 1)];
                LogUtil.PerItem(logMode, logger,
                    "[Sub Scribe] {Source} title {Title}: attempt {Zug}/{Zuege} failed ({Reason}) — waiting {Pause} ms (TM-18)",
                    source, titleId, attempt - 1, attempts, lastReason ?? "?", pause);
                await Task.Delay(pause, ct).ConfigureAwait(false);
                betweenAttempts();
            }

            result = await currentAttempt().ConfigureAwait(false);

            // TM-18: a proof without resolution ("exists, identifier not readable") is NO failure
            // of the ladder — the pair is closed via TM-18, the title stays open.
            if (gelungen(result) || (alreadyOccupied?.Invoke(result) ?? false))
            {
                Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.Clear(source, titleId);
                return (result, true, false);
            }

            lastReason = reason(result) ?? "?";

            // ST-35: a client timeout is no attempt that failed — the source is out for the rest of
            // this run. No second pass, no note on the title, nothing closed: a disturbance must not
            // burn a rung of the ladder (same rule as TM-18, measured 25.12.2026 — a transport error
            // had closed "tt32375763" until 28.12.).
            if (string.Equals(lastReason, "timeout", StringComparison.Ordinal))
            {
                LogUtil.PerItem(logMode, logger,
                    "[Sub Scribe] {Source} title {Title}: no answer (client timeout) — no verdict, nothing closed, the source is out for this run (ST-35)",
                    source, titleId);
                return (result, false, false);
            }

            lastFault = stoerung?.Invoke(result) ?? false;
            if (!lastFault)
            {
                // TM-18: a disturbance does not count as a failure — it is no judgement.
                Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.Note(source, titleId, lastReason);
            }
        }

        bool onlyFromShelf = !dryRun
            && Api.ApiSearchCache.ServedFromShelf > fromPreviousShelf
            && Api.ApiSearchCache.NetworkRequests == requestsBefore;
        if (onlyFromShelf)
        {
            LogUtil.PerItem(logMode, logger,
                "[Sub Scribe] {Source} title {Title}: every attempt was answered from the shelf, not by TMDb — counted, not closed (TM-21)",
                source, titleId);
        }

        if (!dryRun && !lastFault && !onlyFromShelf)
        {
            Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.Close(source, titleId, lastReason ?? "?");
            // ST-46/TM-18 addendum (operator 29.11.2026: "we can no longer close on pause"):
            // the lock is a pause. The line therefore names the date on which the title comes back
            // of its own accord, instead of claiming "for good" (that was the state before ST-46).
            DateTime awayAgain = Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.ReopenAt(
                DateTime.UtcNow,
                Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.KeyOf(source, titleId));
            LogUtil.Normal(logger,
                "[Sub Scribe] {Source} title {Title}: {Zuege} attempts failed ({Reason}) — every pair of this title is paused until {Until:yyyy-MM-dd HH:mm}, then one probe (TM-18, ST-46)",
                source, titleId, attempts, lastReason ?? "?", awayAgain);
            return (result, false, true);
        }

        if (lastFault)
        {
            LogUtil.PerItem(logMode, logger,
                "[Sub Scribe] {Source} title {Title}: {Zuege} attempts without a verdict ({Reason}) — nothing closed, the next run asks again (TM-18)",
                source, titleId, attempts, lastReason ?? "?");
        }

        return (result, false, false);
    }
}
