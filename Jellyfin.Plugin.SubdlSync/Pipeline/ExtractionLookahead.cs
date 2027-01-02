using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// UP-03: keeps up to three files extracted and ready while the current one is still being sent.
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
/// The pump calls the shared extraction engine (<see cref="FfmpegTools.ExtractFileTextsAsync"/>), which
/// reads the store first and, on a miss, extracts EVERY text track of the file in one ffmpeg pass.
/// Positions are no longer passed in: the engine already returns every text position, so the
/// lookahead only needs the next file path and its item id.
/// </para>
/// <para>
/// What does NOT happen because of this: no second connection, no second source, no premature verdict,
/// no premature row in the store, no change of order. Extraction reads a file
/// and writes text files into a temporary directory; everything that counts or writes stays
/// in the run where it belongs. A discarded lookahead is therefore without consequence. Cancelling the run really
/// ends the ffmpeg process (UP-03 in <see cref="FfmpegTools"/>).
/// </para>
/// </summary>
public sealed class ExtractionLookahead : IDisposable
{
    /// <summary>How many files are kept ready in advance at most.</summary>
    private const int MaxCandidates = 3;

    private readonly object _lock = new();

    /// <summary>Finished or running extractions, per file.</summary>
    private readonly Dictionary<string, Task<(Dictionary<int, string?> Texts, int ExitCode)>> _runs =
        new(StringComparer.Ordinal);

    /// <summary>The registered candidates in order.</summary>
    private readonly List<string> _plan = new();

    /// <summary>The item id for each prepared file, for the shared store key.</summary>
    private readonly Dictionary<string, string> _itemIds = new(StringComparer.Ordinal);

    private Task? _pumpe;
    private CancellationTokenSource? _cts;

    /// <summary>
    /// Registers the upcoming candidates (at most <see cref="MaxCandidates"/>, in order) and
    /// starts the pump if it is not already running. The call returns immediately.
    /// </summary>
    /// <param name="candidates">File path and item id, next one first.</param>
    /// <param name="trackCache">Shared extraction store.</param>
    /// <param name="ffmpegPath">The ffmpeg binary.</param>
    /// <param name="logger">Log.</param>
    /// <param name="config">Configuration (read only).</param>
    /// <param name="ct">Cancellation of the run.</param>
    public void Plan(
        IEnumerable<(string Path, string ItemId)> candidates,
        Api.ArchiveDiskCache? trackCache,
        string ffmpegPath,
        ILogger logger,
        PluginConfiguration config,
        CancellationToken ct)
    {
        var fresh = candidates
            .Where(k => !string.IsNullOrWhiteSpace(k.Path) && !string.IsNullOrWhiteSpace(k.ItemId))
            .Take(MaxCandidates)
            .ToList();

        lock (_lock)
        {
            _plan.Clear();
            foreach (var (path, itemId) in fresh)
            {
                _plan.Add(path);
                _itemIds[path] = itemId;
            }

            // Anything no longer in the plan dropped out on the way (skipped): discard a finished
            // result so that neither memory nor a dead run is left behind.
            foreach (string previous in _runs.Keys.Where(p => !_plan.Contains(p)).ToList())
            {
                if (_runs[previous].IsCompleted)
                {
                    _runs.Remove(previous);
                    _itemIds.Remove(previous);
                }
            }

            foreach (string previous in _itemIds.Keys.Where(p => !_plan.Contains(p) && !_runs.ContainsKey(p)).ToList())
            {
                _itemIds.Remove(previous);
            }

            if (_pumpe == null && _plan.Count > 0 && !ct.IsCancellationRequested)
            {
                _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _pumpe = Task.Run(() => PumpAsync(trackCache, ffmpegPath, logger, config, _cts.Token), CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Takes the pre-computed result when this file was prepared — otherwise extraction happens
    /// normally through the shared engine.
    /// </summary>
    /// <param name="mediaPath">The file that is up now.</param>
    /// <param name="itemId">The media item id for the store key.</param>
    /// <param name="trackCache">Shared extraction store.</param>
    /// <param name="ffmpegPath">The ffmpeg binary.</param>
    /// <param name="logger">Log.</param>
    /// <param name="config">Configuration (read only).</param>
    /// <param name="ct">Cancellation of the run.</param>
    /// <returns>Texts, exit code and whether the result came from the lookahead.</returns>
    public async Task<(Dictionary<int, string?> Texts, int ExitCode, bool FromLookahead)> TakeOrExtractAsync(
        string mediaPath,
        string itemId,
        Api.ArchiveDiskCache? trackCache,
        string ffmpegPath,
        ILogger logger,
        PluginConfiguration config,
        CancellationToken ct)
    {
        Task<(Dictionary<int, string?> Texts, int ExitCode)>? prepared = null;

        lock (_lock)
        {
            if (_runs.TryGetValue(mediaPath, out var run))
            {
                prepared = run;
                _runs.Remove(mediaPath);
                _plan.Remove(mediaPath);
                _itemIds.Remove(mediaPath);
            }
        }

        if (prepared != null)
        {
            try
            {
                var (texts, exit) = await prepared.ConfigureAwait(false);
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

        // UP-03: release the pump first, then extract ourselves — never two ffmpeg at once.
        Release();
        var frisch = await FfmpegTools.ExtractFileTextsAsync(
                mediaPath, itemId, trackCache, config, logger, ct)
            .ConfigureAwait(false);
        return (frisch.Texts, frisch.ExitCode, false);
    }

    /// <summary>
    /// UP-03: releases the pump before the run extracts itself — there should never be two ffmpeg
    /// at once. A plan still needed afterwards registers again and starts
    /// the pump again.
    /// </summary>
    public void Release()
    {
        Task? pump;
        CancellationTokenSource? cts;
        lock (_lock)
        {
            pump = _pumpe;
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

        if (pump != null)
        {
            try
            {
                pump.Wait(TimeSpan.FromSeconds(3));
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
        Task? pump;
        Task<(Dictionary<int, string?> Texts, int ExitCode)>[] pendingList;

        lock (_lock)
        {
            pump = _pumpe;
            pendingList = _runs.Values.ToArray();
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
            _runs.Clear();
            _itemIds.Clear();
        }

        if (pump != null)
        {
            try
            {
                // Wait briefly so the cancellation takes effect and ffmpeg has ended before the run ends.
                pump.Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // A discarded lookahead is not an error of the run.
            }
        }

        foreach (var run in pendingList)
        {
            try
            {
                run.Wait(TimeSpan.FromSeconds(2));
            }
            catch (Exception)
            {
                // Siehe oben.
            }
        }
    }

    /// <summary>
    /// UP-03: the pump — works through the plan in order, always one file at a time, and
    /// stops as soon as nothing is left open. It runs only while candidates are registered.
    /// </summary>
    /// <param name="trackCache">Shared extraction store.</param>
    /// <param name="ffmpegPath">The ffmpeg binary.</param>
    /// <param name="logger">Log.</param>
    /// <param name="config">Configuration (read only).</param>
    /// <param name="ct">Cancellation of the run.</param>
    /// <returns>A task that ends when the plan has been worked through.</returns>
    private async Task PumpAsync(Api.ArchiveDiskCache? trackCache, string ffmpegPath, ILogger logger, PluginConfiguration config, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            string? nextItem;
            string? itemId;

            lock (_lock)
            {
                nextItem = _plan.FirstOrDefault(p => !_runs.ContainsKey(p));
                if (nextItem == null)
                {
                    _pumpe = null;
                    return;
                }

                itemId = _itemIds.TryGetValue(nextItem, out string? id) ? id : null;
            }

            if (string.IsNullOrWhiteSpace(itemId))
            {
                lock (_lock)
                {
                    _plan.Remove(nextItem);
                    _itemIds.Remove(nextItem);
                }

                continue;
            }

            var run = FfmpegTools.ExtractFileTextsAsync(
                nextItem, itemId, trackCache, config, logger, ct);

            lock (_lock)
            {
                _runs[nextItem] = run;
            }

            try
            {
                await run.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Result or failure sits in the task; the receiver decides.
            }

            lock (_lock)
            {
                // Dropped out while extracting: do not keep the result.
                if (!_plan.Contains(nextItem))
                {
                    _runs.Remove(nextItem);
                }

                _itemIds.Remove(nextItem);
            }
        }

        lock (_lock)
        {
            _pumpe = null;
        }
    }
}
