using Microsoft.EntityFrameworkCore;
using OpenCvSharp;
using Lumora.Domain.Entities;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Series;
using Lumora.Imaging.Tests.Synthetic;
using Lumora.Imaging.Tests.Worker;
using Lumora.Imaging.Worker;
using Lumora.Services.Background;
using Lumora.Services.Messaging;
using Lumora.Services.Thumbnails;
using Lumora.Tests.Enhance;
using Lumora.Tests.Fixtures;

namespace Lumora.Imaging.Tests.Series;

/// <summary>
/// Probe-Vorschau der Serien-Leiste (ADR-0078 Stufe 3): Mini-Panorama nur aus den Vorschaubildern des Katalogs — die Quelldateien
/// gibt es im Test gar nicht mehr (so kann nichts geöffnet werden, auch kein Platzhalter) —, im Vorschaubild-Ordner des Katalogs
/// zwischengespeichert, ungültig bei geänderter Serie, aufgeräumt mit der Serie, Zustand rechnet/bereit/geht nicht mit Grund.
/// </summary>
public sealed class SeriesProbePreviewTests : IAsyncLifetime
{
    private TempLibraryFixture _fx = null!;
    private int _libraryId;

    public async Task InitializeAsync()
    {
        _fx = await TempLibraryFixture.CreateAsync();
        _libraryId = (await _fx.CreateLibraryAsync()).Id;
    }

    public Task DisposeAsync()
    {
        _fx.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>Serie aus fünf Fotos (Schwenk); Vorschaubilder im Cache für <paramref name="thumbnails"/> davon; Quelldateien danach gelöscht.</summary>
    private async Task<(int SeriesId, TestStoragePaths Storage)> SeedAsync(int thumbnails = 5)
    {
        var storage = new TestStoragePaths(Path.Combine(_fx.RootDir, "appdata"));
        var dir = Path.Combine(_fx.LibraryRoot, "100_0001");
        Directory.CreateDirectory(dir);
        using var scene = new SyntheticScene(seed: 23);
        for (var i = 0; i < 5; i++)
        {
            using var view = scene.Render(-60 + i * 30, 0, 700, 800, 600);
            Cv2.ImWrite(Path.Combine(dir, $"p{i}.jpg"), view);
        }

        await _fx.ScanAsync(_libraryId);
        await using var ctx = _fx.CreateContext();
        var files = await ctx.Files.OrderBy(f => f.Name).ToListAsync();
        var thumbs = Path.Combine(storage.CacheRoot, "thumbs", _libraryId.ToString());
        Directory.CreateDirectory(thumbs);
        for (var i = 0; i < files.Count; i++)
        {
            if (i >= thumbnails)
            {
                continue;
            }

            using var view = scene.Render(-60 + i * 30, 0, 700 * 400.0 / 600, 533, 400);
            var path = Path.Combine(thumbs, $"{files[i].Id}_{ThumbnailService.Size}_still.jpg");
            Cv2.ImWrite(path, view);
            ctx.Thumbnails.Add(new Thumbnail
            {
                FileId = files[i].Id,
                Size = ThumbnailService.Size,
                Kind = ThumbnailKind.Still,
                Format = "jpg",
                CachePath = path,
                SourceModifiedAtUtc = files[i].ModifiedAtUtc,
                Status = ThumbnailStatus.Generated,
            });
            ctx.FileCaptureDetails.Add(new FileCaptureDetails { FileId = files[i].Id, FocalLength35 = 700 / 1000.0 * 43.2666 * 1.0 });
        }

        var series = new PhotoSeries
        {
            LibraryId = _libraryId,
            FolderId = files[0].FolderId,
            Kind = SeriesKind.Panorama,
            SuggestedMethod = MergeMethod.Panorama,
            SuggestedProjection = PanoramaProjection.Cylindrical,
            Confidence = 0.8,
            ReasonsJson = "[]",
            ItemCount = files.Count,
            CoverFileId = files[0].Id,
            Signature = "s1",
            DetectorVersion = 1,
            DetectedAtUtc = DateTime.UtcNow,
            ChangedAtUtc = DateTime.UtcNow,
        };
        ctx.PhotoSeries.Add(series);
        await ctx.SaveChangesAsync();
        ctx.PhotoSeriesItems.AddRange(files.Select((f, n) => new PhotoSeriesItem { SeriesId = series.Id, FileId = f.Id, Position = n }));
        await ctx.SaveChangesAsync();

        // Quelldateien weg: die Probe-Vorschau darf sie gar nicht brauchen
        foreach (var f in Directory.EnumerateFiles(dir))
        {
            File.Delete(f);
        }

        return (series.Id, storage);
    }

    private SeriesProbePreviewService Service(TestStoragePaths storage, IForegroundWork? foreground = null)
        => new(_fx.ContextFactory, storage, new ImagingWorkerHost(storage, ImagingWorkerProcessTests.Options()), new MergeSettingsStore(_fx.ContextFactory), foreground, _fx.Messenger);

    [Fact]
    public async Task Rechnet_auf_Abruf_aus_Vorschaubildern_und_merkt_sich_das_Ergebnis()
    {
        var (seriesId, storage) = await SeedAsync();
        using var service = Service(storage);
        var states = new List<SeriesProbeState>();
        service.Changed += p => states.Add(p.State);

        (await service.GetAsync(seriesId)).State.Should().Be(SeriesProbeState.None, "nur auf Abruf");
        var ready = await service.RequestAsync(seriesId);

        ready.State.Should().Be(SeriesProbeState.Ready, ready.Reason);
        ready.ImagePath.Should().StartWith(Path.Combine(storage.CacheRoot, "thumbs", "_series"));
        File.Exists(ready.ImagePath).Should().BeTrue();
        (ready.Width * (long)ready.Height).Should().BeLessThanOrEqualTo(SeriesProbePreviewService.MaxPixels + 20_000);
        ready.Width.Should().BeGreaterThan(ready.Height * 2, "ein Schwenk über 120°");
        (ready.UsedThumbnails, ready.TotalPhotos).Should().Be((5, 5));
        states.Should().Equal(SeriesProbeState.Running, SeriesProbeState.Ready);
        Directory.EnumerateFiles(Path.GetDirectoryName(ready.ImagePath)!).Should().Equal([ready.ImagePath], "der Hilfsprozess schreibt nur in den Temp-Ordner");
        (Directory.Exists(storage.TempRoot) ? Directory.EnumerateFiles(storage.TempRoot, "series-probe-*") : []).Should().BeEmpty("Zwischendatei weggeräumt");

        var again = await service.GetAsync(seriesId);
        (again.State, again.ImagePath, again.UsedThumbnails).Should().Be((SeriesProbeState.Ready, ready.ImagePath, 5), "zwischengespeichert");
        states.Clear();
        (await service.RequestAsync(seriesId)).ImagePath.Should().Be(ready.ImagePath);
        states.Should().BeEmpty("kein zweites Rechnen");
    }

    [Fact]
    public async Task Geaenderte_Serie_macht_ungueltig_und_entfernte_wird_aufgeraeumt()
    {
        var (seriesId, storage) = await SeedAsync();
        using var service = Service(storage);
        var first = await service.RequestAsync(seriesId);
        first.State.Should().Be(SeriesProbeState.Ready, first.Reason);

        await using (var ctx = _fx.CreateContext())
        {
            await ctx.PhotoSeriesItems.Where(i => i.SeriesId == seriesId && i.Position == 4).ExecuteUpdateAsync(s => s.SetProperty(i => i.Origin, SeriesItemOrigin.Excluded));
            await ctx.PhotoSeries.Where(s => s.Id == seriesId).ExecuteUpdateAsync(s => s.SetProperty(x => x.ChangedAtUtc, DateTime.UtcNow.AddMinutes(1)).SetProperty(x => x.ItemCount, 4));
        }

        (await service.GetAsync(seriesId)).State.Should().Be(SeriesProbeState.None, "die Serie hat sich geändert");
        var second = await service.RequestAsync(seriesId);
        second.State.Should().Be(SeriesProbeState.Ready, second.Reason);
        second.ImagePath.Should().NotBe(first.ImagePath);
        File.Exists(first.ImagePath).Should().BeFalse("ältere Fassung derselben Serie weg");
        second.TotalPhotos.Should().Be(4);

        await using (var ctx = _fx.CreateContext())
        {
            await ctx.PhotoSeries.Where(s => s.Id == seriesId).ExecuteDeleteAsync();
        }

        (await service.CleanupAsync()).Should().Be(1);
        File.Exists(second.ImagePath).Should().BeFalse("mit der Serie aufgeräumt");
        (await service.GetAsync(seriesId)).ReasonCode.Should().Be("gone");
    }

    [Fact]
    public async Task Ohne_genug_Vorschaubilder_geht_es_nicht_mit_Grund()
    {
        var (seriesId, storage) = await SeedAsync(thumbnails: 2);
        using var service = Service(storage);
        var probe = await service.RequestAsync(seriesId);
        probe.State.Should().Be(SeriesProbeState.Failed);
        probe.ReasonCode.Should().Be("thumbnails:2", probe.Reason); // Grund mitschreiben: kippte einmal in der ganzen Folge (0.5.59)
        probe.Reason.Should().Contain("2 von 5");
    }

    [Fact]
    public async Task Wartet_ohne_Vorrang_solange_der_Benutzer_auf_ein_Rechnen_wartet()
    {
        var (seriesId, storage) = await SeedAsync();
        var foreground = new ForegroundWork();
        using var service = Service(storage, foreground);
        var claim = foreground.Begin(ForegroundNeed.Cpu, "Zusammenfügen");
        var task = service.RequestAsync(seriesId);
        await Task.Delay(800);
        task.IsCompleted.Should().BeFalse("Vordergrund geht vor");
        (await service.GetAsync(seriesId)).State.Should().Be(SeriesProbeState.Running);
        claim.Dispose();
        (await task).State.Should().Be(SeriesProbeState.Ready);
    }
}
