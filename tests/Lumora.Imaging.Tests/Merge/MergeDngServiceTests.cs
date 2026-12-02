using System.Text;
using System.Windows.Media.Imaging;
using Microsoft.EntityFrameworkCore;
using OpenCvSharp;
using Lumora.Domain.Entities;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Merge.Panorama;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Series;
using Lumora.Imaging.Tests.Synthetic;
using Lumora.Imaging.Tests.Worker;
using Lumora.Imaging.Worker;
using Lumora.Services.Activity;
using Lumora.Services.Background;
using Lumora.Services.Enhance;
using Lumora.Services.Metadata;
using Lumora.Services.Operations;
using Lumora.Tests.Enhance;
using Lumora.Tests.Fixtures;

namespace Lumora.Imaging.Tests.Merge;

/// <summary>
/// Stufe 3 Teil A auf Dienst-Ebene (ADR-0078, Nachtrag 0.5.56) mit zur Laufzeit geschriebenen DNG: Auswahl nur aus DNG (wie die
/// Drohnen-Ordner) → eigene 16-bit-Entwicklung, Vorschau, Größenwahl, Speichern als TIFF 16 bit mit EXIF/GPS/XMP und sRGB-Profil,
/// Rückgängig; Quelle Automatisch/JPEG/RAW bei Fotos mit beiden Fassungen; Ein-Klick und Stapel mit einer DNG-Serie; LaMa-Ersatz beim
/// Füllen. Echter Hilfsprozess.
/// </summary>
public sealed class MergeDngServiceTests : IAsyncLifetime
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

    private MergeService Service(IMergeInpainter? inpainter = null)
    {
        var storage = new TestStoragePaths(Path.Combine(_fx.RootDir, "appdata"));
        var host = new ImagingWorkerHost(storage, ImagingWorkerProcessTests.Options());
        return new MergeService(_fx.ContextFactory, host, new WorkerPanoramaStitcher(host), _ops, new MergeSettingsStore(_fx.ContextFactory), storage,
            null, _activities, _foreground, _fx.Messenger, inpainter: inpainter);
    }

    /// <summary>
    /// Fünf überlappende Ansichten in <paramref name="folder"/>: als DNG (<paramref name="dng"/>) und/oder JPEG mit gleichem Namensstamm;
    /// die dritte DNG trägt GPS samt Höhe. Liefert die FileIds (DNG zuerst, sonst JPEG) nach Aufnahmezeit.
    /// </summary>
    private async Task<(List<int> Dng, List<int> Jpeg)> SeedAsync(string folder, bool dng = true, bool jpeg = false, int seed = 31, Func<int, SyntheticDng.Options, SyntheticDng.Options>? tweak = null,
        (double Yaw, double Pitch)[]? poses = null)
    {
        using var scene = new SyntheticScene(seed: seed);
        var dir = Path.Combine(_fx.LibraryRoot, folder);
        Directory.CreateDirectory(dir);
        poses ??= [(-60, 0), (-30, 0), (0, 0), (30, 0), (60, 0)];
        for (var i = 0; i < poses.Length; i++)
        {
            using var view = scene.Render(poses[i].Yaw, poses[i].Pitch, 700, 800, 600, rollDeg: poses[i].Pitch != 0 ? (i % 2 == 0 ? 2 : -2) : 0);
            if (dng)
            {
                var o = new SyntheticDng.Options { DateTime = $"2024:07:12 10:15:{30 + i:00}", Gps = i == 2 ? (47.5, 13.5, 2100) : null };
                SyntheticDng.Write(Path.Combine(dir, $"v{i:00}.dng"), view, tweak?.Invoke(i, o) ?? o);
            }

            if (jpeg)
            {
                Cv2.ImEncode(".jpg", view, out var bytes, [(int)ImwriteFlags.JpegQuality, 92]);
                File.WriteAllBytes(Path.Combine(dir, $"v{i:00}.jpg"), bytes);
            }
        }

        if (await IsEmptyAsync())
        {
            await _fx.ScanAsync(_libraryId);
        }
        else
        {
            await _fx.CreateScanService().ScanAsync(_libraryId, Lumora.Services.Scanning.ScanMode.Incremental, null, CancellationToken.None);
        }

        await using var ctx = _fx.CreateContext();
        var files = await ctx.Files.Join(ctx.Folders, f => f.FolderId, d => d.Id, (f, d) => new { f, d }).Where(x => x.d.Path == dir).Select(x => x.f).ToListAsync();
        foreach (var f in files)
        {
            var i = int.Parse(f.Name.AsSpan(1, 2));
            f.CapturedAt = new DateTime(2024, 7, 12, 8, 15, 30 + i, DateTimeKind.Utc);
            f.CapturedAtSource = CaptureDateSource.Exif;
            f.CameraModel = "TestCam TC-DNG";
            if (i == 2 && f.Extension.Equals(".dng", StringComparison.OrdinalIgnoreCase))
            {
                (f.Latitude, f.Longitude, f.GeoSource, f.GeoAccuracy) = (47.5, 13.5, GeoSource.Exif, GeoAccuracy.Exact);
            }
        }

        await ctx.SaveChangesAsync();
        List<int> Ids(string ext) => files.Where(f => f.Extension.Equals(ext, StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Name).Select(f => f.Id).ToList();
        return (Ids(".dng"), Ids(".jpg"));
    }

    private async Task<bool> IsEmptyAsync()
    {
        await using var ctx = _fx.CreateContext();
        return !await ctx.Files.AnyAsync();
    }

    [Fact]
    public async Task DNG_Auswahl_ergibt_16_bit_TIFF_mit_Metadaten_Profil_und_Rueckgaengig()
    {
        var (ids, _) = await SeedAsync("100_0001");
        ids.Should().HaveCount(5);
        var service = Service();
        var analysis = await service.AnalyzeAsync(ids, MergeSourceChoice.Auto);
        analysis.Sources.Should().OnlyContain(s => s.IsUsable && s.Decode == MergeSourceDecode.Dng16);
        analysis.Source!.Resolved.Should().Be(MergeSourceChoice.Raw);
        analysis.Source.Reason.Code.Should().Be("source:raw-only");
        analysis.Notes.Should().Contain(n => n.Code == "raw-dng:5");

        await using var session = service.OpenPreviewSession(new MergeRequest(ids, Options: new MergeOptions(Projection: PanoramaProjection.Cylindrical)));
        var preview = await session.StartAsync();
        preview.CanSave.Should().BeTrue(string.Join(" ", preview.Quality.Problems.Select(p => p.Text)));
        preview.RenderBits.Should().Be(16);
        session.SourceReports.Should().HaveCount(5).And.OnlyContain(r => r.Decode == MergeSourceDecode.Dng16 && r.Bits == 16 && r.Width == 796);

        var estimate = session.Estimate(MergeOutputFormat.Tiff16, MergeSize.Full);
        estimate.Bits.Should().Be(16);
        estimate.Sizes.Should().HaveCount(3);
        estimate.Sizes!.Single(s => s.Size == MergeSize.Full).Feasible.Should().BeTrue();
        estimate.Sizes!.Where(s => s.Size != MergeSize.Full).Should().OnlyContain(s => s.SameAsFull, "das Panorama ist kleiner als 8K");
        estimate.DiskBytes.Should().BeGreaterThan(estimate.Width * (long)estimate.Height * 6 - 1);

        var result = await session.SaveAsync(new MergeSaveOptions(Format: MergeOutputFormat.Tiff16));

        result.Success.Should().BeTrue(result.Error);
        (result.Format, result.Bits).Should().Be((MergeOutputFormat.Tiff16, 16));
        result.Path.Should().Be(Path.Combine(_fx.LibraryRoot, "100_0001", "v00_panorama.tif"));
        var row = (await _fx.FindFileByIdAsync(result.ResultFileId))!;
        (row.Width, row.Height).Should().Be((result.Width, result.Height));
        (row.Latitude, row.GeoAccuracy).Should().Be((47.5, GeoAccuracy.Exact));
        // Datei: Zeit der ersten Quelle (Wanduhr), GPS ganz aus der DNG-Ortsquelle (Höhe, GPS-Zeit), XMP, Profil — Bilddaten lesbar
        MediaDateReader.Read(result.Path!)!.Value.Local.Should().Be(new DateTime(2024, 7, 12, 10, 15, 30));
        var gps = ExifGpsDetailsReader.Read(result.Path!)!.Value;
        gps.HasAltitude.Should().BeTrue("das ganze GPS-Verzeichnis der DNG-Ortsquelle");
        MediaGpsReader.Read(result.Path!)!.Value.Coordinate.Latitude.Should().BeApproximately(47.5, 1e-4);
        var text = Encoding.ASCII.GetString(File.ReadAllBytes(result.Path!).AsSpan(^20_000..));
        text.Should().Contain("CreatorTool=\"Lumora\"").And.Contain("lumora:SourceCount=\"5\"");
        using (var fs = File.OpenRead(result.Path!))
        {
            var frame = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            frame.Format.BitsPerPixel.Should().Be(48);
            frame.ColorContexts.Should().NotBeEmpty();
            (frame.PixelWidth, frame.PixelHeight).Should().Be((result.Width, result.Height));
        }

        await using (var ctx = _fx.CreateContext())
        {
            var recipe = MergeRecipe.FromJson((await ctx.MergedPhotos.AsNoTracking().SingleAsync()).RecipeJson)!;
            recipe.Development.Should().NotBeNull("gleiche Farbe bei „Neu berechnen…“");
            (recipe.Format, recipe.Size).Should().Be((MergeOutputFormat.Tiff16, MergeSize.Full));
        }

        var entry = _activities.GetOverview().Recent.First(r => r.Kind == ActivityKind.Merge);
        (await _activities.UndoAsync(entry.Id)).Should().Contain("Papierkorb");
        File.Exists(result.Path).Should().BeFalse();
    }

    [Fact]
    public async Task Quelle_Automatisch_JPEG_RAW_bei_Fotos_mit_beiden_Fassungen()
    {
        var (dngs, jpegs) = await SeedAsync("Paare", dng: true, jpeg: true, seed: 7);
        var service = Service();

        var auto = await service.AnalyzeAsync(jpegs, MergeSourceChoice.Auto);
        auto.Source!.Resolved.Should().Be(MergeSourceChoice.Raw, "alle fünf haben ein unterstütztes DNG");
        auto.Sources.Select(s => s.FileId).Should().Equal(dngs);
        auto.Sources.Should().OnlyContain(s => s.Decode == MergeSourceDecode.Dng16 && s.JpegFileId != null && s.RawFileId == s.FileId);
        (await service.AnalyzeAsync(jpegs.Concat(dngs).ToList(), MergeSourceChoice.Auto)).Sources.Should().HaveCount(5, "JPEG und DNG desselben Fotos zählen einmal");

        var jpegChoice = await service.AnalyzeAsync(dngs, MergeSourceChoice.Jpeg);
        jpegChoice.Sources.Select(s => s.FileId).Should().Equal(jpegs);
        jpegChoice.Sources.Should().OnlyContain(s => s.Decode == MergeSourceDecode.Standard && s.ReplacesRawFileId != null);
        jpegChoice.Notes.Should().Contain(n => n.Code == "raw-replaced:5");

        // eine DNG-Variante ohne eigene Entwicklung → Automatisch nimmt JPEG für alle (sonst sprängen Farbe und Genauigkeit)
        var unsupported = Path.Combine(_fx.LibraryRoot, "Paare", "v04.dng");
        using (var view = new SyntheticScene(seed: 7).Render(60, 0, 700, 800, 600))
        {
            SyntheticDng.Write(unsupported, view, new SyntheticDng.Options { Compression = 7 });
        }

        var mixed = await service.AnalyzeAsync(jpegs, MergeSourceChoice.Auto);
        mixed.Source!.Resolved.Should().Be(MergeSourceChoice.Jpeg);
        mixed.Source.Reason.Code.Should().Be("source:auto-jpeg");
        mixed.Sources.Should().OnlyContain(s => s.Decode == MergeSourceDecode.Standard);
        var raw = await service.AnalyzeAsync(jpegs, MergeSourceChoice.Raw);
        raw.Sources.Count(s => s.Decode == MergeSourceDecode.Dng16).Should().Be(4);
        raw.Sources.Single(s => s.FileId == dngs[4]).Should().Match<MergeSourceInfo>(s => s.Decode == MergeSourceDecode.RawCodec8 && s.RawReason == "compression:7");

        // in der Sitzung: JPEG → Automatisch liest andere Dateien und richtet neu aus
        File.Delete(unsupported);
        using (var view = new SyntheticScene(seed: 7).Render(60, 0, 700, 800, 600))
        {
            SyntheticDng.Write(unsupported, view, new SyntheticDng.Options { DateTime = "2024:07:12 10:15:34" });
        }

        await using var session = service.OpenPreviewSession(new MergeRequest(jpegs, Options: new MergeOptions(Projection: PanoramaProjection.Cylindrical, Source: MergeSourceChoice.Jpeg)));
        var steps = new List<WorkerStep>();
        session.ProgressChanged += p => steps.Add(p.Step);
        var first = await session.StartAsync();
        first.RenderBits.Should().Be(8);
        session.SourceReports.Should().OnlyContain(r => r.Decode == MergeSourceDecode.Standard);
        steps.Clear();
        var second = await session.UpdateAsync(session.Options with { Source = MergeSourceChoice.Auto });
        steps.Should().Contain(WorkerStep.Load, "andere Dateien: neu lesen und ausrichten");
        second.RenderBits.Should().Be(16);
        session.Analysis!.Source!.Resolved.Should().Be(MergeSourceChoice.Raw);
        session.SourceReports.Select(r => r.FileId).Should().Equal(dngs);
    }

    [Fact]
    public async Task Quelle_Automatisch_zaehlt_nur_nutzbare_Fotos_und_nimmt_bei_DNG_nur_in_OneDrive_das_lokale_JPEG()
    {
        var (dngs, jpegs) = await SeedAsync("Paare2", dng: true, jpeg: true, seed: 11);
        var dir = Path.Combine(_fx.LibraryRoot, "Paare2");
        var service = Service();

        // S7: ein weiteres Foto, das fehlt (nur im Katalog), ändert „alle haben ein DNG“ nicht — bis 0.5.58 kippte Automatisch auf JPEG
        using (var view = new SyntheticScene(seed: 11).Render(90, 0, 700, 800, 600))
        {
            Cv2.ImEncode(".jpg", view, out var bytes);
            File.WriteAllBytes(Path.Combine(dir, "v05.jpg"), bytes);
        }

        await _fx.CreateScanService().ScanAsync(_libraryId, Lumora.Services.Scanning.ScanMode.Incremental, null, CancellationToken.None);
        int extra;
        await using (var ctx = _fx.CreateContext())
        {
            extra = await ctx.Files.Where(f => f.Name == "v05.jpg").Select(f => f.Id).SingleAsync();
        }

        File.Delete(Path.Combine(dir, "v05.jpg"));
        var auto = await service.AnalyzeAsync([.. jpegs, extra], MergeSourceChoice.Auto);
        auto.Source!.Resolved.Should().Be(MergeSourceChoice.Raw, "das fehlende Foto zählt nicht mit");
        auto.Source.Photos.Should().Be(5);

        // S1: ein DNG nur in OneDrive (Platzhalter), das JPEG daneben lokal → Automatisch nimmt die JPEG, nichts muss geladen werden
        var online = Path.Combine(dir, "v01.dng");
        File.SetAttributes(online, FileAttributes.Offline);
        try
        {
            var a = await service.AnalyzeAsync(jpegs, MergeSourceChoice.Auto);
            a.Source!.Resolved.Should().Be(MergeSourceChoice.Jpeg);
            a.Source.Reason.Code.Should().Be("source:auto-jpeg-online");
            a.OnlineOnlyCount.Should().Be(0, "kein Download nötig");
            a.Sources.Should().OnlyContain(s => s.Decode == MergeSourceDecode.Standard);

            // RAW ausdrücklich gewählt: das Fenster fragt (1 Foto nur in OneDrive); ohne Zustimmung (Sitzung, Stapel) nimmt das Foto sein JPEG
            var asked = await service.AnalyzeAsync(jpegs, MergeSourceChoice.Raw);
            asked.OnlineOnlyCount.Should().Be(1);
            var withoutDownload = await service.AnalyzeAsync(jpegs, MergeSourceChoice.Raw, rawOnlineAllowed: false, CancellationToken.None);
            withoutDownload.OnlineOnlyCount.Should().Be(0);
            withoutDownload.Sources.Should().HaveCount(5);
            withoutDownload.Sources.Single(s => s.JpegFileId == jpegs[1]).FileId.Should().Be(jpegs[1], "lokales JPEG statt ausgelassen");
        }
        finally
        {
            File.SetAttributes(online, FileAttributes.Normal);
        }

        // S1: ein fehlendes DNG ist nicht lesbar — das Foto kommt aus seinem JPEG, auch bei „RAW“
        File.Delete(Path.Combine(dir, "v03.dng"));
        var missing = await service.AnalyzeAsync(jpegs, MergeSourceChoice.Raw);
        missing.Sources.Should().HaveCount(5);
        missing.Sources.Single(s => s.JpegFileId == jpegs[3]).FileId.Should().Be(jpegs[3]);
        (await service.AnalyzeAsync(jpegs, MergeSourceChoice.Auto)).Source!.Resolved.Should().Be(MergeSourceChoice.Jpeg);
    }

    [Fact]
    public async Task RAW_und_TIFF_desselben_Stamms_sind_ein_Foto()
    {
        // S6: RAW + HEIC/HEIF/TIFF/PNG wurden zwei Fotos (jede Aufnahme doppelt); jetzt ist jede lesbare Nicht-RAW-Fassung die Begleitfassung
        var (dngs, _) = await SeedAsync("RawTiff", dng: true, jpeg: false, seed: 13);
        var dir = Path.Combine(_fx.LibraryRoot, "RawTiff");
        for (var i = 0; i < 5; i++)
        {
            using var view = new SyntheticScene(seed: 13).Render(-60 + 30 * i, 0, 700, 800, 600);
            Cv2.ImEncode(".tif", view, out var bytes);
            File.WriteAllBytes(Path.Combine(dir, $"v{i:00}.tif"), bytes);
        }

        await _fx.CreateScanService().ScanAsync(_libraryId, Lumora.Services.Scanning.ScanMode.Incremental, null, CancellationToken.None);
        List<int> tiffs;
        await using (var ctx = _fx.CreateContext())
        {
            tiffs = await ctx.Files.Where(f => f.Extension == ".tif" && f.Name.StartsWith("v0")).OrderBy(f => f.Name).Select(f => f.Id).ToListAsync();
        }

        tiffs.Should().HaveCount(5);
        var service = Service();
        var both = await service.AnalyzeAsync([.. dngs, .. tiffs], MergeSourceChoice.Auto);
        both.Sources.Should().HaveCount(5, "DNG und TIFF desselben Stamms sind ein Foto");
        var asJpeg = await service.AnalyzeAsync(dngs, MergeSourceChoice.Jpeg);
        asJpeg.Sources.Select(s => s.FileId).Should().BeEquivalentTo(tiffs, "die Begleitfassung kommt aus dem Katalog");
    }

    [Fact]
    public async Task Ein_DNG_gehoert_nur_zu_einem_Foto_auch_wenn_JPEG_und_TIFF_desselben_Stamms_gewaehlt_sind()
    {
        // Review 0.5.59: seit S6 sind auch TIFF/HEIC Begleitfassungen — JPEG und TIFF desselben Stamms gewählt bekamen beide dasselbe DNG
        var (dngs, jpegs) = await SeedAsync("RawJpgTif", dng: true, jpeg: true, seed: 17);
        var dir = Path.Combine(_fx.LibraryRoot, "RawJpgTif");
        for (var i = 0; i < 5; i++)
        {
            using var view = new SyntheticScene(seed: 17).Render(-60 + 30 * i, 0, 700, 800, 600);
            Cv2.ImEncode(".tif", view, out var bytes);
            File.WriteAllBytes(Path.Combine(dir, $"v{i:00}.tif"), bytes);
        }

        await _fx.CreateScanService().ScanAsync(_libraryId, Lumora.Services.Scanning.ScanMode.Incremental, null, CancellationToken.None);
        List<int> tiffs;
        await using (var ctx = _fx.CreateContext())
        {
            tiffs = await ctx.Files.Where(f => f.Extension == ".tif" && f.FolderId == ctx.Files.First(x => x.Id == jpegs[0]).FolderId).Select(f => f.Id).ToListAsync();
        }

        tiffs.Should().HaveCount(5);
        var analysis = await Service().AnalyzeAsync([.. jpegs, .. tiffs], MergeSourceChoice.Raw);
        analysis.Sources.Select(s => s.FileId).Should().OnlyHaveUniqueItems();
        analysis.Sources.Count(s => dngs.Contains(s.FileId)).Should().Be(5, "jedes DNG genau einmal");
    }

    private async Task<int> SeriesAsync(List<int> ids)
    {
        await using var ctx = _fx.CreateContext();
        var files = await ctx.Files.Where(f => ids.Contains(f.Id)).OrderBy(f => f.Name).ToListAsync();
        var series = new PhotoSeries
        {
            LibraryId = _libraryId,
            FolderId = files[0].FolderId,
            Kind = SeriesKind.Panorama,
            SuggestedMethod = MergeMethod.Panorama,
            SuggestedProjection = PanoramaProjection.Cylindrical,
            Confidence = 0.8,
            ReasonsJson = "[\"dji-folder\"]",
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
    public async Task Ein_Klick_und_Stapel_fuegen_DNG_Serien_zusammen()
    {
        var (first, _) = await SeedAsync("100_0010", seed: 11);
        var (second, _) = await SeedAsync("100_0011", seed: 12);
        var oneClickId = await SeriesAsync(first);
        var stackId = await SeriesAsync(second);
        await using var merge = Service();
        var settings = new SeriesSettingsStore(_fx.ContextFactory);
        var series = new SeriesService(_fx.ContextFactory, settings, null, _fx.Messenger);

        // Ein-Klick: Auftrag aus der Serie → Vorschau → Speichern (Quelle Automatisch = RAW, JPEG Q92, volle Größe)
        var request = (await series.CreateMergeRequestAsync(oneClickId))!;
        await using (var session = merge.OpenPreviewSession(request))
        {
            var preview = await session.StartAsync();
            preview.RenderBits.Should().Be(16);
            var saved = await session.SaveAsync();
            saved.Success.Should().BeTrue(saved.Error);
            (saved.Format, saved.Bits).Should().Be((MergeOutputFormat.Jpeg, 16));
            saved.Path.Should().EndWith("v00_panorama.jpg");
        }

        (await series.GetAsync(oneClickId))!.IsMerged.Should().BeTrue();

        // Stapel nebenbei mit der zweiten DNG-Serie — der Plan nennt „aus RAW“ (Stufe 3 Teil B), der Lauf schreibt TIFF 16 bit
        var batch = new SeriesBatchMerge(series, merge, settings, _ops, _activities, _foreground);
        var plan = await batch.PlanAsync([stackId]);
        (plan.FromRaw, plan.FromDng16, plan.Source, plan.Format).Should().Be((1, 1, MergeSourceChoice.Auto, MergeOutputFormat.Jpeg));
        var result = await batch.RunAsync(new SeriesBatchRequest([stackId], Background: true, Format: MergeOutputFormat.Tiff16));
        result.Skipped.Should().BeEmpty(string.Join(" ", result.Skipped.Select(s => s.Reason)));
        result.Saved.Should().ContainSingle();
        await using var ctx = _fx.CreateContext();
        var recipes = await ctx.MergedPhotos.AsNoTracking().OrderBy(m => m.FileId).Select(m => m.RecipeJson).ToListAsync();
        recipes.Select(MergeRecipe.FromJson).Should().HaveCount(2).And.OnlyContain(r => r!.Development != null && r.Bits == 16 && r.RawSources > 0);
        MergeRecipe.FromJson(recipes[^1])!.Format.Should().Be(MergeOutputFormat.Tiff16, "das Format aus dem Stapel-Dialog");
        (await ctx.Files.AsNoTracking().SingleAsync(f => f.Id == result.Saved[0].ResultFileId)).Name.Should().EndWith("_panorama.tif");
    }

    /// <summary>Ersatz für LaMa: füllt jede Maske mit Magenta.</summary>
    private sealed class MagentaInpainter : IMergeInpainter
    {
        public List<FillPatch> Seen { get; } = [];

        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

        public Task<IReadOnlyList<int>> FillAsync(IReadOnlyList<FillPatch> patches, CancellationToken ct = default)
        {
            Seen.AddRange(patches);
            foreach (var p in patches)
            {
                using var img = Cv2.ImRead(p.ImagePath);
                using var mask = Cv2.ImRead(p.MaskPath, ImreadModes.Grayscale);
                img.SetTo(new Scalar(200, 40, 200), mask);
                Cv2.ImWrite(p.OutputPath, img);
            }

            return Task.FromResult<IReadOnlyList<int>>(patches.Select(p => p.Id).ToList());
        }
    }

    [Fact]
    public async Task Luecken_fuellen_nutzt_LaMa_wenn_geladen_und_sonst_OpenCV()
    {
        // welliger Schwenk: oben und unten bleiben Lücken, die „Lücken füllen“ füllt
        var (ids, _) = await SeedAsync("Wellig", seed: 5, poses: [(-64, 4), (-40, -3), (-16, 4), (8, -4), (32, 3)]);
        var lama = new MagentaInpainter();
        await using var service = Service(lama);
        await using var session = service.OpenPreviewSession(new MergeRequest(ids, Options: new MergeOptions(Projection: PanoramaProjection.Cylindrical, Crop: MergeCrop.Fill)));
        (await session.StartAsync()).CanSave.Should().BeTrue();

        var withModel = await session.SaveAsync();
        withModel.Success.Should().BeTrue(withModel.Error);
        lama.Seen.Should().NotBeEmpty().And.OnlyContain(p => p.Kind == "edge");
        withModel.Notes.Should().Contain(n => n.Code.StartsWith("fill:external:", StringComparison.Ordinal));
        Directory.EnumerateDirectories(Path.Combine(_fx.RootDir, "appdata", "temp", "merge"), "*.fill", SearchOption.AllDirectories).Should().BeEmpty("Ausschnitte werden weggeräumt");
        using (var img = Cv2.ImRead(withModel.Path!))
        {
            using var magenta = new Mat();
            Cv2.InRange(img, new Scalar(170, 0, 170), new Scalar(255, 90, 255), magenta);
            Cv2.CountNonZero(magenta).Should().BeGreaterThan(100, "die Lücken kommen aus dem Ersatz-Modell");
        }

        var before = lama.Seen.Count;
        var without = await session.SaveAsync(new MergeSaveOptions(UseInpaintModel: false));
        without.Success.Should().BeTrue(without.Error);
        without.Notes.Should().NotContain(n => n.Code.StartsWith("fill:external:", StringComparison.Ordinal));
        lama.Seen.Should().HaveCount(before, "abgewählt: nur OpenCV im Hilfsprozess");
    }

    [Fact]
    public async Task EnhanceMergeInpainter_fuellt_ueber_den_ONNX_Weg_von_Foto_verbessern()
    {
        var dir = Path.Combine(_fx.RootDir, "patches");
        Directory.CreateDirectory(dir);
        using (var img = new Mat(64, 96, MatType.CV_8UC3, new Scalar(30, 120, 200)))
        using (var mask = new Mat(64, 96, MatType.CV_8UC1, Scalar.All(0)))
        {
            mask.Rectangle(new Rect(0, 40, 96, 24), Scalar.All(255), -1);
            Cv2.ImWrite(Path.Combine(dir, "p.png"), img);
            Cv2.ImWrite(Path.Combine(dir, "m.png"), mask);
        }

        var model = Path.Combine(dir, "lama.onnx");
        File.WriteAllBytes(model, [0]);
        var engines = new FakeEngineFactory();
        var inpainter = new EnhanceMergeInpainter(new ReadyModel(model), engines, new CvCodec());
        (await inpainter.IsAvailableAsync()).Should().BeTrue();
        var done = await inpainter.FillAsync([new FillPatch { Id = 3, ImagePath = Path.Combine(dir, "p.png"), MaskPath = Path.Combine(dir, "m.png"), OutputPath = Path.Combine(dir, "o.png") }]);
        done.Should().Equal(3);
        File.Exists(Path.Combine(dir, "o.png")).Should().BeTrue();
        engines.Processed.Should().Equal(EnhanceTool.Erase);
        engines.Disposed.Should().Be(1, "Modell nach dem Füllen freigegeben");
        (await new EnhanceMergeInpainter(new ReadyModel(Path.Combine(dir, "fehlt.onnx")), engines, new CvCodec()).IsAvailableAsync()).Should().BeFalse("ohne Modelldatei nichts herunterladen, OpenCV füllt");
    }

    private sealed class ReadyModel(string path) : IEnhanceModelAccess
    {
        public Task<EnhanceModelState> GetStateAsync(EnhanceTool tool, CancellationToken ct) => Task.FromResult(EnhanceModelState.Ready);

        public string? GetModelPath(EnhanceTool tool) => path;
    }

    /// <summary>Codec über OpenCV (die echte Umsetzung lebt mit WIC im Wpf-Projekt).</summary>
    private sealed class CvCodec : IEnhanceImageCodec
    {
        public EnhanceImage Load(string path, int maxEdge)
        {
            using var bgr = Cv2.ImRead(path);
            using var rgb = new Mat();
            Cv2.CvtColor(bgr, rgb, ColorConversionCodes.BGR2RGB);
            var pixels = new byte[rgb.Width * rgb.Height * 3];
            System.Runtime.InteropServices.Marshal.Copy(rgb.Data, pixels, 0, pixels.Length);
            return new EnhanceImage(pixels, rgb.Width, rgb.Height);
        }

        public void SaveJpeg(EnhanceImage image, string path, int quality)
        {
            using var rgb = Mat.FromPixelData(image.Height, image.Width, MatType.CV_8UC3, image.Pixels);
            using var bgr = new Mat();
            Cv2.CvtColor(rgb, bgr, ColorConversionCodes.RGB2BGR);
            Cv2.ImEncode(".jpg", bgr, out var bytes);
            File.WriteAllBytes(path, bytes);
        }
    }
}
