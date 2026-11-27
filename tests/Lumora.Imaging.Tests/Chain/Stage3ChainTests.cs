using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Tests.Synthetic;
using Lumora.Imaging.Worker;
using Lumora.Imaging.Worker.Decoding;
using Lumora.Imaging.Worker.Output;
using Lumora.Imaging.Worker.Panorama;

namespace Lumora.Imaging.Tests.Chain;

/// <summary>
/// Stufe 3 in der Rechenkette (ADR-0078, Nachtrag 0.5.56): DNG-Quellen bleiben 16 bit bis zur Ausgabe (TIFF 16 bit mit sRGB-Profil,
/// JPEG 8 bit), TIFF-Grenze wählt die größte passende Stufe, mehrstufiges Füllen ohne harte Kanten (Rand und Pole des 2 : 1-Bilds),
/// Ausschnitte für LaMa werden ausgelagert und weich wieder eingesetzt (mit einem Ersatz statt des Modells).
/// </summary>
public sealed class Stage3ChainTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Lumora.Imaging.Tests", "s3-" + Guid.NewGuid().ToString("N"));

    public Stage3ChainTests()
    {
        Directory.CreateDirectory(_dir);
        WorkerThreads.Set(Math.Max(2, Environment.ProcessorCount / 2));
    }

    private static void NoProgress(WorkerStep step, int index, int count)
    {
    }

    /// <summary>Fünf überlappende Ansichten als DNG (Schwenk in 30°-Schritten).</summary>
    internal static List<SourceSpec> DngViews(string dir, int count = 5, int seed = 41)
    {
        using var scene = new SyntheticScene(seed: seed);
        var list = new List<SourceSpec>();
        for (var i = 0; i < count; i++)
        {
            using var view = scene.Render(-60 + i * 30, 0, 700, 800, 600);
            var path = Path.Combine(dir, $"v{i:00}.dng");
            SyntheticDng.Write(path, view, new SyntheticDng.Options { DateTime = $"2024:07:12 10:15:{30 + i:00}" });
            list.Add(new SourceSpec { Path = path, Index = i });
        }

        return list;
    }

    [Fact]
    public void DNG_Quellen_rendern_in_16_bit_als_TIFF_mit_sRGB_Profil_und_als_JPEG()
    {
        var specs = DngViews(_dir);
        using var jobs = new PanoramaJobs();
        var estimate = jobs.Estimate(new EstimateRequest { Sources = specs, DecodeEdge = 800 }, NoProgress, CancellationToken.None);
        estimate.Development.Should().NotBeNull("DNG-Quellen bekommen eine gemeinsame Entwicklung");
        estimate.Sources.Should().HaveCount(5).And.OnlyContain(s => s.Decoder == WireDecoder.Dng && s.Bits == 16 && s.Width == 796 && s.Height == 596);
        estimate.Alignment.Cameras.Should().HaveCount(5);

        var tiff = Path.Combine(_dir, "ergebnis.tif");
        var rendered = jobs.Render(new RenderRequest
        {
            Sources = specs,
            Alignment = estimate.Alignment,
            Development = estimate.Development,
            Settings = new ComposeSpec { Projection = WireProjection.Cylindrical, Scale = 1 },
            OutputPath = tiff,
            Format = WireOutputFormat.Tiff16,
            MaxEdge = WorkerLimits.MaxTiffEdge,
        }, NoProgress, CancellationToken.None);
        rendered.Check.Passed.Should().BeTrue(string.Join(",", rendered.Check.Problems));
        (rendered.Bits, rendered.Format).Should().Be((16, WireOutputFormat.Tiff16));
        File.Exists(tiff).Should().BeTrue();
        new FileInfo(tiff).Length.Should().BeGreaterThan(rendered.Width * (long)rendered.Height * 6);

        // WIC liest das TIFF (Vorschaubilder in Lumora): 48 bit RGB, sRGB-Profil eingebettet
        using (var fs = File.OpenRead(tiff))
        {
            var frame = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            (frame.PixelWidth, frame.PixelHeight).Should().Be((rendered.Width, rendered.Height));
            frame.Format.BitsPerPixel.Should().Be(48);
            frame.ColorContexts.Should().NotBeNull().And.NotBeEmpty();
            using var profile = frame.ColorContexts![0].OpenProfileStream();
            using var buffer = new MemoryStream();
            profile.CopyTo(buffer);
            IccProfile.IsSrgb(buffer.ToArray()).Should().BeTrue();
            // feine Stufen: eine Zeile im Himmel hat mehr als 256 verschiedene Werte im 16-bit-Ergebnis
            var stride = frame.PixelWidth * 6;
            var row = new byte[stride];
            frame.CopyPixels(new System.Windows.Int32Rect(0, frame.PixelHeight / 6, frame.PixelWidth, 1), row, stride, 0);
            var greens = Enumerable.Range(0, frame.PixelWidth).Select(x => BitConverter.ToUInt16(row, x * 6 + 2)).ToList();
            greens.Distinct().Count().Should().BeGreaterThan(256, "16 bit bis zur Ausgabe");
            greens.Should().Contain(v => v % 257 != 0, "keine nur hochgerechneten 8-bit-Werte");
        }

        var jpeg = Path.Combine(_dir, "ergebnis.jpg");
        var asJpeg = jobs.Render(new RenderRequest
        {
            Sources = specs,
            Alignment = estimate.Alignment,
            Development = estimate.Development,
            Settings = new ComposeSpec { Projection = WireProjection.Cylindrical, Scale = 1 },
            OutputPath = jpeg,
        }, NoProgress, CancellationToken.None);
        (asJpeg.Bits, asJpeg.Format, asJpeg.Width, asJpeg.Height).Should().Be((16, WireOutputFormat.Jpeg, rendered.Width, rendered.Height));
        using var decoded = Cv2.ImRead(jpeg);
        decoded.Depth().Should().Be(MatType.CV_8U);
    }

    [Fact]
    public void TIFF_Grenze_waehlt_die_groesste_passende_Stufe()
    {
        using var scene = new SyntheticScene(seed: 5);
        var sources = PanoramaChainTests.Views(scene, _dir, [(-30, 0), (0, 0), (30, 0)]);
        try
        {
            var a = PanoAligner.Align(sources, 2.0, 7, NoProgress, CancellationToken.None);
            using var free = PanoComposer.Compose(sources, a, new ComposeSpec { Projection = WireProjection.Cylindrical, Scale = 1 }, true, false, 0, WorkerLimits.MaxTiffEdge, NoProgress, CancellationToken.None);
            var limit = free.Image.Width * (long)free.Image.Height * 6 / 3; // nur ein Drittel passt
            using var limited = PanoComposer.Compose(sources, a, new ComposeSpec { Projection = WireProjection.Cylindrical, Scale = 1 }, true, false, 0, WorkerLimits.MaxTiffEdge, NoProgress,
                CancellationToken.None, maxFileBytes: limit);
            limited.Notes.Should().Contain("size-reduced:tiff-size");
            (limited.Image.Width * (long)limited.Image.Height * 6).Should().BeLessThanOrEqualTo(limit);
            limited.Scale.Should().BeLessThan(0.6);

            // zu wenig Arbeitsspeicher: größte passende Stufe (bis 0.5.55 hing die Suche nach der nächsten Stufe in einer Endlosschleife)
            var budget = 300_000_000 + (free.FullPeakBytes - 300_000_000) / 2;
            using var reduced = PanoComposer.Compose(sources, a, new ComposeSpec { Projection = WireProjection.Cylindrical, Scale = 1 }, true, false, budget, WorkerLimits.MaxJpegEdge, NoProgress, CancellationToken.None);
            reduced.Notes.Should().Contain("size-reduced:memory");
            reduced.Scale.Should().BeInRange(0.5, 0.9);
        }
        finally
        {
            sources.ForEach(s => s.Dispose());
        }
    }

    // ------------------------------------------------------------------ Füllen

    /// <summary>Glatter Verlauf mit feinem Korn (Wahrheit für das Füllen).</summary>
    private static Mat Truth(int w, int h, MatType type)
    {
        var img = new Mat(h, w, MatType.CV_8UC3);
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                img.Set(y, x, new Vec3b((byte)(60 + 120 * x / w), (byte)(90 + 80 * y / h), (byte)(200 - 100 * x / w)));
            }
        }

        using var noise = new Mat(img.Size(), MatType.CV_8UC3);
        Cv2.SetTheRNG(9);
        Cv2.Randn(noise, Scalar.All(0), Scalar.All(3));
        Cv2.Add(img, noise, img);
        if (type == MatType.CV_16UC3)
        {
            img = Depth.To16(img);
        }

        return img;
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    public void Fuellen_ist_mehrstufig_ohne_harte_Kanten(int bits)
    {
        using var truth = Truth(600, 300, bits == 16 ? MatType.CV_16UC3 : MatType.CV_8UC3);
        using var img = truth.Clone();
        using var holes = new Mat(img.Size(), MatType.CV_8UC1, Scalar.All(0));
        holes.Rectangle(new Rect(200, 100, 160, 90), Scalar.All(255), -1); // Loch innen
        holes.Rectangle(new Rect(0, 0, 600, 30), Scalar.All(255), -1); // Rand oben
        img.SetTo(Scalar.All(0), holes);

        GapFiller.Fill(img, holes, wrap: false, CancellationToken.None);

        using var t8 = Depth.To8(truth);
        using var f8 = Depth.To8(img);
        using var diff = new Mat();
        Cv2.Absdiff(t8, f8, diff);
        Cv2.Mean(diff, holes).Val0.Should().BeLessThan(12, "die Füllung folgt dem Verlauf");
        // keine harte Kante am Lochrand: Sprung über den Rand wie zwischen gedeckten Nachbarn
        var jumps = new List<double>();
        for (var x = 210; x < 350; x += 5)
        {
            var outside = f8.At<Vec3b>(98, x);
            var inside = f8.At<Vec3b>(101, x);
            jumps.Add(Math.Abs(outside.Item1 - inside.Item1));
        }

        jumps.Average().Should().BeLessThan(8, "weich in die Lücke");
        using var black = new Mat();
        Cv2.InRange(f8, Scalar.All(0), Scalar.All(5), black);
        Cv2.CountNonZero(black).Should().Be(0, "keine Lücke bleibt schwarz");
    }

    [Fact]
    public void Pole_des_2_zu_1_Bilds_werden_rundum_gefuellt()
    {
        using var img = Truth(1024, 512, MatType.CV_8UC3);
        using var holes = new Mat(img.Size(), MatType.CV_8UC1, Scalar.All(0));
        // Nadir: unten 90 Zeilen ungedeckt (welliger Rand), Zenit: oben 40 Zeilen
        for (var x = 0; x < 1024; x++)
        {
            var bottom = 90 + (int)(15 * Math.Sin(x / 1024.0 * 2 * Math.PI * 3));
            Cv2.Line(holes, new Point(x, 512 - bottom), new Point(x, 511), Scalar.All(255));
            Cv2.Line(holes, new Point(x, 0), new Point(x, 40), Scalar.All(255));
        }

        img.SetTo(Scalar.All(0), holes);
        GapFiller.FillEquirect(img, holes, CancellationToken.None);

        using var black = new Mat();
        Cv2.InRange(img, Scalar.All(0), Scalar.All(5), black);
        Cv2.CountNonZero(black).Should().Be(0, "Zenit und Nadir gefüllt");
        // rundum stetig: linke und rechte Spalte (−180°/+180°) passen in den gefüllten Polen zusammen
        var seam = Enumerable.Range(470, 40).Select(y => Math.Abs(img.At<Vec3b>(y, 0).Item1 - img.At<Vec3b>(y, 1023).Item1)).Average();
        seam.Should().BeLessThan(10);
        // die Pol-Mitte ist die Mischung des Randes, kein Streifenmuster: Streuung entlang der untersten Zeile klein
        var bottomRow = Enumerable.Range(0, 1024).Select(x => (double)img.At<Vec3b>(511, x).Item1).ToList();
        var mean = bottomRow.Average();
        Math.Sqrt(bottomRow.Average(v => (v - mean) * (v - mean))).Should().BeLessThan(15, "am Pol läuft nichts in Streifen auseinander");
    }

    [Fact]
    public void LaMa_Ausschnitte_werden_ausgelagert_und_weich_eingesetzt()
    {
        using var img = Truth(800, 400, MatType.CV_16UC3);
        using var holes = new Mat(img.Size(), MatType.CV_8UC1, Scalar.All(0));
        holes.Rectangle(new Rect(0, 340, 800, 60), Scalar.All(255), -1);
        img.SetTo(Scalar.All(0), holes);
        GapFiller.Fill(img, holes, wrap: false, CancellationToken.None);
        using var own = img.Clone();

        var patches = GapFiller.Export(img, holes, equirect: false, Path.Combine(_dir, "fill"));
        patches.Should().NotBeEmpty().And.HaveCountLessThanOrEqualTo(GapFiller.MaxEdgePatches);
        patches.Should().OnlyContain(p => File.Exists(p.Spec.ImagePath) && File.Exists(p.Spec.MaskPath) && Math.Max(p.Spec.Width, p.Spec.Height) <= GapFiller.PatchView);

        // Ersatz für LaMa: füllt die Maske mit Magenta
        foreach (var p in patches)
        {
            using var patch = Cv2.ImRead(p.Spec.ImagePath);
            using var mask = Cv2.ImRead(p.Spec.MaskPath, ImreadModes.Grayscale);
            patch.SetTo(new Scalar(200, 40, 200), mask);
            Cv2.ImWrite(p.Spec.OutputPath, patch);
        }

        var used = GapFiller.Import(img, holes, patches, patches.Select(p => p.Spec.Id).ToHashSet());
        used.Should().Be(patches.Count);
        var deep = img.At<Vec3w>(390, 400);
        (deep.Item0 / 257, deep.Item1 / 257, deep.Item2 / 257).Should().Be((200, 40, 200), "tief in der Lücke gilt der Ausschnitt");
        var rim = img.At<Vec3w>(341, 400).Item1 / 257.0;
        var ownRim = own.At<Vec3w>(341, 400).Item1 / 257.0;
        Math.Abs(rim - ownRim).Should().BeLessThan(Math.Abs(40 - ownRim) * 0.6, "am Lückenrand weich übergeblendet");
        var outside = img.At<Vec3w>(330, 400);
        outside.Should().Be(own.At<Vec3w>(330, 400), "gedeckte Pixel bleiben unberührt");
    }

    [Fact]
    public void LaMa_Ausschnitte_decken_auch_bei_langen_Raendern_alle_Luecken()
    {
        // Rand-Streifen oben und unten über ein sehr breites Bild: mit der Start-Kachel wären es > 24 — größer statt abgeschnitten
        using var img = new Mat(600, 20_000, MatType.CV_8UC3, new Scalar(90, 120, 150));
        using var holes = new Mat(img.Size(), MatType.CV_8UC1, Scalar.All(0));
        holes.Rectangle(new Rect(0, 0, img.Width, 12), Scalar.All(255), -1);
        holes.Rectangle(new Rect(0, img.Height - 12, img.Width, 12), Scalar.All(255), -1);

        var patches = GapFiller.Export(img, holes, equirect: false, Path.Combine(_dir, "wide"));

        patches.Should().NotBeEmpty().And.HaveCountLessThanOrEqualTo(GapFiller.MaxEdgePatches);
        using var covered = new Mat(img.Size(), MatType.CV_8UC1, Scalar.All(0));
        foreach (var p in patches)
        {
            using var tile = new Mat(covered, p.Tile);
            tile.SetTo(Scalar.All(255));
        }

        using var missed = new Mat();
        Cv2.Subtract(holes, covered, missed);
        Cv2.CountNonZero(missed).Should().Be(0, "jede Lücke liegt in einem Ausschnitt");
    }

    [Fact]
    public void TIFF_Schreiber_und_Profil()
    {
        using var img = Truth(300, 200, MatType.CV_16UC3);
        var path = Path.Combine(_dir, "t.tif");
        TiffOutput.Write(img, path);
        using var back = Cv2.ImRead(path, ImreadModes.Unchanged);
        back.Depth().Should().Be(MatType.CV_16U);
        Cv2.Norm(back, img, NormTypes.INF).Should().Be(0, "verlustfrei, Kanäle richtig herum");
        IccProfile.Description(SrgbProfile.Bytes).Should().Be("sRGB IEC61966-2.1");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
