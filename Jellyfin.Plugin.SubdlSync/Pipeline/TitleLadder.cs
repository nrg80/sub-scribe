using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// F-M608 (operator requirement 19.11.2026: "after the fourth failure the title is closed";
/// shortened to two attempts on 29.11.2026):
/// the retry ladder around the title question. It is the ONE place that counts and closes — whoever
/// uses it only decides WHAT an attempt is.
/// <para>
/// It lives here and not in the flow, because two places need it: the single submission (there the
/// attempt is the send job for one episode) and the season container (there the attempt is the same
/// job, only with the finished zip — it only goes out once the title is in place, F-M643/F-M734).
/// </para>
/// <para>
/// It only counts judgements: a disturbance (no judgement, e.g. 429 or 5xx) does NOT count as a failure and
/// closes nothing (F-M610); a proof without a readable identifier is likewise no failure, but
/// closes the PAIR (F-M603).
/// </para>
/// </summary>
internal static class TitleLadder
{
    /// <summary>The pauses between the attempts; the last value applies to every further attempt.</summary>
    internal static readonly int[] PausenMs = { 2000, 4000, 8000 };

    /// <summary>
    /// F-M608: drives the ladder and reports what happened.
    /// </summary>
    /// <typeparam name="T">What an attempt returns (the job's response).</typeparam>
    /// <param name="quelle">The source key — it is part of the lock key.</param>
    /// <param name="titelId">The identifier of the title in question.</param>
    /// <param name="versuch">One attempt: the send job with the title question.</param>
    /// <param name="gelungen">Is the title in place? Then the ladder is done.</param>
    /// <param name="grund">The attempt's plain text for log and lock.</param>
    /// <param name="schonBelegt">F-M603/F-M610: proven, but without a readable identifier — no failure.</param>
    /// <param name="stoerung">F-M610: no judgement — no failure, closes nothing.</param>
    /// <param name="zwischenZug">What to do before every further attempt (e.g. clear a run cache).</param>
    /// <param name="trockenlauf">A dry run drives exactly one attempt and closes nothing.</param>
    /// <param name="logMode">How loudly the run logs.</param>
    /// <param name="logger">The log.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The last attempt's result, whether the title is in place, and whether it was closed.</returns>
    internal static async Task<(T Ergebnis, bool Gelungen, bool Geschlossen)> FahreAsync<T>(
        string quelle,
        string titelId,
        Func<Task<T>> versuch,
        Func<T, bool> gelungen,
        Func<T, string?> grund,
        Func<T, bool>? schonBelegt,
        Func<T, bool>? stoerung,
        Action zwischenZug,
        bool trockenlauf,
        Jellyfin.Plugin.SubScribe.Configuration.LogLevelMode logMode,
        ILogger logger,
        CancellationToken ct)
    {
        T ergebnis = default!;
        string? letzterGrund = null;
        bool letzteStoerung = false;

        // F-M771: if the lock has expired and the probe is running, then exactly ONE attempt. Otherwise a
        // probe would drive the full ladder again, and the title would be closed after a week just as
        // before — only with more effort.
        int zuege = trockenlauf
            ? 1
            : Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.IsProbe(quelle, titelId)
                ? 1
                : Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.ClosingAttempt;

        // F-M777: the shelf must not close a title. If not a single attempt during the run was actually
        // asked — every answer came from the shelf — then that is no judgement about the
        // title, but stale information. Then it is counted, but not closed.
        long ausDerAblageVorher = Api.ApiSearchCache.ServedFromShelf;
        long anfragenVorher = Api.ApiSearchCache.NetworkRequests;

        for (int zug = 1; zug <= zuege; zug++)
        {
            if (zug > 1)
            {
                int pause = PausenMs[Math.Min(zug - 2, PausenMs.Length - 1)];
                LogUtil.PerItem(logMode, logger,
                    "[Sub Scribe] {Source} title {Title}: attempt {Zug}/{Zuege} failed ({Reason}) — waiting {Pause} ms (F-M608)",
                    quelle, titelId, zug - 1, zuege, letzterGrund ?? "?", pause);
                await Task.Delay(pause, ct).ConfigureAwait(false);
                zwischenZug();
            }

            ergebnis = await versuch().ConfigureAwait(false);

            // F-M610: a proof without resolution ("exists, identifier not readable") is NO failure
            // of the ladder — the pair is closed via F-M603, the title stays open.
            if (gelungen(ergebnis) || (schonBelegt?.Invoke(ergebnis) ?? false))
            {
                Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.Clear(quelle, titelId);
                return (ergebnis, true, false);
            }

            letzterGrund = grund(ergebnis) ?? "?";

            // F-M1170: a client timeout is no attempt that failed — the source is out for the rest of
            // this run. No second pass, no note on the title, nothing closed: a disturbance must not
            // burn a rung of the ladder (same rule as F-M610, measured 25.12.2026 — a transport error
            // had closed "tt32375763" until 28.12.).
            if (string.Equals(letzterGrund, "timeout", StringComparison.Ordinal))
            {
                LogUtil.PerItem(logMode, logger,
                    "[Sub Scribe] {Source} title {Title}: no answer (client timeout) — no verdict, nothing closed, the source is out for this run (F-M1170)",
                    quelle, titelId);
                return (ergebnis, false, false);
            }

            letzteStoerung = stoerung?.Invoke(ergebnis) ?? false;
            if (!letzteStoerung)
            {
                // F-M610: a disturbance does not count as a failure — it is no judgement.
                Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.Note(quelle, titelId, letzterGrund);
            }
        }

        bool nurAusDerAblage = !trockenlauf
            && Api.ApiSearchCache.ServedFromShelf > ausDerAblageVorher
            && Api.ApiSearchCache.NetworkRequests == anfragenVorher;
        if (nurAusDerAblage)
        {
            LogUtil.PerItem(logMode, logger,
                "[Sub Scribe] {Source} title {Title}: every attempt was answered from the shelf, not by TMDb — counted, not closed (F-M777)",
                quelle, titelId);
        }

        if (!trockenlauf && !letzteStoerung && !nurAusDerAblage)
        {
            Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.Close(quelle, titelId, letzterGrund ?? "?");
            // F-M771/F-M610 addendum (operator 29.11.2026: "we can no longer close on pause"):
            // the lock is a pause. The line therefore names the date on which the title comes back
            // of its own accord, instead of claiming "for good" (that was the state before F-M771).
            DateTime wiederAb = Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.ReopenAt(
                DateTime.UtcNow,
                Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.KeyOf(quelle, titelId));
            LogUtil.Normal(logger,
                "[Sub Scribe] {Source} title {Title}: {Zuege} attempts failed ({Reason}) — every pair of this title is paused until {Until:yyyy-MM-dd HH:mm}, then one probe (F-M608, F-M771)",
                quelle, titelId, zuege, letzterGrund ?? "?", wiederAb);
            return (ergebnis, false, true);
        }

        if (letzteStoerung)
        {
            LogUtil.PerItem(logMode, logger,
                "[Sub Scribe] {Source} title {Title}: {Zuege} attempts without a verdict ({Reason}) — nothing closed, the next run asks again (F-M610)",
                quelle, titelId, zuege, letzterGrund ?? "?");
        }

        return (ergebnis, false, false);
    }
}
