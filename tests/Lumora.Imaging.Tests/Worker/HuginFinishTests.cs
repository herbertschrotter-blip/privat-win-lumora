using OpenCvSharp;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Tests.Synthetic;
using Lumora.Imaging.Worker;

namespace Lumora.Imaging.Tests.Worker;

/// <summary>
/// Hilfsprozess für „Mit Hugin rechnen“ (Stufe 3 Teil C): Vorbereiten (Quellen aufrecht, sRGB, als TIFF mit ASCII-Namen, Tonwert-Statistik)
/// und Fertigstellen eines Hugin-Panoramas (RGBA-TIFF mit Deckung): gerade Kanten ohne ungedecktes Pixel, Lücken füllen, Kugel als
/// Horizontstreifen höchstens 80° hoch, 2 : 1 mit gefülltem Zenit/Nadir, Prüfung mit den Problemen der Ausrichtung, 16 bit bleibt 16 bit.
/// </summary>
[Collection(SoloTestCollection.Name)]
public sealed class HuginFinishTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Lumora.Imaging.Tests", "finish-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private Task<ImagingWorkerProcess> StartAsync() => ImagingWorkerProcess.StartAsync(ImagingWorkerProcessTests.Options(), Path.Combine(_dir, "temp"), 2);

    /// <summary>Panorama mit Deckung nur innerhalb eines schiefen Bandes (wie eine leicht gekippte Kette) als RGBA-TIFF.</summary>
    private string Pano(int w, int h, bool sixteen, Func<int, int, bool> covered, string name = "pano.tif")
    {
        using var scene = new SyntheticScene(seed: 3, width: Math.Max(1024, w));
        using var color = new Mat();
        Cv2.Resize(scene.World, color, new Size(w, h));
        using var alpha = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                if (covered(x, y))
                {
                    alpha.Set(y, x, (byte)255);
                }
            }
        }

        using var bgra = new Mat();
        Cv2.Merge([color.ExtractChannel(0), color.ExtractChannel(1), color.ExtractChannel(2), alpha], bgra);
        using var final = new Mat();
        if (sixteen)
        {
            bgra.ConvertTo(final, MatType.CV_16UC4, 257);
        }
        else
        {
            bgra.CopyTo(final);
        }

        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, name);
        Cv2.ImEncode(".tif", final, out var bytes);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public async Task Vorbereiten_schreibt_aufrechte_TIFF_mit_ASCII_Namen_und_Tonwert_Statistik()
    {
        using var scene = new SyntheticScene(seed: 9);
        var src = Path.Combine(_dir, "Quellen Ü 😀");
        Directory.CreateDirectory(src);
        var specs = new List<SourceSpec>();
        for (var i = 0; i < 2; i++)
        {
            using var v = scene.Render(i * 30, 0, 700, 800, 600);
            specs.Add(new SourceSpec { Path = SyntheticScene.Save(v, Path.Combine(src, $"ä{i}.jpg")), Index = i, Focal35 = 30 });
        }

        await using var worker = await StartAsync();
        var outDir = Path.Combine(_dir, "work");
        var prepared = await worker.RunAsync<PrepareResult>(id => new PrepareRequest { Id = id, Sources = specs, DecodeEdge = 400, OutputDir = outDir }, null, CancellationToken.None);

        prepared.Sources.Select(s => s.FileName).Should().Equal("src000.tif", "src001.tif");
        prepared.Sources[0].Width.Should().Be(400);
        prepared.Sources[0].FullWidth.Should().Be(800);
        prepared.Sources[0].Focal35.Should().Be(30);
        prepared.Tone!.Cdf.Should().HaveCount(256);
        using var tif = Cv2.ImDecode(File.ReadAllBytes(Path.Combine(outDir, "src001.tif")), ImreadModes.Unchanged);
        (tif.Width, tif.Height, tif.Channels()).Should().Be((400, 300, 3));
    }

    [Fact]
    public async Task Gerade_Kanten_schneiden_nur_Gedecktes_aus_und_pruefen_Hoehe_und_Probleme()
    {
        // gedeckt: Band von 20 % bis 80 % der Höhe, links und rechts 5 % frei
        var input = Pano(1200, 500, sixteen: true, (x, y) => x > 60 && x < 1140 && y > 100 && y < 400);
        await using var worker = await StartAsync();
        var output = Path.Combine(_dir, "ergebnis.tif");
        var frame = Path.Combine(_dir, "rahmen.jpg");

        var r = await worker.RunAsync<ComposeResult>(id => new FinishRequest
        {
            Id = id,
            InputPath = input,
            OutputPath = output,
            Settings = new ComposeSpec { Projection = WireProjection.Cylindrical, Crop = WireCrop.Straight, ColorBoost = 100, ToneMatch = 0.75 },
            Projection = WireProjection.Cylindrical,
            ImageExtentPx = 400,
            Scale = 0.5,
            FramePath = frame,
            Format = WireOutputFormat.Tiff16,
            AlignmentProblems = ["residual"],
            UsedImages = 5,
            TotalImages = 5,
            Bits = 16,
        }, null, CancellationToken.None);

        r.Width.Should().BeInRange(1060, 1080);
        r.Height.Should().BeInRange(280, 300);
        (r.FullWidth, r.FullHeight).Should().Be(((int)Math.Round(r.Width / 0.5), (int)Math.Round(r.Height / 0.5)));
        r.Check.UncoveredPixels.Should().Be(0);
        r.Check.Passed.Should().BeFalse("das Problem der Ausrichtung zählt mit");
        r.Check.Problems.Should().Equal("residual");
        r.Check.CropHeightFraction.Should().BeApproximately(r.Height / 400.0, 0.01);
        r.Bits.Should().Be(16);
        r.Frame!.CropWidth.Should().Be(r.Width);
        File.Exists(frame).Should().BeTrue();
        using var tif = Cv2.ImDecode(File.ReadAllBytes(output), ImreadModes.Unchanged);
        (tif.Depth(), tif.Channels()).Should().Be((MatType.CV_16U, 3));
        File.Exists(input).Should().BeTrue("ohne DeleteInput bleibt die Eingabe (Vorschau: neu fertigstellen)");
    }

    [Fact]
    public async Task Zu_niedriger_Zuschnitt_wird_gemeldet()
    {
        var input = Pano(800, 400, sixteen: false, (x, y) => y > 150 + x / 8 && y < 250 + x / 8);
        await using var worker = await StartAsync();

        var r = await worker.RunAsync<ComposeResult>(id => new FinishRequest
        {
            Id = id,
            InputPath = input,
            OutputPath = Path.Combine(_dir, "e.jpg"),
            Settings = new ComposeSpec { Crop = WireCrop.Straight },
            ImageExtentPx = 300,
            DeleteInput = true,
        }, null, CancellationToken.None);

        r.Check.Problems.Should().Contain("crop-height");
        File.Exists(input).Should().BeFalse("beim Rendern wird die große Eingabe gleich gelöscht");
    }

    [Fact]
    public async Task Kugel_als_Streifen_hoechstens_80_Grad_und_als_2_zu_1_mit_gefuellten_Polen()
    {
        // 360° × 180° (2000 × 1000 = 5,56 px/°): gedeckt von +60° bis −70°
        var input = Pano(2000, 1000, sixteen: false, (x, y) => y > 167 && y < 889, "kugel.tif");
        await using var worker = await StartAsync();

        var band = await worker.RunAsync<ComposeResult>(id => new FinishRequest
        {
            Id = id,
            InputPath = input,
            OutputPath = Path.Combine(_dir, "streifen.jpg"),
            Settings = new ComposeSpec { Projection = WireProjection.Spherical360, Crop = WireCrop.Straight },
            Projection = WireProjection.Spherical360,
            Wraps = true,
            HorizonRow = 500,
            PixelsPerDegree = 2000 / 360.0,
            ImageExtentPx = 300,
        }, null, CancellationToken.None);
        band.Width.Should().Be(2000);
        band.Height.Should().BeInRange(440, 446, "80° Streifen");
        band.Notes.Should().Contain("band:80");

        var full = await worker.RunAsync<ComposeResult>(id => new FinishRequest
        {
            Id = id,
            InputPath = input,
            OutputPath = Path.Combine(_dir, "rundum.jpg"),
            Settings = new ComposeSpec { Projection = WireProjection.Spherical360, SphereForm = WireSphereForm.Full },
            Projection = WireProjection.Spherical360,
            Wraps = true,
            FullSphere = true,
        }, null, CancellationToken.None);
        (full.Width, full.Height).Should().Be((2000, 1000));
        full.Check.UncoveredPixels.Should().BeGreaterThan(0, "Zenit und Nadir waren offen");
        using var img = Cv2.ImDecode(File.ReadAllBytes(full.OutputPath), ImreadModes.Color);
        using var top = new Mat(img, new Rect(0, 0, 2000, 20));
        Cv2.Mean(top).Val0.Should().BeGreaterThan(10, "der Zenit ist gefüllt, nicht schwarz");
    }

    [Fact]
    public void Streifen_bleibt_bei_niedrigem_Band_unveraendert()
    {
        var request = new FinishRequest
        {
            InputPath = "x",
            OutputPath = "y",
            Settings = new ComposeSpec(),
            Wraps = true,
            HorizonRow = 500,
            PixelsPerDegree = 10,
        };
        var notes = new List<string>();
        PanoramaJobs.LimitBand(new Rect(0, 300, 3600, 500), request, notes).Should().Be(new Rect(0, 300, 3600, 500));
        notes.Should().BeEmpty();
        // 1 200 Zeilen (120°), Horizont 600 unter dem Beginn → bei 42 % des 800-Zeilen-Streifens
        var limited = PanoramaJobs.LimitBand(new Rect(0, 100, 3600, 1200), request with { HorizonRow = 700 }, notes);
        limited.Height.Should().Be(800);
        limited.Y.Should().Be(700 - 336);
    }
}
