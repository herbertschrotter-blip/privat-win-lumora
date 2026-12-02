using Microsoft.EntityFrameworkCore;
using OpenCvSharp;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Merge.Panorama;
using Lumora.Imaging.Merge.Panorama.Hugin;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Tests.Synthetic;
using Lumora.Imaging.Tests.Worker;
using Lumora.Imaging.Worker;
using Lumora.Services.Activity;
using Lumora.Services.Background;
using Lumora.Services.ModelPackages;
using Lumora.Services.Operations;
using Lumora.Tests.Enhance;
using Lumora.Tests.Fixtures;

namespace Lumora.Imaging.Tests.Merge;

/// <summary>Läuft nur mit echtem Hugin: <c>LUMORA_HUGIN_DIR</c> auf dessen <c>bin</c>-Ordner setzen (z. B. nach „Hugin laden“ in Modelle &amp; Daten).</summary>
public sealed class HuginFactAttribute : FactAttribute
{
    public HuginFactAttribute()
    {
        if (HuginTestKit.BinDir is null)
        {
            Skip = "Hugin nicht vorhanden (LUMORA_HUGIN_DIR auf den bin-Ordner von Hugin setzen).";
        }
    }
}

/// <summary>Gemeinsames für die Hugin-Tests.</summary>
internal static class HuginTestKit
{
    public static string? BinDir => Environment.GetEnvironmentVariable(HuginPackage.OverrideVariable) is { Length: > 0 } dir
                                    && File.Exists(Path.Combine(dir, "nona.exe")) ? dir : null;

    /// <summary>Hugin-Paket über die Umgebungsvariable (nur anzeigen/prüfen) — wie in der App mit <c>LUMORA_HUGIN_DIR</c>.</summary>
    public static HuginPackageSource Package(string root)
        => new(new ModelStorage(Path.Combine(root, "models")), new NoDownloads(), new NoExtractor(), overrideDirectory: BinDir);

    /// <summary>Protokoll in eine Datei, wenn <c>LUMORA_HUGIN_TRACE</c> gesetzt ist (Zeiten je Werkzeug beim Nachmessen).</summary>
    public static Microsoft.Extensions.Logging.ILogger<T>? Trace<T>()
        => Environment.GetEnvironmentVariable("LUMORA_HUGIN_TRACE") is { Length: > 0 } path ? new FileTrace<T>(path) : null;

    /// <summary>Protokoll im Speicher (für die Meldung eines fehlgeschlagenen Tests).</summary>
    public static Microsoft.Extensions.Logging.ILogger<T> Memory<T>(List<string> lines) => new MemoryTrace<T>(lines);

    private sealed class MemoryTrace<T>(List<string> lines) : Microsoft.Extensions.Logging.ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (lines)
            {
                lines.Add(formatter(state, exception));
            }
        }
    }

    private sealed class FileTrace<T>(string path) : Microsoft.Extensions.Logging.ILogger<T>
    {
        private static readonly Lock Gate = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Gate)
            {
                File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {logLevel} {formatter(state, exception)}{Environment.NewLine}");
            }
        }
    }

    private sealed class NoDownloads : IModelDownloader
    {
        public Task DownloadAsync(Uri source, string target, long expectedSize, IProgress<long>? progress, CancellationToken ct) => throw new InvalidOperationException("Kein Download in Tests.");
    }

    private sealed class NoExtractor : IMsiExtractor
    {
        public Task ExtractAsync(string msiPath, string targetDir, CancellationToken ct) => throw new InvalidOperationException("Kein Entpacken in Tests.");
    }
}

/// <summary>
/// „Mit Hugin rechnen“ mit echtem Hugin (Stufe 3 Teil C, nur mit <c>LUMORA_HUGIN_DIR</c>): synthetische, überlappende Ansichten in einem
/// Ordner mit Umlauten und Emoji ergeben über Vorbereiten (Hilfsprozess), cpfind … enblend und das Fertigstellen ein geprüftes Panorama;
/// Speichern legt es mit Rezept (Werkzeug Hugin, Projekt ohne Pfade) neben das erste Einzelbild.
/// </summary>
[Collection(SoloTestCollection.Name)]
public sealed class HuginIntegrationTests : IAsyncLifetime
{
    private TempLibraryFixture _fx = null!;
    private FileOperationService _ops = null!;
    private readonly FakeRecycleBin _bin = new() { DeleteFiles = true };
    private readonly ActivityCenter _activities = new();
    private readonly ForegroundWork _foreground = new();
    private readonly List<string> _log = [];

    private string LogText()
    {
        lock (_log)
        {
            return string.Join(" | ", _log.Where(l => !l.Contains("fertig in", StringComparison.Ordinal)));
        }
    }
    private int _libraryId;

    public async Task InitializeAsync()
    {
        _fx = await TempLibraryFixture.CreateAsync();
        _libraryId = (await _fx.CreateLibraryAsync()).Id;
    }

    public Task DisposeAsync()
    {
        _ops?.Dispose();
        _activities.Dispose();
        _fx.Dispose();
        return Task.CompletedTask;
    }

    private MergeService Service(string appData, bool hidden = false)
    {
        _ops = _fx.CreateFileOperationService(_bin);
        var storage = new TestStoragePaths(appData, hidden);
        var host = new ImagingWorkerHost(storage, ImagingWorkerProcessTests.Options());
        var runtime = new HuginRuntime(HuginTestKit.Package(_fx.RootDir), storage, HuginTestKit.Trace<HuginRuntime>() ?? HuginTestKit.Memory<HuginRuntime>(_log));
        return new MergeService(_fx.ContextFactory, host, new WorkerPanoramaStitcher(host), _ops, new MergeSettingsStore(_fx.ContextFactory), storage,
            null, _activities, _foreground, _fx.Messenger, hugin: new HuginPanoramaStitcher(host, runtime, HuginTestKit.Trace<HuginPanoramaStitcher>() ?? HuginTestKit.Memory<HuginPanoramaStitcher>(_log)), huginRuntime: runtime);
    }

    /// <summary>Ansichten in gleichen Gier-Schritten (Bildwinkel ≈ 59,5°, im EXIF als Brennweite KB 30 mm) mit leicht wechselnder Belichtung.</summary>
    internal static void WriteViews(string dir, int count = 5, double step = 30, string prefix = "p")
    {
        using var scene = new SyntheticScene(seed: 31);
        Directory.CreateDirectory(dir);
        for (var i = 0; i < count; i++)
        {
            using var view = scene.Render(-step * (count - 1) / 2 + i * step, 0, 700, 800, 600, gain: 1 + 0.04 * (i % 3));
            Cv2.ImEncode(".jpg", view, out var jpeg, [(int)ImwriteFlags.JpegQuality, 92]);
            var exif = Lumora.Tests.Merge.ExifTestJpeg.Build(orientation: 1, dateTimeOriginal: $"2024:07:12 10:15:{30 + i:00}", withThumbnailIfd: false, pixelX: 800, pixelY: 600, focal35: 30);
            var segment = Lumora.Services.Enhance.JpegExifCopier.ReadExifSegment(exif)!;
            File.WriteAllBytes(Path.Combine(dir, $"{prefix}{i}.jpg"), Lumora.Services.Enhance.JpegExifCopier.Insert(jpeg, segment)!);
        }
    }

    private async Task<List<int>> SeedAsync(string folder, int count = 5, double step = 30)
    {
        WriteViews(Path.Combine(_fx.LibraryRoot, folder), count, step);

        await _fx.ScanAsync(_libraryId);
        await using var ctx = _fx.CreateContext();
        var files = await ctx.Files.Where(f => f.Name.StartsWith("p")).OrderBy(f => f.Name).ToListAsync();
        for (var i = 0; i < files.Count; i++)
        {
            files[i].CapturedAt = new DateTime(2024, 7, 12, 8, 15, 30 + i, DateTimeKind.Utc);
            files[i].CapturedAtSource = CaptureDateSource.Exif;
        }

        await ctx.SaveChangesAsync();
        return files.Select(f => f.Id).ToList();
    }

    /// <summary>Mit <c>LUMORA_HUGIN_KEEP</c>: Arbeitsordner der Sitzung zum Nachsehen kopieren (Projekte, Ausgaben).</summary>
    private void Keep(string stage)
    {
        if (Environment.GetEnvironmentVariable("LUMORA_HUGIN_KEEP") is not { Length: > 0 } keep)
        {
            return;
        }

        foreach (var src in Directory.EnumerateDirectories(Path.Combine(_fx.RootDir, "appdata", "temp", "merge"), "hugin-*"))
        {
            var target = Path.Combine(keep, stage, Path.GetFileName(src));
            Directory.CreateDirectory(target);
            foreach (var f in Directory.EnumerateFiles(src, "*.pto"))
            {
                File.Copy(f, Path.Combine(target, Path.GetFileName(f)), true);
            }
        }
    }

    [HuginFact]
    public async Task Hugin_rechnet_Vorschau_und_volle_Aufloesung_mit_Lumora_Nachbearbeitung_aus_einem_Ordner_mit_Sonderzeichen()
    {
        var ids = await SeedAsync("Schwenk Ü 😀");
        var service = Service(Path.Combine(_fx.RootDir, "appdata"));
        (await service.GetHuginStatusAsync()).IsReady.Should().BeTrue();

        await using var session = service.OpenPreviewSession(new MergeRequest(ids, Tool: MergeTool.Hugin));
        var steps = new List<WorkerStep>();
        session.ProgressChanged += p => steps.Add(p.Step);
        MergePreview preview;
        try
        {
            preview = await session.StartAsync();
        }
        catch when (Environment.GetEnvironmentVariable("LUMORA_HUGIN_KEEP") is { Length: > 0 } keepDir)
        {
            var src = Directory.EnumerateDirectories(Path.Combine(_fx.RootDir, "appdata", "temp", "merge"), "hugin-*").Single();
            Directory.CreateDirectory(keepDir);
            foreach (var f in Directory.EnumerateFiles(src))
            {
                File.Copy(f, Path.Combine(keepDir, Path.GetFileName(f)), true);
            }

            throw;
        }

        Keep("vorschau");
        preview.Tool.Should().Be(MergeTool.Hugin);
        preview.ToolVersion.Should().Be(HuginPackage.Version);
        preview.CanSave.Should().BeTrue(string.Join(" ", preview.Quality.Problems.Select(p => p.Text)) + " — Hugin: " + LogText());
        preview.Projection.Should().BeOneOf(PanoramaProjection.Cylindrical, PanoramaProjection.Perspective);
        preview.Width.Should().BeGreaterThan(2 * preview.Height, "fünf Ansichten nebeneinander");
        steps.Should().Contain([WorkerStep.Load, WorkerStep.Features, WorkerStep.Bundle, WorkerStep.Warp, WorkerStep.Blend, WorkerStep.Finish]);
        preview.Notes.Should().Contain(n => n.Code == "hugin");

        // Umschalten: nur neu zusammensetzen (kein neues Ausrichten)
        steps.Clear();
        var cylinder = await session.UpdateAsync(session.Options with { Projection = PanoramaProjection.Cylindrical, Crop = MergeCrop.Fill });
        cylinder.Projection.Should().Be(PanoramaProjection.Cylindrical);
        steps.Should().NotContain([WorkerStep.Load, WorkerStep.Features, WorkerStep.Bundle]);

        // Farbe kräftiger: nur neu fertigstellen (weder nona noch enblend)
        steps.Clear();
        await session.UpdateAsync(session.Options with { ColorBoost = 0 });
        steps.Should().NotContain([WorkerStep.Warp, WorkerStep.Blend]);

        var result = await session.SaveAsync();
        result.Success.Should().BeTrue(result.Error);
        result.Tool.Should().Be(MergeTool.Hugin);
        File.Exists(result.Path).Should().BeTrue();
        result.Path.Should().StartWith(Path.Combine(_fx.LibraryRoot, "Schwenk Ü 😀"));
        using (var saved = Cv2.ImDecode(File.ReadAllBytes(result.Path!), ImreadModes.Color))
        {
            saved.Width.Should().BeGreaterThan(2000, "volle Auflösung aus fünf 800-px-Ansichten");
            (saved.Width, saved.Height).Should().Be((result.Width, result.Height));
        }

        await using (var ctx = _fx.CreateContext())
        {
            var merged = await ctx.MergedPhotos.AsNoTracking().SingleAsync();
            merged.Tools.Should().Be("merge:panorama+hugin");
            var recipe = MergeRecipe.FromJson(merged.RecipeJson)!;
            recipe.Tool.Should().Be(MergeTool.Hugin);
            recipe.ToolVersion.Should().Be(HuginPackage.Version);
            recipe.Alignment.Hugin!.Project.Should().Contain("src000.tif").And.NotContain(":\\", "keine Pfade im Rezept");
            recipe.ColorBoost.Should().Be(0);
        }

        Directory.EnumerateDirectories(Path.Combine(_fx.RootDir, "appdata", "temp", "merge"), "hugin-*").Should().ContainSingle("nur noch der Ordner der offenen Vorschau-Sitzung");
        if (Environment.GetEnvironmentVariable("LUMORA_HUGIN_KEEP") is { Length: > 0 } keep)
        {
            var src = Directory.EnumerateDirectories(Path.Combine(_fx.RootDir, "appdata", "temp", "merge"), "hugin-*").Single();
            Directory.CreateDirectory(keep);
            foreach (var f in Directory.EnumerateFiles(src))
            {
                File.Copy(f, Path.Combine(keep, Path.GetFileName(f)), true);
            }
        }
    }
}
