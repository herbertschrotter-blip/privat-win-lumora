using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Worker;
using Lumora.Services.Background;
using Lumora.Services.Database;
using Lumora.Services.Infrastructure;
using Lumora.Services.Messaging;
using Lumora.Services.Thumbnails;

namespace Lumora.Imaging.Series;

/// <summary>Zustand einer Probe-Vorschau der Serien-Leiste (Stufe 3).</summary>
public enum SeriesProbeState
{
    /// <summary>Noch nicht gerechnet (oder veraltet) — <see cref="ISeriesProbePreviewService.RequestAsync"/> rechnet sie.</summary>
    None = 0,

    /// <summary>Wird gerade gerechnet.</summary>
    Running = 1,

    /// <summary>Fertig: <see cref="SeriesProbe.ImagePath"/>.</summary>
    Ready = 2,

    /// <summary>Geht nicht (Grund in <see cref="SeriesProbe.Reason"/>).</summary>
    Failed = 3,
}

/// <summary>
/// Probe-Vorschau einer Serie (Mini-Panorama aus den Vorschaubildern des Katalogs, ≈ 1 MP): Zustand, Datei im Vorschaubild-Ordner des
/// Katalogs, Maße, Grund (Code und Satz), wie viele Vorschaubilder genutzt wurden.
/// </summary>
public sealed record SeriesProbe(int SeriesId, SeriesProbeState State, string? ImagePath = null, int Width = 0, int Height = 0, string? ReasonCode = null, string? Reason = null,
    int UsedThumbnails = 0, int TotalPhotos = 0);

/// <summary>
/// Probe-Vorschau für die Serien-Leiste (ADR-0078 Stufe 3, Mockup 28 Ansichten 2/3): ein Mini-Panorama aus den Vorschaubildern im Cache —
/// ohne eine Quelldatei zu öffnen (Platzhalter bleiben unberührt) —, im Hilfsprozess gerechnet, zwischengespeichert im Vorschaubild-Ordner
/// des Katalogs (versteckte Bibliothek: im Container), ungültig, sobald sich die Serie ändert (Signatur, Fotos, Aufnahmeart), aufgeräumt
/// mit der Serie. Gerechnet wird nur auf Abruf, eine zur Zeit, ohne Vorrang (zwei Threads, niedrige Priorität; wartet, solange der
/// Benutzer auf ein Rechnen wartet).
/// </summary>
public interface ISeriesProbePreviewService
{
    /// <summary>Zustand ohne zu rechnen (fertige Datei, die zur aktuellen Serie passt → Ready).</summary>
    Task<SeriesProbe> GetAsync(int seriesId, CancellationToken ct = default);

    /// <summary>Rechnet die Probe-Vorschau, wenn sie fehlt oder veraltet ist; liefert den Endzustand (Ready oder Failed).</summary>
    Task<SeriesProbe> RequestAsync(int seriesId, CancellationToken ct = default);

    /// <summary>Zustand geändert (rechnet / bereit / geht nicht) — von beliebigen Threads.</summary>
    event Action<SeriesProbe>? Changed;

    /// <summary>Dateien von Serien entfernen, die es nicht mehr gibt bzw. die veraltet sind; liefert die Zahl gelöschter Dateien.</summary>
    Task<int> CleanupAsync(CancellationToken ct = default);
}

/// <inheritdoc cref="ISeriesProbePreviewService" />
public sealed class SeriesProbePreviewService : ISeriesProbePreviewService, IDisposable
{
    /// <summary>Höchstens so viele Pixel hat die Probe-Vorschau.</summary>
    public const long MaxPixels = 1_200_000;

    /// <summary>Mindestanteil der Fotos mit Vorschaubild im Cache.</summary>
    public const double MinThumbnailShare = 2.0 / 3.0;

    private readonly ILibraryContextFactory _factory;
    private readonly ICatalogStoragePaths _storage;
    private readonly IImagingWorkerHost _host;
    private readonly IMergeSettingsStore? _settings;
    private readonly IForegroundWork? _foreground;
    private readonly IMessenger _messenger;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly Lock _lock = new();
    private readonly Dictionary<int, SeriesProbe> _running = [];

    public SeriesProbePreviewService(ILibraryContextFactory factory, ICatalogStoragePaths storage, IImagingWorkerHost host, IMergeSettingsStore? settings = null,
        IForegroundWork? foreground = null, IMessenger? messenger = null, ILogger<SeriesProbePreviewService>? logger = null)
    {
        _factory = factory;
        _storage = storage;
        _host = host;
        _settings = settings;
        _foreground = foreground;
        _messenger = messenger ?? WeakReferenceMessenger.Default;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        // Serie entfernt bzw. geändert: alte Dateien weg (die neue rechnet der nächste Abruf)
        _messenger.Register<SeriesProbePreviewService, SeriesChangedMessage>(this, static (r, _) => r.StartCleanup());
    }

    public event Action<SeriesProbe>? Changed;

    /// <summary>Ordner der Probe-Vorschauen: im Vorschaubild-Ordner des Katalogs (ADR-0078 Punkt 13), je Bibliothek.</summary>
    internal string Root => Path.Combine(_storage is ICatalogContext c ? c.ThumbnailsRoot : Path.Combine(_storage.CacheRoot, "thumbs"), "_series");

    public async Task<SeriesProbe> GetAsync(int seriesId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_running.TryGetValue(seriesId, out var running))
            {
                return running;
            }
        }

        var info = await LoadAsync(seriesId, ct).ConfigureAwait(false);
        if (info is null)
        {
            return new SeriesProbe(seriesId, SeriesProbeState.Failed, ReasonCode: "gone", Reason: "Die Serie gibt es nicht mehr.");
        }

        var path = PathOf(info);
        return File.Exists(path) ? Ready(info, path) : new SeriesProbe(seriesId, SeriesProbeState.None, TotalPhotos: info.Items.Count);
    }

    public async Task<SeriesProbe> RequestAsync(int seriesId, CancellationToken ct = default)
    {
        var current = await GetAsync(seriesId, ct).ConfigureAwait(false);
        if (current.State == SeriesProbeState.Ready || current.ReasonCode == "gone")
        {
            return current;
        }

        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var info = await LoadAsync(seriesId, ct).ConfigureAwait(false);
            if (info is null)
            {
                return Report(new SeriesProbe(seriesId, SeriesProbeState.Failed, ReasonCode: "gone", Reason: "Die Serie gibt es nicht mehr."));
            }

            var path = PathOf(info);
            if (File.Exists(path))
            {
                return Report(Ready(info, path));
            }

            Report(new SeriesProbe(seriesId, SeriesProbeState.Running, TotalPhotos: info.Items.Count));
            await WaitForForegroundAsync(ct).ConfigureAwait(false);
            var result = await ComputeAsync(info, path, ct).ConfigureAwait(false);
            return Report(result);
        }
        catch (OperationCanceledException)
        {
            lock (_lock)
            {
                _running.Remove(seriesId);
            }

            Changed?.Invoke(new SeriesProbe(seriesId, SeriesProbeState.None));
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // nie in „Running“ hängen bleiben (Katalog, Ordner, Hilfsprozess)
            _logger.LogDebug(ex, "Serien: Probe-Vorschau für Serie {Id} fehlgeschlagen", seriesId);
            return Report(new SeriesProbe(seriesId, SeriesProbeState.Failed, ReasonCode: "error", Reason: "Die Probe-Vorschau ließ sich nicht berechnen."));
        }
        finally
        {
            _one.Release();
        }
    }

    private SeriesProbe Report(SeriesProbe probe)
    {
        lock (_lock)
        {
            if (probe.State == SeriesProbeState.Running)
            {
                _running[probe.SeriesId] = probe;
            }
            else
            {
                _running.Remove(probe.SeriesId);
            }
        }

        try
        {
            Changed?.Invoke(probe);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Serien: Zustand der Probe-Vorschau nicht zugestellt");
        }

        return probe;
    }

    private static SeriesProbe Ready(SeriesInfo info, string path)
    {
        var (w, h) = JpegSize(path);
        // der Schlüssel enthält, welche Fotos ein Vorschaubild haben — genau die hat die Berechnung genutzt
        return new SeriesProbe(info.Id, SeriesProbeState.Ready, path, w, h, UsedThumbnails: info.Items.Count(i => i.Thumbnail is not null), TotalPhotos: info.Items.Count);
    }

    /// <summary>Ohne Vorrang: warten, solange der Benutzer auf ein Rechnen wartet (Vorschau, Speichern, Lightbox …).</summary>
    private async Task WaitForForegroundAsync(CancellationToken ct)
    {
        if (_foreground is null)
        {
            return;
        }

        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (_foreground.Need != ForegroundNeed.None && DateTime.UtcNow < deadline)
        {
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    private async Task<SeriesProbe> ComputeAsync(SeriesInfo info, string path, CancellationToken ct)
    {
        if (!_host.IsInstalled)
        {
            return new SeriesProbe(info.Id, SeriesProbeState.Failed, ReasonCode: "no-worker", Reason: "Der Rechen-Prozess für „Zusammenfügen“ fehlt.", TotalPhotos: info.Items.Count);
        }

        // nur Vorschaubilder aus dem Cache — nie die Quelldateien (Platzhalter bleiben unberührt)
        var thumbs = info.Items.Where(i => i.Thumbnail is { } t && File.Exists(t)).ToList();
        if (thumbs.Count < MergeLimits.MinSources || thumbs.Count < Math.Ceiling(info.Items.Count * MinThumbnailShare))
        {
            return new SeriesProbe(info.Id, SeriesProbeState.Failed, ReasonCode: "thumbnails:" + thumbs.Count,
                Reason: $"Zu wenige Vorschaubilder im Cache ({thumbs.Count} von {info.Items.Count}) — sie entstehen beim Ansehen bzw. im Hintergrund.",
                UsedThumbnails: thumbs.Count, TotalPhotos: info.Items.Count);
        }

        var specs = thumbs.Select((t, i) => new SourceSpec
        {
            Path = t.Thumbnail!,
            Index = i,
            Focal35 = t.Focal35,
            GimbalYaw = t.GimbalYaw,
            GimbalPitch = t.GimbalPitch,
            GimbalRoll = t.GimbalRoll,
        }).ToList();
        var settings = _settings is null ? MergeSettings.Default : await _settings.LoadAsync(ct).ConfigureAwait(false);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // der Hilfsprozess schreibt nur in den Temp-Ordner des Katalogs; Lumora verschiebt das Ergebnis in den Vorschaubild-Ordner
        Directory.CreateDirectory(_storage.TempRoot);
        var temp = Path.Combine(_storage.TempRoot, $"series-probe-{info.Id}-{Guid.NewGuid():N}.jpg");
        try
        {
            await using var worker = await _host.StartAsync(Math.Min(2, BackgroundCpu.MaxThreads), ct).ConfigureAwait(false);
            var estimate = await worker.RunAsync<EstimateResult>(id => new EstimateRequest { Id = id, Sources = specs, DecodeEdge = 0, WorkMegapixels = 0.5 }, null, ct).ConfigureAwait(false);
            var composed = await worker.RunAsync<ComposeResult>(id => new ComposeRequest
            {
                Id = id,
                Settings = new ComposeSpec
                {
                    Projection = (WireProjection)(int)(info.Projection ?? PanoramaProjection.Auto),
                    SphereForm = (WireSphereForm)(int)settings.SphereForm,
                    Crop = WireCrop.Straight,
                    Deghost = false,
                    MaxOutputPixels = MaxPixels,
                    SeamMegapixels = 0.05,
                    ColorBoost = settings.ColorBoost,
                },
                OutputPath = temp,
                JpegQuality = 85,
            }, null, ct).ConfigureAwait(false);
            _ = estimate;
            File.Move(temp, path, overwrite: true);
            RemoveOther(info, path);
            _logger.LogDebug("Serien: Probe-Vorschau für Serie {Id} ({Count} Vorschaubilder, {Width} × {Height})", info.Id, thumbs.Count, composed.Width, composed.Height);
            return new SeriesProbe(info.Id, SeriesProbeState.Ready, path, composed.Width, composed.Height, UsedThumbnails: thumbs.Count, TotalPhotos: info.Items.Count);
        }
        catch (ImagingWorkerException ex)
        {
            var text = ex.Failure == ImagingFailure.Error ? MergeTexts.Error(ex.Code, null) : ex.Message;
            return new SeriesProbe(info.Id, SeriesProbeState.Failed, ReasonCode: "worker:" + (ex.Code?.ToString() ?? ex.Failure.ToString()), Reason: text,
                UsedThumbnails: thumbs.Count, TotalPhotos: info.Items.Count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SeriesProbe(info.Id, SeriesProbeState.Failed, ReasonCode: "io", Reason: "Die Probe-Vorschau ließ sich nicht speichern.", TotalPhotos: info.Items.Count);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    // ------------------------------------------------------------------ Serie und Datei

    private sealed record SeriesItem(int FileId, string? Thumbnail, double? Focal35, double? GimbalYaw, double? GimbalPitch, double? GimbalRoll);

    private sealed record SeriesInfo(int Id, int LibraryId, PanoramaProjection? Projection, string Key, List<SeriesItem> Items);

    private async Task<SeriesInfo?> LoadAsync(int seriesId, CancellationToken ct)
    {
        await using var ctx = _factory.Create();
        var series = await ctx.PhotoSeries.AsNoTracking().Where(s => s.Id == seriesId)
            .Select(s => new { s.Id, s.LibraryId, s.SuggestedProjection, s.Signature, s.ItemCount })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (series is null)
        {
            return null;
        }

        var items = await ctx.PhotoSeriesItems.AsNoTracking().Where(i => i.SeriesId == seriesId && i.Origin != SeriesItemOrigin.Excluded)
            .OrderBy(i => i.Position)
            .Select(i => new { i.FileId, i.Position })
            .ToListAsync(ct).ConfigureAwait(false);
        var ids = items.Select(i => i.FileId).ToList();
        var thumbs = await ctx.Thumbnails.AsNoTracking()
            .Where(t => ids.Contains(t.FileId) && t.Size == ThumbnailService.Size && t.Kind == ThumbnailKind.Still && t.Status == ThumbnailStatus.Generated)
            .Select(t => new { t.FileId, t.CachePath })
            .ToListAsync(ct).ConfigureAwait(false);
        var details = await ctx.FileCaptureDetails.AsNoTracking().Where(d => ids.Contains(d.FileId))
            .Select(d => new { d.FileId, d.FocalLength35, d.GimbalYaw, d.GimbalPitch, d.GimbalRoll })
            .ToListAsync(ct).ConfigureAwait(false);
        var thumbOf = thumbs.GroupBy(t => t.FileId).ToDictionary(g => g.Key, g => g.First().CachePath);
        var detailOf = details.ToDictionary(d => d.FileId);
        var list = items.Select(i =>
        {
            detailOf.TryGetValue(i.FileId, out var d);
            return new SeriesItem(i.FileId, thumbOf.GetValueOrDefault(i.FileId), d?.FocalLength35, d?.GimbalYaw, d?.GimbalPitch, d?.GimbalRoll);
        }).ToList();
        // Schlüssel: alles, was das Bild ändert — Signatur, Zahl, Fotos, Aufnahmeart, Änderungszeit, vorhandene Vorschaubilder
        // ohne ChangedAtUtc (Teil B): „gesehen“, „Keine Serie“ und „wieder“ ändern das Bild nicht — sonst rechnete jedes erste Öffnen doppelt
        var key = string.Join('|', series.Signature, series.ItemCount, series.SuggestedProjection,
            string.Join(',', list.Select(x => x.FileId + (x.Thumbnail is null ? "-" : "+"))));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
        return new SeriesInfo(series.Id, series.LibraryId, series.SuggestedProjection, hash, list);
    }

    private string PathOf(SeriesInfo info) => Path.Combine(Root, info.LibraryId.ToString(System.Globalization.CultureInfo.InvariantCulture), $"{info.Id}_{info.Key}.jpg");

    /// <summary>Ältere Fassungen derselben Serie entfernen.</summary>
    private void RemoveOther(SeriesInfo info, string keep)
    {
        var dir = Path.GetDirectoryName(keep)!;
        foreach (var file in Directory.EnumerateFiles(dir, $"{info.Id}_*.jpg"))
        {
            if (!string.Equals(file, keep, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(file);
            }
        }
    }

    public async Task<int> CleanupAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(Root))
        {
            return 0;
        }

        // nicht neben einer laufenden Berechnung (sie ersetzt selbst ältere Fassungen)
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await CleanupCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<int> CleanupCoreAsync(CancellationToken ct)
    {
        await using var ctx = _factory.Create();
        var existing = (await ctx.PhotoSeries.AsNoTracking().Select(s => s.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        var deleted = 0;
        foreach (var file in Directory.EnumerateFiles(Root, "*.jpg", SearchOption.AllDirectories).ToList())
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var cut = name.IndexOf('_', StringComparison.Ordinal);
            if (cut <= 0 || !int.TryParse(name[..cut], out var id))
            {
                continue;
            }

            if (!existing.Contains(id))
            {
                deleted += TryDelete(file) ? 1 : 0;
                continue;
            }

            // veraltet (Serie geändert): nur die gerade gültige Fassung bleibt
            if (await LoadAsync(id, ct).ConfigureAwait(false) is { } info && !string.Equals(PathOf(info), file, StringComparison.OrdinalIgnoreCase))
            {
                deleted += TryDelete(file) ? 1 : 0;
            }
        }

        return deleted;
    }

    private void StartCleanup() => _ = CleanupQuietlyAsync();

    private async Task CleanupQuietlyAsync()
    {
        try
        {
            await CleanupAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Serien: Probe-Vorschauen nicht aufgeräumt");
        }
    }

    private static (int Width, int Height) JpegSize(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var b = new byte[Math.Min(fs.Length, 65_536)];
            fs.ReadExactly(b);
            for (var i = 2; i + 9 < b.Length;)
            {
                if (b[i] != 0xFF)
                {
                    break;
                }

                var marker = b[i + 1];
                var length = (b[i + 2] << 8) | b[i + 3];
                if (marker is 0xC0 or 0xC1 or 0xC2)
                {
                    return ((b[i + 7] << 8) | b[i + 8], (b[i + 5] << 8) | b[i + 6]);
                }

                i += 2 + length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return (0, 0);
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return false;
    }

    public void Dispose() => _messenger.UnregisterAll(this);
}
