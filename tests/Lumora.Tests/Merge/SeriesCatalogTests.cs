using Microsoft.EntityFrameworkCore;
using Lumora.Domain.Entities;
using Lumora.Domain.Enums;
using Lumora.Services.Operations;
using Lumora.Services.Scanning;
using Lumora.Tests.Fixtures;

namespace Lumora.Tests.Merge;

/// <summary>
/// Serien im Katalog (ADR-0078 Punkt 11, Stufe 2) über Datei-Operationen hinweg: Kaskaden mit Datei und Ordner, Papierkorb sichert
/// die Handarbeit (Origin 1/2 → <c>FileLinkUndo</c> 8/9) und Rückgängig stellt sie wieder her; „Neu aufbauen“ trägt den
/// Benutzerzustand über die Pfade mit (verworfen, gesehen, angepasst — samt Serie des Ergebnisses), erkannte Serien ohne
/// Benutzerzustand verfallen (die Erkennung rechnet sie neu).
/// </summary>
public sealed class SeriesCatalogTests : IAsyncLifetime
{
    private static readonly DateTime T0 = new(2025, 6, 14, 8, 0, 0, DateTimeKind.Utc);
    private TempLibraryFixture _fx = null!;
    private int _libraryId;

    public async Task InitializeAsync()
    {
        _fx = await TempLibraryFixture.CreateAsync();
        _libraryId = (await _fx.CreateLibraryAsync()).Id;
        Directory.CreateDirectory(Path.Combine(_fx.LibraryRoot, "100_0001"));
        for (var i = 0; i < 5; i++)
        {
            File.WriteAllBytes(Path.Combine(_fx.LibraryRoot, "100_0001", $"p{i}.jpg"), [.. ExifTestJpeg.Plain(), (byte)i]);
        }

        await _fx.ScanAsync(_libraryId);
    }

    public Task DisposeAsync()
    {
        _fx.Dispose();
        return Task.CompletedTask;
    }

    private async Task<List<int>> IdsAsync()
    {
        var ids = new List<int>();
        for (var i = 0; i < 5; i++)
        {
            ids.Add((await _fx.FindFileAsync($"p{i}.jpg"))!.Id);
        }

        return ids;
    }

    private async Task<int> AddSeriesAsync(IReadOnlyList<(int FileId, SeriesItemOrigin Origin)> items, SeriesState state = SeriesState.New)
    {
        await using var ctx = _fx.CreateContext();
        var folderId = (await ctx.Files.AsNoTracking().SingleAsync(f => f.Id == items[0].FileId)).FolderId;
        var series = new PhotoSeries
        {
            LibraryId = _libraryId,
            FolderId = folderId,
            Kind = SeriesKind.Panorama,
            SuggestedMethod = MergeMethod.Panorama,
            SuggestedProjection = PanoramaProjection.Spherical360,
            Confidence = 0.95,
            ReasonsJson = "[\"dji-folder\"]",
            ItemCount = items.Count(i => i.Origin != SeriesItemOrigin.Excluded),
            FirstCapturedAt = T0,
            LastCapturedAt = T0.AddSeconds(50),
            CoverFileId = items[0].FileId,
            Signature = "abc",
            State = state,
            DetectorVersion = 1,
            DetectedAtUtc = T0,
            ChangedAtUtc = T0,
        };
        ctx.PhotoSeries.Add(series);
        await ctx.SaveChangesAsync();
        ctx.PhotoSeriesItems.AddRange(items.Select((x, n) => new PhotoSeriesItem { SeriesId = series.Id, FileId = x.FileId, Position = n, Origin = x.Origin }));
        await ctx.SaveChangesAsync();
        return series.Id;
    }

    private async Task<List<(int FileId, SeriesItemOrigin Origin)>> ItemsAsync(int seriesId)
    {
        await using var ctx = _fx.CreateContext();
        return (await ctx.PhotoSeriesItems.AsNoTracking().Where(i => i.SeriesId == seriesId).OrderBy(i => i.Position).ToListAsync())
            .Select(i => (i.FileId, i.Origin)).ToList();
    }

    [Fact]
    public async Task Papierkorb_sichert_hinzugefuegte_und_herausgenommene_Fotos_und_die_Rueckkehr_stellt_sie_wieder_her()
    {
        var ids = await IdsAsync();
        var series = await AddSeriesAsync([(ids[0], SeriesItemOrigin.Detected), (ids[1], SeriesItemOrigin.Detected), (ids[2], SeriesItemOrigin.Added), (ids[3], SeriesItemOrigin.Excluded)]);
        var folderId = (await _fx.FindFileByIdAsync(ids[0]))!.FolderId;
        using var ops = _fx.CreateFileOperationService(new FakeRecycleBin { DeleteFiles = true });

        var recycled = await ops.RecycleAsync([ids[1], ids[2], ids[3]]);

        recycled.Failed.Should().Be(0);
        (await ItemsAsync(series)).Should().Equal([(ids[0], SeriesItemOrigin.Detected)], "die Kaskade nimmt die Zeilen der Fotos mit");
        await using (var ctx = _fx.CreateContext())
        {
            var undo = await ctx.FileLinkUndo.AsNoTracking().OrderBy(u => u.Kind).ToListAsync();
            undo.Select(u => (u.Kind, u.TargetId)).Should().Equal((FileLinkKind.SeriesAdded, series), (FileLinkKind.SeriesExcluded, series));
        }

        // Rückkehr aus dem Papierkorb (Windows „Wiederherstellen“ + Scan): neue Zeilen, Verknüpfungen über die Operationen
        var operations = await _fx.GetOperationsAsync(recycled.BatchId);
        var restored = 0;
        var newIds = new Dictionary<string, int>();
        await using (var ctx = _fx.CreateContext())
        {
            foreach (var op in operations)
            {
                var name = Path.GetFileName(op.SourcePath);
                var back = new MediaFile { LibraryId = _libraryId, FolderId = folderId, Name = name, Extension = ".jpg", Size = 1, CreatedAtUtc = DateTime.UtcNow, ModifiedAtUtc = DateTime.UtcNow };
                ctx.Files.Add(back);
                await ctx.SaveChangesAsync();
                newIds[name] = back.Id;
                restored += await Lumora.Services.Albums.FileLinkUndoStore.RestoreAsync(ctx, op.Id, back.Id, CancellationToken.None);
            }
        }

        restored.Should().Be(2, "die Handarbeit kommt sofort zurück; erkannte Fotos ordnet die nächste Erkennung wieder zu");
        var items = await ItemsAsync(series);
        items.Should().BeEquivalentTo([(ids[0], SeriesItemOrigin.Detected), (newIds["p2.jpg"], SeriesItemOrigin.Added), (newIds["p3.jpg"], SeriesItemOrigin.Excluded)]);
        await using (var ctx = _fx.CreateContext())
        {
            (await ctx.PhotoSeries.AsNoTracking().SingleAsync(s => s.Id == series)).ItemCount.Should().Be(2, "ausgenommene zählen nicht");
            (await ctx.FileLinkUndo.CountAsync()).Should().Be(0);
        }
    }
    [Fact]
    public async Task Ordner_in_den_Papierkorb_und_Rueckgaengig_bringt_die_Serie_mit_Zustand_und_Fotos_zurueck()
    {
        var ids = await IdsAsync();
        var series = await AddSeriesAsync([(ids[0], SeriesItemOrigin.Detected), (ids[1], SeriesItemOrigin.Added), (ids[2], SeriesItemOrigin.Excluded)], SeriesState.Dismissed);
        var folderId = (await _fx.FindFileByIdAsync(ids[0]))!.FolderId;
        using var ops = _fx.CreateFileOperationService(new Lumora.Tests.Operations.MovingRecycleBin(Path.Combine(_fx.RootDir, "papierkorb")));

        var recycled = await ops.RecycleFolderAsync(folderId);
        recycled.Success.Should().BeTrue(recycled.Error);
        await using (var ctx = _fx.CreateContext())
        {
            (await ctx.PhotoSeries.CountAsync()).Should().Be(0, "die Kaskade nimmt die Serie mit dem Ordner mit");
        }

        var undo = await ops.UndoBatchAsync(recycled.BatchId);

        undo!.Failed.Should().Be(0);
        await using var check = _fx.CreateContext();
        var back = await check.PhotoSeries.AsNoTracking().SingleAsync();
        (back.Id, back.State, back.FolderId).Should().Be((series, SeriesState.Dismissed, folderId), "dieselbe Serie mit „Keine Serie“");
        (await ItemsAsync(series)).Should().Equal((ids[0], SeriesItemOrigin.Detected), (ids[1], SeriesItemOrigin.Added), (ids[2], SeriesItemOrigin.Excluded));
    }

    [Fact]
    public async Task Ordner_weg_nimmt_Serie_Fotos_Aufnahmeangaben_und_Stand_per_Kaskade_mit()
    {
        var ids = await IdsAsync();
        var series = await AddSeriesAsync([(ids[0], SeriesItemOrigin.Detected), (ids[1], SeriesItemOrigin.Detected)]);
        await using (var ctx = _fx.CreateContext())
        {
            var folderId = (await ctx.Files.AsNoTracking().SingleAsync(f => f.Id == ids[0])).FolderId;
            ctx.FileCaptureDetails.Add(new FileCaptureDetails { FileId = ids[0], GimbalYaw = 45, GimbalPitch = -17, SourceModifiedAtUtc = T0, ReadAtUtc = T0 });
            ctx.SeriesFolderScans.Add(new SeriesFolderScan { FolderId = folderId, Signature = "x", DetectorVersion = 1, ScannedAtUtc = T0 });
            await ctx.SaveChangesAsync();
        }

        Directory.Delete(Path.Combine(_fx.LibraryRoot, "100_0001"), recursive: true);
        await _fx.CreateScanService().ScanAsync(_libraryId, ScanMode.ClearAndRescan, null, CancellationToken.None);

        await using var check = _fx.CreateContext();
        (await check.PhotoSeries.CountAsync(s => s.Id == series)).Should().Be(0);
        (await check.PhotoSeriesItems.CountAsync()).Should().Be(0);
        (await check.FileCaptureDetails.CountAsync()).Should().Be(0);
        (await check.SeriesFolderScans.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Neu_aufbauen_traegt_verworfene_und_angepasste_Serien_ueber_die_Pfade_mit_erkannte_verfallen()
    {
        var ids = await IdsAsync();
        var dismissed = await AddSeriesAsync([(ids[0], SeriesItemOrigin.Detected), (ids[1], SeriesItemOrigin.Detected), (ids[2], SeriesItemOrigin.Excluded)], SeriesState.Dismissed);
        var plain = await AddSeriesAsync([(ids[3], SeriesItemOrigin.Detected), (ids[4], SeriesItemOrigin.Detected)]);
        await using (var ctx = _fx.CreateContext())
        {
            // ein Ergebnis dieser Serie (eigene Datei) — seine Serie zieht mit
            ctx.MergedPhotos.Add(new MergedPhoto { FileId = ids[4], Method = MergeMethod.Panorama, SourceCount = 2, SeriesId = dismissed, Tools = "extern", RecipeJson = "{}", CreatedAtUtc = T0 });
            await ctx.SaveChangesAsync();
            ctx.MergedPhotoSources.AddRange(new MergedPhotoSource { ResultFileId = ids[4], SourceFileId = ids[0], Position = 0 }, new MergedPhotoSource { ResultFileId = ids[4], SourceFileId = ids[1], Position = 1 });
            await ctx.SaveChangesAsync();
        }

        await _fx.CreateScanService().ScanAsync(_libraryId, ScanMode.ClearAndRescan, null, CancellationToken.None);

        var nowIds = await IdsAsync();
        nowIds.Should().NotIntersectWith(ids, "„Neu aufbauen“ vergibt neue FileIds");
        await using var check = _fx.CreateContext();
        var all = await check.PhotoSeries.AsNoTracking().ToListAsync();
        all.Should().ContainSingle("die erkannte Serie ohne Benutzerzustand verfällt");
        var carried = all.Single();
        carried.Id.Should().BeGreaterThan(Math.Max(dismissed, plain), "neue Ids hinter den alten");
        carried.State.Should().Be(SeriesState.Dismissed);
        carried.ItemCount.Should().Be(2);
        carried.CoverFileId.Should().Be(nowIds[0]);
        carried.FolderId.Should().Be((await check.Files.AsNoTracking().SingleAsync(f => f.Id == nowIds[0])).FolderId);
        (await ItemsAsync(carried.Id)).Should().Equal((nowIds[0], SeriesItemOrigin.Detected), (nowIds[1], SeriesItemOrigin.Detected), (nowIds[2], SeriesItemOrigin.Excluded));
        (await check.MergedPhotos.AsNoTracking().SingleAsync()).SeriesId.Should().Be(carried.Id);
    }

    [Fact]
    public async Task Neu_aufbauen_schreibt_gesicherte_Serien_Verknuepfungen_auf_die_neue_Serie_um()
    {
        var ids = await IdsAsync();
        var series = await AddSeriesAsync([(ids[0], SeriesItemOrigin.Detected), (ids[1], SeriesItemOrigin.Detected), (ids[2], SeriesItemOrigin.Added)]);
        using var ops = _fx.CreateFileOperationService(new FakeRecycleBin { DeleteFiles = true });
        await ops.RecycleAsync([ids[2]]); // sichert Art 8 → Serie; die Serie hat danach keine Handarbeit mehr

        await _fx.CreateScanService().ScanAsync(_libraryId, ScanMode.ClearAndRescan, null, CancellationToken.None);

        await using var check = _fx.CreateContext();
        var carried = await check.PhotoSeries.AsNoTracking().SingleAsync();
        carried.Id.Should().NotBe(series);
        var undo = await check.FileLinkUndo.AsNoTracking().SingleAsync();
        (undo.Kind, undo.TargetId).Should().Be((FileLinkKind.SeriesAdded, carried.Id), "die Sicherung zeigt auf die mitgetragene Serie, nie auf eine fremde");
    }
}
