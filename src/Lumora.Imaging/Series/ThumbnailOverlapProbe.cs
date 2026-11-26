using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Worker;
using Lumora.Services.Background;

namespace Lumora.Imaging.Series;

/// <summary>
/// Bildprüfung der Serien-Erkennung (ADR-0078 Punkt 4, Stufe C, <c>ThumbnailOverlapProbe</c>): ORB-Abgleich benachbarter
/// Vorschaubilder im Hilfsprozess (OpenCV lebt nur dort). Ein Hilfsprozess je Durchgang, mit wenigen Threads und niedriger
/// Priorität; <see cref="ReleaseAsync"/> beendet ihn am Ende des Durchgangs. Fehlt der Hilfsprozess oder scheitert er, liefert die
/// Prüfung nichts (die Erkennung arbeitet dann ohne Stufe C weiter).
/// </summary>
public interface IThumbnailOverlapProbe
{
    /// <summary>Ist die Bildprüfung grundsätzlich möglich (Programmdatei vorhanden)?</summary>
    bool IsAvailable { get; }

    /// <summary>Misst die Paare (Vorschaubild-Pfade); null je Paar, wenn die Prüfung nicht lief.</summary>
    Task<IReadOnlyList<OverlapMeasurement?>> MeasureAsync(IReadOnlyList<OverlapPair> pairs, CancellationToken ct);

    /// <summary>Hilfsprozess beenden (Ende des Durchgangs).</summary>
    Task ReleaseAsync();
}

/// <inheritdoc />
public sealed class WorkerThumbnailOverlapProbe(IImagingWorkerHost host, ILogger<WorkerThumbnailOverlapProbe>? logger = null) : IThumbnailOverlapProbe, IAsyncDisposable, IDisposable
{
    /// <summary>Rechen-Threads des Hilfsprozesses (leichte Arbeit, Hintergrund).</summary>
    public static int Threads => Math.Min(2, BackgroundCpu.MaxThreads);

    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private ImagingWorkerProcess? _worker;
    private int _failures;

    public bool IsAvailable => host.IsInstalled && Volatile.Read(ref _failures) < 3;

    public async Task<IReadOnlyList<OverlapMeasurement?>> MeasureAsync(IReadOnlyList<OverlapPair> pairs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pairs);
        var none = pairs.Select(_ => (OverlapMeasurement?)null).ToList();
        if (pairs.Count == 0 || !IsAvailable)
        {
            return none;
        }

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_worker is null || _worker.HasExited)
            {
                if (_worker is not null)
                {
                    await _worker.DisposeAsync().ConfigureAwait(false);
                }

                _worker = await host.StartAsync(Threads, ct).ConfigureAwait(false);
            }

            var result = await _worker.RunAsync<OverlapResult>(id => new OverlapRequest { Id = id, Pairs = pairs }, null, ct).ConfigureAwait(false);
            return result.Pairs.Count == pairs.Count ? result.Pairs.Select(p => (OverlapMeasurement?)p).ToList() : none;
        }
        catch (ImagingWorkerException ex)
        {
            Interlocked.Increment(ref _failures);
            _logger.LogInformation("Serien: Bildprüfung nicht möglich ({Failure})", ex.Failure);
            await DisposeWorkerAsync().ConfigureAwait(false);
            return none;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task ReleaseAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisposeWorkerAsync().ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task DisposeWorkerAsync()
    {
        var worker = _worker;
        _worker = null;
        if (worker is not null)
        {
            await worker.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await DisposeWorkerAsync().ConfigureAwait(false);

    /// <summary>Synchron für den DI-Container (Ende der Katalog-Sitzung): Hilfsprozess beenden, höchstens 10 s.</summary>
    public void Dispose()
    {
        if (!DisposeWorkerAsync().Wait(TimeSpan.FromSeconds(10)))
        {
            _logger.LogWarning("Serien: Hilfsprozess der Bildprüfung hat sich nicht rechtzeitig beendet");
        }
    }
}
