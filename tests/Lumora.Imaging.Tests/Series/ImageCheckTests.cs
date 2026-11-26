using Microsoft.EntityFrameworkCore;
using OpenCvSharp;
using Lumora.Domain.Entities;
using Lumora.Domain.Enums;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Series;
using Lumora.Imaging.Tests.Synthetic;
using Lumora.Imaging.Tests.Worker;
using Lumora.Imaging.Worker;
using Lumora.Services.Metadata;
using Lumora.Services.Thumbnails;
using Lumora.Tests.Enhance;
using Lumora.Tests.Fixtures;
using Lumora.Tests.Metadata;

namespace Lumora.Imaging.Tests.Series;

/// <summary>
/// Bildprüfung der Serien-Erkennung (ADR-0078 Punkt 4, Stufe C) im echten Hilfsprozess: ORB-Abgleich auf Vorschaubildern aus dem
/// Cache (synthetische Szene, nie Originale) — Schwenk ergibt ein Panorama, stehende Kamera ein Serienbild, Bilder ohne gemeinsamen
/// Inhalt keine Serie.
/// </summary>
public sealed class ImageCheckTests : IAsyncLifetime
{
    private static readonly DateTime T0 = SeriesTestData.T0;
    private TempLibraryFixture _fx = null!;
    private ImagingWorkerHost _host = null!;
    private int _libraryId;

    public async Task InitializeAsync()
    {
        _fx = await TempLibraryFixture.CreateAsync();
        _libraryId = (await _fx.CreateLibraryAsync()).Id;
        _host = new ImagingWorkerHost(new TestStoragePaths(Path.Combine(_fx.RootDir, "appdata")), ImagingWorkerProcessTests.Options());
    }

    public Task DisposeAsync()
    {
        _fx.Dispose();
        return Task.CompletedTask;
    }

    private string Thumb(Mat image, string name)
    {
        var path = Path.Combine(_fx.RootDir, "thumbs", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        SyntheticScene.Save(image, path, 90);
        return path;
    }

    [Fact]
    public async Task Abgleich_misst_Verschiebung_Stand_und_fehlende_Ueberlappung()
    {
        using var scene = new SyntheticScene(seed: 11);
        using var a = scene.Render(0, 0, 400, 480, 360);
        using var b = scene.Render(25, 0, 400, 480, 360);
        using var same = scene.Render(0.2, 0, 400, 480, 360);
        using var far = scene.Render(170, 0, 400, 480, 360);
        var pa = Thumb(a, "a.jpg");
        await using var probe = new WorkerThumbnailOverlapProbe(_host);

        var m = await probe.MeasureAsync(
        [
            new OverlapPair { PathA = pa, PathB = Thumb(b, "b.jpg") },
            new OverlapPair { PathA = pa, PathB = Thumb(same, "same.jpg") },
            new OverlapPair { PathA = pa, PathB = Thumb(far, "far.jpg") },
            new OverlapPair { PathA = pa, PathB = Path.Combine(_fx.RootDir, "fehlt.jpg") },
        ], CancellationToken.None);

        m[0]!.Matched.Should().BeTrue();
        m[0]!.Dx.Should().BeInRange(0.3, 0.6, "25° bei ≈ 62° Bildbreite nach rechts");
        Math.Abs(m[0]!.Dy).Should().BeLessThan(0.05);
        m[0]!.Overlap.Should().BeInRange(0.4, 0.7);
        m[1]!.Overlap.Should().BeGreaterThan(0.95);
        m[2]!.Matched.Should().BeFalse("kein gemeinsamer Inhalt");
        m[3]!.Unreadable.Should().BeTrue();
        await probe.ReleaseAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handserie_Schwenk_wird_Panorama_stehende_Kamera_Serienbild_versteckt_nichts_ausserhalb(bool hidden)
    {
        var container = Path.Combine(_fx.LibraryRoot, ".lumora");
        if (hidden)
        {
            _host = new ImagingWorkerHost(new TestStoragePaths(container, hidden: true), ImagingWorkerProcessTests.Options());
        }

        var tempBefore = Directory.EnumerateFileSystemEntries(Path.GetTempPath()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var scene = new SyntheticScene(seed: 23);
        var exposure = new CaptureTestFiles.Exposure(Time: 1 / 500.0, FNumber: 1.8, Iso: 50, Focal35: 26, SubSec: "0");
        foreach (var folder in new[] { "Schwenk", "Stand" })
        {
            var dir = Path.Combine(_fx.LibraryRoot, folder);
            Directory.CreateDirectory(dir);
            for (var i = 0; i < 6; i++)
            {
                File.WriteAllBytes(Path.Combine(dir, $"{folder[..2]}_{i}.jpg"), CaptureTestFiles.Jpeg("TestPhone", "X1", T0.AddSeconds(i), exposure));
            }
        }

        await _fx.ScanAsync(_libraryId);
        await using (var ctx = _fx.CreateContext())
        {
            foreach (var f in await ctx.Files.ToListAsync())
            {
                var i = int.Parse(Path.GetFileNameWithoutExtension(f.Name)[3..], System.Globalization.CultureInfo.InvariantCulture);
                (f.CapturedAt, f.CameraModel, f.Width, f.Height) = (T0.AddSeconds(i), "TestPhone X1", 4000, 3000);
                using var view = f.Name.StartsWith("Sc", StringComparison.Ordinal)
                    ? scene.Render(-60 + (i * 25), 0, 400, 480, 360)
                    : scene.Render(i * 0.15, 0, 400, 480, 360);
                ctx.Thumbnails.Add(new Thumbnail
                {
                    FileId = f.Id,
                    Size = ThumbnailService.Size,
                    Kind = ThumbnailKind.Still,
                    Format = "jpg",
                    CachePath = Thumb(view, $"{f.Id}_{ThumbnailService.Size}_still.jpg"),
                    SourceModifiedAtUtc = f.ModifiedAtUtc,
                    GeneratedAtUtc = DateTime.UtcNow,
                    Status = ThumbnailStatus.Generated,
                });
            }

            await ctx.SaveChangesAsync();
        }

        await using var overlap = new WorkerThumbnailOverlapProbe(_host);
        using var index = new SeriesIndexService(_fx.ContextFactory, new SeriesSettingsStore(_fx.ContextFactory), null, null, new FileMetadataProbe(), overlap, null, _fx.Messenger);

        var report = await index.RunPassAsync();

        report.OverlapPairs.Should().Be(10);
        await using var check = _fx.CreateContext();
        var folders = await check.Folders.AsNoTracking().ToDictionaryAsync(d => d.Id, d => Path.GetFileName(d.Path));
        var series = (await check.PhotoSeries.AsNoTracking().ToListAsync()).ToDictionary(s => folders[s.FolderId]);
        series["Schwenk"].Kind.Should().Be(SeriesKind.Panorama);
        series["Schwenk"].SuggestedProjection.Should().Be(PanoramaProjection.Cylindrical, "5 Schritte zu ≈ 40 % bei ≈ 67° Bildbreite ≈ 200°");
        series["Schwenk"].ReasonsJson.Should().Contain("motion:pan");
        series["Schwenk"].Confidence.Should().BeGreaterThanOrEqualTo(0.6);
        series["Stand"].Kind.Should().Be(SeriesKind.Burst);
        series["Stand"].ReasonsJson.Should().Contain("motion:stand");
        series["Stand"].Confidence.Should().Be(0.8);
        if (hidden)
        {
            _host.WorkRoot.Should().StartWith(container, "der Hilfsprozess arbeitet im Container (ADR-0078 Punkt 13)");
            var newInTemp = Directory.EnumerateFileSystemEntries(Path.GetTempPath()).Where(e => !tempBefore.Contains(e))
                .Where(e => Path.GetFileName(e).Contains("opencv", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(e).StartsWith("Lumora.Imaging", StringComparison.OrdinalIgnoreCase))
                .ToList();
            newInTemp.Should().BeEmpty("die Bildprüfung legt nichts im Temp-Ordner des Benutzers an");
        }
    }
}
