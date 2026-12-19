using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// F-M596: keeps up to three files extracted and ready while the current one is still being sent.
/// <para>
/// Operator instruction 18.11.2026 ("That would be sophisticated, though. Can we handle that reliably?" —
/// "Yes"), tightened after the first measurement ("Absolutely"). Measurement 1 (26 tracks, setting 500/h):
/// spacing median 10.0 s = 7.6 s preparation, 0.2 s wait, 2.3 s transfer — and the lookahead was
/// used in only **2 of 26** tracks. Reason: the chain breaks on skipped files. The lookahead
/// targeted the next file, which the head exit then skipped, and the next one that actually
/// ran started cold at ~8 s.
/// </para>
/// <para>
/// So now a small pump: the run registers up to THREE upcoming candidates
/// (<see cref="Plan"/>), the pump extracts them one after another — only ever one file at a time,
/// never two ffmpeg processes — and stores the result. If a file drops out on the way (skipped),
/// its result disappears again with the next plan. Memory use is the text of at most
/// three files (a few MB per file).
/// </para>
/// <para>
/// What does NOT happen because of this: no second connection, no second source, no premature verdict,
/// no premature row in the store, no change of order. Extraction reads a file
/// and writes text files into a temporary directory; everything that counts or writes stays
/// in the run where it belongs. A discarded lookahead is therefore without consequence. Cancelling the run really
/// ends the ffmpeg process (F-M596 in <see cref="FfmpegTools"/>).
/// </para>
/// </summary>
public sealed class ExtractionLookahead : IDisposable
{
    /// <summary>How many files are kept ready in advance at most.</summary>
    private const int MaxKandidaten = 3;

    private readonly object _lock = new();

    /// <summary>Finished or running extractions, per file.</summary>
    private readonly Dictionary<string, Task<(Dictionary<int, string?> Texts, int ExitCode)>> _laeufe =
        new(StringComparer.Ordinal);

    /// <summary>The registered candidates in order.</summary>
    private readonly List<string> _plan = new();

    /// <summary>The positions prepared for a file.</summary>
    private readonly Dictionary<string, List<int>> _positionen = new(StringComparer.Ordinal);

    private Task? _pumpe;
    private CancellationTokenSource? _cts;

    /// <summary>
    /// Registers the upcoming candidates (at most <see cref="MaxKandidaten"/>, in order) and
    /// starts the pump if it is not already running. The call returns immediately.
    /// </summary>
    /// <param name="kandidaten">File and positions, next one first.</param>
    /// <param name="ffmpegPath">The ffmpeg binary.</param>
    /// <param name="logger">Log.</param>
    /// <param name="config">Configuration (read only).</param>
    /// <param name="ct">Cancellation of the run.</param>
    public void Plan(
        IEnumerable<(string Path, List<int> Positions)> kandidaten,
        string ffmpegPath,
        ILogger logger,
        PluginConfiguration config,
        CancellationToken ct)
    {
        var neu = kandidaten
            .Where(k => !string.IsNullOrWhiteSpace(k.Path) && k.Positions.Count > 0)
            .Take(MaxKandidaten)
            .ToList();

        lock (_lock)
        {
            _plan.Clear();
            foreach (var (pfad, positionen) in neu)
            {
                _plan.Add(pfad);
                _positionen[pfad] = positionen;
            }

            // Anything no longer in the plan dropped out on the way (skipped): discard a finished
            // result so that neither memory nor a dead run is left behind.
            foreach (string alt in _laeufe.Keys.Where(p => !_plan.Contains(p)).ToList())
            {
                if (_laeufe[alt].IsCompleted)
                {
                    _laeufe.Remove(alt);
                    _positionen.Remove(alt);
                }
            }

            foreach (string alt in _positionen.Keys.Where(p => !_plan.Contains(p) && !_laeufe.ContainsKey(p)).ToList())
            {
                _positionen.Remove(alt);
            }

            if (_pumpe == null && _plan.Count > 0 && !ct.IsCancellationRequested)
            {
                _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _pumpe = Task.Run(() => PumpeAsync(ffmpegPath, logger, config, _cts.Token), CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Takes the pre-computed result when this file was prepared and ALL requested
    /// positions are covered — otherwise extraction happens normally. Half an answer would be worse than
    /// a fresh question.
    /// </summary>
    /// <param name="mediaPath">The file that is up now.</param>
    /// <param name="positions">The positions needed now.</param>
    /// <param name="ffmpegPath">The ffmpeg binary.</param>
    /// <param name="logger">Log.</param>
    /// <param name="config">Configuration (read only).</param>
    /// <param name="ct">Cancellation of the run.</param>
    /// <returns>Texts, exit code and whether the result came from the lookahead.</returns>
    public async Task<(Dictionary<int, string?> Texts, int ExitCode, bool FromLookahead)> TakeOrExtractAsync(
        string mediaPath,
        IReadOnlyList<int> positions,
        string ffmpegPath,
        ILogger logger,
        PluginConfiguration config,
        CancellationToken ct)
    {
        Task<(Dictionary<int, string?> Texts, int ExitCode)>? vorbereitet = null;

        lock (_lock)
        {
            if (_laeufe.TryGetValue(mediaPath, out var lauf)
                && _positionen.TryGetValue(mediaPath, out var vorbereitetPositionen)
                && positions.All(p => vorbereitetPositionen.Contains(p)))
            {
                vorbereitet = lauf;
                _laeufe.Remove(mediaPath);
                _plan.Remove(mediaPath);
                _positionen.Remove(mediaPath);
            }
        }

        if (vorbereitet != null)
        {
            try
            {
                var (texts, exit) = await vorbereitet.ConfigureAwait(false);
                return (texts, exit, true);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The lookahead was stopped (plan replaced) — then fresh.
            }
            catch (Exception ex)
            {
                // A failed lookahead is no verdict: try fresh.
                logger.LogDebug("[Sub Scribe] look-ahead extraction failed for {File}: {Msg}", mediaPath, ex.Message);
            }
        }

        // F-M613: release the pump first, then extract ourselves — never two ffmpeg at once.
        Freigeben();
        var frisch = await FfmpegTools.ExtractAllAsync(ffmpegPath, mediaPath, positions, logger, config, ct)
            .ConfigureAwait(false);
        return (frisch.Texts, frisch.ExitCode, false);
    }

    /// <summary>
    /// F-M613: releases the pump before the run extracts itself — there should never be two ffmpeg
    /// at once. A plan still needed afterwards registers again and starts
    /// the pump again.
    /// </summary>
    public void Freigeben()
    {
        Task? pumpe;
        CancellationTokenSource? cts;
        lock (_lock)
        {
            pumpe = _pumpe;
            cts = _cts;
            _pumpe = null;
            _cts = null;
        }

        try
        {
            cts?.Cancel();
            cts?.Dispose();
        }
        catch (Exception)
        {
            // An already disposed source is not an error of the run.
        }

        if (pumpe != null)
        {
            try
            {
                pumpe.Wait(TimeSpan.FromSeconds(3));
            }
            catch (Exception)
            {
                // A discarded lookahead is not an error of the run.
            }
        }
    }

    /// <summary>Stops the pump and the running ffmpeg process.</summary>
    public void Dispose()
    {
        Task? pumpe;
        Task<(Dictionary<int, string?> Texts, int ExitCode)>[] offen;

        lock (_lock)
        {
            pumpe = _pumpe;
            offen = _laeufe.Values.ToArray();
            try
            {
                _cts?.Cancel();
                _cts?.Dispose();
            }
            catch (Exception)
            {
                // Cancel/Dispose on an already disposed source is not an error of the run.
            }

            _cts = null;
            _pumpe = null;
            _plan.Clear();
            _laeufe.Clear();
            _positionen.Clear();
        }

        if (pumpe != null)
        {
            try
            {
                // Wait briefly so the cancellation takes effect and ffmpeg has ended before the run ends.
                pumpe.Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // A discarded lookahead is not an error of the run.
            }
        }

        foreach (var lauf in offen)
        {
            try
            {
                lauf.Wait(TimeSpan.FromSeconds(2));
            }
            catch (Exception)
            {
                // Siehe oben.
            }
        }
    }

    /// <summary>
    /// F-M596: the pump — works through the plan in order, always one file at a time, and
    /// stops as soon as nothing is left open. It runs only while candidates are registered.
    /// </summary>
    /// <param name="ffmpegPath">The ffmpeg binary.</param>
    /// <param name="logger">Log.</param>
    /// <param name="config">Configuration (read only).</param>
    /// <param name="ct">Cancellation of the run.</param>
    /// <returns>A task that ends when the plan has been worked through.</returns>
    private async Task PumpeAsync(string ffmpegPath, ILogger logger, PluginConfiguration config, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            string? naechste;
            List<int>? positionen;

            lock (_lock)
            {
                naechste = _plan.FirstOrDefault(p => !_laeufe.ContainsKey(p));
                if (naechste == null)
                {
                    _pumpe = null;
                    return;
                }

                positionen = _positionen.TryGetValue(naechste, out var vorhanden)
                    ? vorhanden
                    : new List<int>();
            }

            if (positionen.Count == 0)
            {
                lock (_lock)
                {
                    _plan.Remove(naechste);
                }

                continue;
            }

            var lauf = FfmpegTools.ExtractAllAsync(ffmpegPath, naechste, positionen, logger, config, ct);

            lock (_lock)
            {
                _laeufe[naechste] = lauf;
            }

            try
            {
                await lauf.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Result or failure sits in the task; the receiver decides.
            }

            lock (_lock)
            {
                // Dropped out while extracting: do not keep the result.
                if (!_plan.Contains(naechste))
                {
                    _laeufe.Remove(naechste);
                    _positionen.Remove(naechste);
                }
            }
        }

        lock (_lock)
        {
            _pumpe = null;
        }
    }
}
