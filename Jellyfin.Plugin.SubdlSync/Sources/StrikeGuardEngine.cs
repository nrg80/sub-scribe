using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// F-M1177 (operator order 26.12.2026: "die 3 strikes in 60 sekunden regelung"): a source that does not
/// answer three times within the strike window is put aside for the rest of the run.
/// F-M1197 (operator order 28.12.2026): the client timeout is 30 s and the window is two minutes —
/// with a 90 s timeout the three strikes could never fall inside a one-minute window, so a dead
/// source was asked again for every item (measured: 91 s per episode).
/// F-M1207 (operator order 28.12.2026): the strike window is 500× the API pace, because the 5/25/125
/// retry ladder (62.5 s at the third retry) does not fit into a fixed 120 s window. With the default
/// 0.5 s pace the window is 250 s.
/// F-M1208 (operator order 28.12.2026, verbatim: "Ok. 1000xtakt"): the strike window is 1000× the
/// API pace. With the default 0.5 s pace the window is 500 s; three strikes span about 405 s because
/// each fault is spread by two attempts plus the retry ladder.
/// F-M1211: a timeout is one fault immediately; a 429 still walks its ladder first.
/// F-M1212: a thrown network failure (timeout, socket error, HttpRequestException — anything
/// <see cref="TransientRetryHandler.IsTransient"/> classifies as transient) counts as a strike just
/// like a returned Transient fault. Caller cancellation is rethrown and is not a strike.
/// <para>
/// Measured on production 26.12.2026: one tvsubtitles lookup for a single title hung for 90 s and was
/// asked again twice (~30 s more) — 2 of the run's 17 minutes went to one source that was not going
/// to answer. The rule counts only a fault of the kind <see cref="SourceFault.Transient"/>, i.e. "no
/// answer" — a refusal with a reason (auth, rate limit) has its own handling and is not a strike.
/// </para>
/// <para>
/// The window is derived from the API pace and the counter lives as long as the run: the registry is
/// built per run, so a new run starts with a clean slate. Nothing is stored — the next run asks again.
/// </para>
/// </summary>
public sealed class StrikeGuardEngine : ISourceEngine
{
    /// <summary>How many faults within the window put the source aside.</summary>
    public const int Strikes = 3;

    /// <summary>The length of the window.</summary>
    public static TimeSpan Window => ExternalApiPacer.StrikeWindow;

    private readonly ISourceEngine _inner;
    private readonly ILogger? _logger;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Queue<DateTimeOffset> _faults = new();
    private readonly object _gate = new();

    /// <summary>Initializes a new instance of the <see cref="StrikeGuardEngine"/> class.</summary>
    /// <param name="inner">The engine that does the work.</param>
    /// <param name="logger">For the line that says the source is put aside.</param>
    /// <param name="clock">The clock, replaceable for the checks.</param>
    public StrikeGuardEngine(ISourceEngine inner, ILogger? logger = null, Func<DateTimeOffset>? clock = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _logger = logger;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <inheritdoc />
    public SourceCapabilities Capabilities => _inner.Capabilities;

    /// <inheritdoc />
    public IReadOnlyList<SourceField> Fields => _inner.Fields;

    /// <summary>Gets the engine this guard holds — the step <c>Engine&lt;T&gt;()</c> looks through.</summary>
    public ISourceEngine Inner => _inner;

    /// <summary>Gets a value indicating whether the source stands aside for the rest of the run.</summary>
    public bool SetAside { get; private set; }

    /// <inheritdoc />
    public async Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        SourceFetchAnswer antwort;
        try
        {
            antwort = await _inner.FetchAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // F-M1212: an explicit caller stop is not a verdict about the source and not a strike.
            throw;
        }
        catch (Exception ex) when (TransientRetryHandler.IsTransient(ex, ct.IsCancellationRequested))
        {
            // F-M1212: a thrown transient network failure counts exactly like a returned Transient fault.
            antwort = SourceFetchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
        }

        if (antwort.Fault is { Kind: SourceFault.Transient })
        {
            Note();
        }

        return antwort;
    }

    /// <inheritdoc />
    public Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
        => _inner.SendAsync(request, ct);

    /// <inheritdoc />
    public Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
        => _inner.ReportAsync(request, ct);

    /// <inheritdoc />
    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        if (SetAside)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.Transient(
                "the source stands aside for the rest of this run (three faults within the strike window, F-M1177)"));
        }

        SourceSearchAnswer antwort;
        try
        {
            antwort = await _inner.SearchAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // F-M1212: an explicit caller stop is not a verdict about the source and not a strike.
            throw;
        }
        catch (Exception ex) when (TransientRetryHandler.IsTransient(ex, ct.IsCancellationRequested))
        {
            // F-M1212: a thrown transient network failure counts exactly like a returned Transient fault,
            // so the existing strike path (log line, SetAside, hour-fire in the download path) takes over.
            antwort = SourceSearchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
        }

        if (antwort.Fault is { Kind: SourceFault.Transient })
        {
            Note();
        }

        return antwort;
    }

    private void Note()
    {
        bool abgelegt;
        lock (_gate)
        {
            if (SetAside)
            {
                return;
            }

            DateTimeOffset jetzt = _clock();
            _faults.Enqueue(jetzt);
            while (_faults.Count > 0 && jetzt - _faults.Peek() > Window)
            {
                _faults.Dequeue();
            }

            abgelegt = _faults.Count >= Strikes;
            if (abgelegt)
            {
                SetAside = true;
            }
        }

        if (abgelegt)
        {
            _logger?.LogWarning(
                "[Sub Scribe] source \"{Key}\" stands aside for the rest of this run — {Strikes} faults within {Seconds} s (F-M1177).",
                _inner.Capabilities.Key, Strikes, (int)Window.TotalSeconds);
        }
    }
}
