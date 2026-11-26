using Microsoft.EntityFrameworkCore;
using OpenCvSharp;
using Lumora.Domain.Entities;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Merge.Panorama;
using Lumora.Imaging.Series;
using Lumora.Imaging.Tests.Synthetic;
using Lumora.Imaging.Tests.Worker;
using Lumora.Imaging.Worker;
using Lumora.Services.Activity;
using Lumora.Services.Background;
using Lumora.Services.Operations;
using Lumora.Tests.Enhance;
using Lumora.Tests.Fixtures;

namespace Lumora.Imaging.Tests.Series;

/// <summary>
/// Stapel und Ein-Klick (ADR-0078 Punkt 12, Abnahme Nr. 16): eine Serie wird mit ihrem Vorschlag ohne Einzelvorschau
/// zusammengefügt — die Prüfung läuft trotzdem —, jedes Ergebnis in einem eigenen Batch mit der Serie verknüpft, der Lauf ist EIN
/// Vorgang mit „Ergebnisse zeigen“ und „Rückgängig“ für alle; „nebenbei“ ohne Vorrang vor dem Hintergrund; eine inzwischen
/// zusammengefügte Serie wird übersprungen. Echter Hilfsprozess, synthetische Bilder.
/// </summary>
public sealed class SeriesBatchMergeTests : IAsyncLifetime
{
    private TempLibraryFixture _fx = null!;
    private FileOperationService _ops = null!;
    private readonly FakeRecycleBin _bin = new() { DeleteFiles = true };
    private readonly ActivityCenter _activities = new();
    private readonly ForegroundWork _foreground = new();
    private int _libraryId;

    public async Task InitializeAsync()
    {
        _fx = await TempLibraryFixture.CreateAsync();
        _libraryId = (await _fx.CreateLibraryAsync()).Id;
        _ops = _fx.CreateFileOperationService(_bin);
    }

    public Task DisposeAsync()
    {
        _ops.Dispose();
        _activities.Dispose();
        _fx.Dispose();
        return Task.CompletedTask;
    }

    private async Task<int> SeedSeriesAsync()
    {
        using var scene = new SyntheticScene(seed: 31);
        var dir = Path.Combine(_fx.LibraryRoot, "Pano");
        Directory.CreateDirectory(dir);
        for (var i = 0; i < 5; i++)
        {
            using var view = scene.Render(-60 + i * 30, 0, 700, 800, 600);
            Cv2.ImEncode(".jpg", view, out var jpeg, [(int)ImwriteFlags.JpegQuality, 92]);
            var exif = Lumora.Tests.Merge.ExifTestJpeg.Build(orientation: 1, dateTimeOriginal: $"2024:07:12 10:15:{30 + i:00}", withThumbnailIfd: false, pixelX: 800, pixelY: 600);
            var segment = Lumora.Services.Enhance.JpegExifCopier.ReadExifSegment(exif)!;
            File.WriteAllBytes(Path.Combine(dir, $"p{i}.jpg"), Lumora.Services.Enhance.JpegExifCopier.Insert(jpeg, segment)!);
        }

        await _fx.ScanAsync(_libraryId);
        await using var ctx = _fx.CreateContext();
        var files = await ctx.Files.OrderBy(f => f.Name).ToListAsync();
        for (var i = 0; i < files.Count; i++)
        {
            files[i].CapturedAt = new DateTime(2024, 7, 12, 8, 15, 30 + i, DateTimeKind.Utc);
            files[i].CapturedAtSource = CaptureDateSource.Exif;
            files[i].CameraModel = "TestCam TC-1";
        }

        var series = new PhotoSeries
        {
            LibraryId = _libraryId,
            FolderId = files[0].FolderId,
            Kind = SeriesKind.Panorama,
            SuggestedMethod = MergeMethod.Panorama,
            SuggestedProjection = PanoramaProjection.Cylindrical,
            Confidence = 0.8,
            ReasonsJson = "[\"motion:pan\"]",
            ItemCount = files.Count,
            FirstCapturedAt = files[0].CapturedAt,
            LastCapturedAt = files[^1].CapturedAt,
            CoverFileId = files[0].Id,
            Signature = "s",
            DetectorVersion = 1,
            DetectedAtUtc = DateTime.UtcNow,
            ChangedAtUtc = DateTime.UtcNow,
        };
        ctx.PhotoSeries.Add(series);
        await ctx.SaveChangesAsync();
        ctx.PhotoSeriesItems.AddRange(files.Select((f, n) => new PhotoSeriesItem { SeriesId = series.Id, FileId = f.Id, Position = n }));
        await ctx.SaveChangesAsync();
        return series.Id;
    }

    [Fact]
    public async Task Stapel_fuegt_nebenbei_zusammen_ein_Batch_je_Ergebnis_und_ueberspringt_Zusammengefuegte()
    {
        var seriesId = await SeedSeriesAsync();
        var storage = new TestStoragePaths(Path.Combine(_fx.RootDir, "appdata"));
        var host = new ImagingWorkerHost(storage, ImagingWorkerProcessTests.Options());
        var settings = new SeriesSettingsStore(_fx.ContextFactory);
        await using var merge = new MergeService(_fx.ContextFactory, host, new WorkerPanoramaStitcher(host), _ops, new MergeSettingsStore(_fx.ContextFactory), storage,
            null, _activities, _foreground, _fx.Messenger);
        var series = new SeriesService(_fx.ContextFactory, settings, null, _fx.Messenger);
        var batch = new SeriesBatchMerge(series, merge, settings, _ops, _activities, _foreground);
        var plan = await batch.PlanAsync([seriesId, 999_999]);
        plan.Series.Should().Be(1);
        var group = plan.Groups.Should().ContainSingle().Subject;
        (group.Method, group.Projection, group.Count).Should().Be((MergeMethod.Panorama, PanoramaProjection.Cylindrical, 1));
        group.Ids.Should().Equal([seriesId], "die Gruppe kennt ihre Serien (Aufnahmeart je Gruppe umstellen, 0.5.53)");
        plan.Photos.Should().Be(5);
        plan.SuggestBackground.Should().BeFalse("erst ab 3 Serien nebenbei");
        var priority = false;
        _foreground.Changed += () => priority |= _foreground.Need != ForegroundNeed.None;

        var result = await batch.RunAsync(new SeriesBatchRequest([seriesId], Background: true));

        result.Canceled.Should().BeFalse();
        result.Skipped.Should().BeEmpty(string.Join(" ", result.Skipped.Select(s => s.Reason)));
        var saved = result.Saved.Should().ContainSingle().Subject;
        saved.BatchId.Should().BeGreaterThan(0);
        priority.Should().BeFalse("nebenbei: kein Vorrang vor dem Hintergrund");
        await using (var ctx = _fx.CreateContext())
        {
            var mp = await ctx.MergedPhotos.AsNoTracking().SingleAsync();
            (mp.FileId, mp.SeriesId, mp.Projection).Should().Be((saved.ResultFileId, seriesId, PanoramaProjection.Cylindrical));
        }

        (await series.GetAsync(seriesId))!.IsMerged.Should().BeTrue();
        var overview = _activities.GetOverview();
        overview.Running.Should().BeEmpty();
        var entry = overview.Recent.Should().ContainSingle("der Lauf ist EIN Vorgang (ohne eigene Vorschau- und Speichern-Einträge)").Subject;
        entry.Kind.Should().Be(ActivityKind.Merge);
        entry.Actions.Select(a => a.Kind).Should().Contain([ActivityActionKind.ShowResult, ActivityActionKind.Undo]);

        // inzwischen zusammengefügt: übersprungen
        var again = await batch.RunAsync(new SeriesBatchRequest([seriesId]));
        again.Saved.Should().BeEmpty();
        again.Skipped.Should().ContainSingle().Which.Code.Should().Be("merged");

        // „Rückgängig“ am Vorgang nimmt alle Batches des Laufs zurück — die Serie ist wieder offen
        var undo = entry.Actions.Single(a => a.Kind == ActivityActionKind.Undo);
        (await undo.Run!(CancellationToken.None)).Should().Contain("Papierkorb");
        (await series.GetAsync(seriesId))!.IsMerged.Should().BeFalse("abgeleiteter Zustand — Rückgängig muss nichts zurücksetzen");
    }
}
