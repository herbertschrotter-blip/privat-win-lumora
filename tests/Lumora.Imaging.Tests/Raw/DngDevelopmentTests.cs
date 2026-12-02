using OpenCvSharp;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Protocol.Raw;
using Lumora.Imaging.Tests.Synthetic;
using Lumora.Imaging.Worker;
using Lumora.Imaging.Worker.Decoding;
using Lumora.Imaging.Worker.Raw;

namespace Lumora.Imaging.Tests.Raw;

/// <summary>
/// Eigene 16-bit-Entwicklung der DNG (ADR-0078 Stufe 3, Abnahme Nr. 3) mit zur Laufzeit geschriebenen DNG (SyntheticDng): Kopf und
/// Varianten, Farbe nach der Entwicklung (ohne Kurve = das Ausgangsbild), Weißabgleich der Serie, 16 bit erhalten, Lichter ohne
/// Farbstich, GainMap, Ausrichtung, Kameraprofil, Big Endian.
/// </summary>
public sealed class DngDevelopmentTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Lumora.Imaging.Tests", "dng-" + Guid.NewGuid().ToString("N"));

    public DngDevelopmentTests()
    {
        Directory.CreateDirectory(_dir);
        WorkerThreads.Set(Math.Max(2, Environment.ProcessorCount / 2));
    }

    /// <summary>Farbfelder 120 × 90: Grau, Rot, Grün, Blau, Haut, Himmel.</summary>
    internal static Mat Patches(out (Scalar Bgr, Rect Box)[] fields)
    {
        var colors = new[] { new Scalar(128, 128, 128), new Scalar(50, 60, 190), new Scalar(60, 160, 70), new Scalar(170, 80, 40), new Scalar(120, 150, 205), new Scalar(230, 180, 120) };
        var img = new Mat(180, 360, MatType.CV_8UC3, Scalar.All(0));
        fields = new (Scalar, Rect)[colors.Length];
        for (var i = 0; i < colors.Length; i++)
        {
            var box = new Rect(i % 3 * 120, i / 3 * 90, 120, 90);
            img.Rectangle(box, colors[i], -1);
            fields[i] = (colors[i], box);
        }

        return img;
    }

    private string WriteDng(Mat image, SyntheticDng.Options? options = null, string name = "a.dng")
    {
        var path = Path.Combine(_dir, name);
        SyntheticDng.Write(path, image, options);
        return path;
    }

    /// <summary>Entwicklung ohne Kurve, Profil, Objektiv, Schärfung, Rauschminderung — die reine Farbrechnung.</summary>
    private static RawDevelopSpec Plain(DngHeader h, SyntheticDng.Options o) => new()
    {
        Neutral = RawSeries.NeutralOf(h),
        Exposure = SyntheticDng.InverseExposure(o),
        Tone = false,
        Profile = false,
        Lens = false,
        Sharpen = 0,
        NoiseReduction = false,
    };

    private static Scalar Mean8(Mat img, Rect box)
    {
        var inner = new Rect(box.X + box.Width / 4, box.Y + box.Height / 4, box.Width / 2, box.Height / 2);
        using var view = new Mat(img, inner);
        var m = Cv2.Mean(view);
        var k = img.Depth() == MatType.CV_16U ? 1 / 257.0 : 1;
        return new Scalar(m.Val0 * k, m.Val1 * k, m.Val2 * k);
    }

    [Fact]
    public void Kopf_erkennt_das_DNG_wie_von_der_Drohne_und_nennt_den_Grund_bei_anderen_Varianten()
    {
        using var img = Patches(out _);
        var o = new SyntheticDng.Options { GimbalYaw = 45, GimbalPitch = -17, Orientation = 1 };
        var h = DngHeader.Read(WriteDng(img, o));
        h.IsSupported.Should().BeTrue(h.Unsupported);
        (h.RawWidth, h.RawHeight, h.BitsPerSample, h.Compression).Should().Be((360, 180, 16, 1));
        h.CfaPattern.Should().Equal(0, 1, 1, 2);
        h.CroppedSize.Should().Be((356, 176));
        h.Focal35.Should().Be(28);
        (h.Make, h.Model).Should().Be(("TestCam", "TC-DNG"));
        h.Illuminant1.Should().Be(21);
        h.ColorMatrix1.Should().NotBeNull();
        SourceReader.GimbalFromXmp(h.Xmp).Should().Be((45.0, -17.0, 0.0));

        DngHeader.Read(WriteDng(img, o with { Compression = 7 }, "jpeg.dng")).Unsupported.Should().Be("compression:7");
        var notTiff = Path.Combine(_dir, "kaputt.dng");
        File.WriteAllBytes(notTiff, [1, 2, 3, 4, 5, 6, 7, 8, 9]);
        DngHeader.Read(notTiff).Unsupported.Should().Be("header");
    }

    [Fact]
    public void Entwicklung_ohne_Kurve_trifft_die_Farben_des_Ausgangsbilds()
    {
        using var img = Patches(out var fields);
        var o = new SyntheticDng.Options();
        var path = WriteDng(img, o);
        var h = DngHeader.Read(path);
        using var dev = DngDeveloper.Develop(h, path, Plain(h, o), 1, 0, sixteen: true, CancellationToken.None);
        dev.Depth().Should().Be(MatType.CV_16U);
        (dev.Width, dev.Height).Should().Be((356, 176), "Standard-Zuschnitt 2 px je Seite");
        foreach (var (bgr, box) in fields)
        {
            var shifted = new Rect(box.X - 2, box.Y - 2, box.Width, box.Height);
            var m = Mean8(dev, shifted & new Rect(0, 0, dev.Width, dev.Height));
            Math.Abs(m.Val0 - bgr.Val0).Should().BeLessThan(3.5, $"Blau von {bgr}");
            Math.Abs(m.Val1 - bgr.Val1).Should().BeLessThan(3.5, $"Grün von {bgr}");
            Math.Abs(m.Val2 - bgr.Val2).Should().BeLessThan(3.5, $"Rot von {bgr}");
        }
    }

    [Theory]
    [InlineData(new[] { 2, 1, 1, 0 }, false)] // BGGR
    [InlineData(new[] { 1, 0, 2, 1 }, false)] // GRBG
    [InlineData(new[] { 1, 2, 0, 1 }, false)] // GBRG
    [InlineData(new[] { 0, 1, 1, 2 }, true)] // RGGB, 8 bit mit Linearisierungstabelle
    public void Andere_Bayer_Muster_und_8_bit_mit_Linearisierung_treffen_die_Farben(int[] cfa, bool eightBit)
    {
        // H13: bisher nur RGGB in 16 bit geprüft
        using var img = Patches(out var fields);
        var o = new SyntheticDng.Options { Cfa = cfa, EightBitLinearized = eightBit };
        var path = WriteDng(img, o, $"cfa-{string.Join("", cfa)}-{eightBit}.dng");
        var h = DngHeader.Read(path);
        h.IsSupported.Should().BeTrue(h.Unsupported);
        h.CfaPattern.Should().Equal(cfa);
        (h.BitsPerSample, h.Linearization is not null).Should().Be((eightBit ? 8 : 16, eightBit));
        using var dev = DngDeveloper.Develop(h, path, Plain(h, o), 1, 0, sixteen: true, CancellationToken.None);
        var tolerance = eightBit ? 6.0 : 3.5; // 8 bit (Quadratwurzel) ist in den Tiefen gröber
        foreach (var (bgr, box) in fields)
        {
            var m = Mean8(dev, new Rect(box.X - 2, box.Y - 2, box.Width, box.Height) & new Rect(0, 0, dev.Width, dev.Height));
            Math.Abs(m.Val0 - bgr.Val0).Should().BeLessThan(tolerance, $"Blau von {bgr}");
            Math.Abs(m.Val1 - bgr.Val1).Should().BeLessThan(tolerance, $"Grün von {bgr}");
            Math.Abs(m.Val2 - bgr.Val2).Should().BeLessThan(tolerance, $"Rot von {bgr}");
        }
    }

    [Fact]
    public void Weissabgleich_der_Serie_gilt_fuer_alle_Bilder()
    {
        using var gray = new Mat(120, 160, MatType.CV_8UC3, new Scalar(140, 140, 140));
        var baseO = new SyntheticDng.Options();
        var white = SyntheticDng.CameraWhite(baseO.ColorMatrix);
        double[] Neutral(double warm) => [white[0] / white[1] * warm, 1, white[2] / white[1] / warm];
        var paths = new[] { (0.85, "kalt.dng"), (1.0, "mitte.dng"), (1.2, "warm.dng") }
            .Select((x, i) => (Index: i, Path: WriteDng(gray, baseO with { Neutral = Neutral(x.Item1) }, x.Item2))).ToList();
        var heads = paths.Select(p => (p.Index, DngHeader.Read(p.Path), p.Path)).ToList();

        var plan = RawSeries.Plan(heads, CancellationToken.None);
        plan.Neutral[0].Should().BeApproximately(white[0] / white[1], 0.01, "Median der Kamera-Neutrale");
        plan.Neutral[2].Should().BeApproximately(white[2] / white[1], 0.01);
        plan.Exposure.Should().BeInRange(0.7, 3);

        // gleiche Rohwerte, gemeinsamer Weißabgleich → gleiche Farbe; je Bild eigener Weißabgleich → verschiedene Farben
        var series = heads.Select(x => Mean8(DngDeveloper.Develop(x.Item2, x.Path, plan with { Sharpen = 0, Lens = false }, 1, 0, true, CancellationToken.None), new Rect(40, 30, 60, 40))).ToList();
        series.Select(m => m.Val2 - m.Val0).Should().OnlyContain(d => Math.Abs(d - (series[0].Val2 - series[0].Val0)) < 0.5);
        var own = heads.Select(x => Mean8(DngDeveloper.Develop(x.Item2, x.Path, plan with { Neutral = RawSeries.NeutralOf(x.Item2), Sharpen = 0, Lens = false }, 1, 0, true, CancellationToken.None), new Rect(40, 30, 60, 40))).ToList();
        (own[2].Val2 - own[2].Val0 - (own[0].Val2 - own[0].Val0)).Should().BeLessThan(-10, "eigener Weißabgleich je Bild: die Farben springen");
    }

    [Fact]
    public void Ergebnis_bleibt_16_bit_mit_feinen_Stufen()
    {
        using var gray = new Mat(64, 1024, MatType.CV_8UC3, new Scalar(128, 128, 128));
        var o = new SyntheticDng.Options { Brightness = (x, _) => 0.2 + 1.2 * x / 1023.0, Exposure = 0.4 };
        var path = WriteDng(gray, o);
        var h = DngHeader.Read(path);
        using var dev = DngDeveloper.Develop(h, path, Plain(h, o) with { Tone = true }, 1, 0, sixteen: true, CancellationToken.None);
        dev.Depth().Should().Be(MatType.CV_16U);
        var row = Enumerable.Range(20, dev.Width - 40).Select(x => dev.At<Vec3w>(32, x).Item1).ToList();
        row.Distinct().Count().Should().BeGreaterThan(600, "ein feiner Verlauf hat mehr als 256 Stufen (16 bit)");
        row.Zip(row.Skip(8)).Should().OnlyContain(p => p.Second >= p.First - 64, "der Verlauf steigt");

        using var eight = DngDeveloper.Develop(h, path, Plain(h, o) with { Tone = true }, 1, 0, sixteen: false, CancellationToken.None);
        eight.Depth().Should().Be(MatType.CV_8U, "die Vorschau liest 8 bit");
    }

    [Fact]
    public void Lichter_werden_ohne_Farbstich_rekonstruiert()
    {
        using var sky = new Mat(160, 240, MatType.CV_8UC3, new Scalar(240, 190, 140));
        // Mitte: dreifach überbelichtet (Kanäle laufen in die Sättigung), Rand normal
        var o = new SyntheticDng.Options { Brightness = (x, y) => Math.Abs(x - 120) < 50 && Math.Abs(y - 80) < 40 ? 3.0 : 0.8, Exposure = 0.55 };
        var path = WriteDng(sky, o);
        var h = DngHeader.Read(path);
        var spec = new RawDevelopSpec { Neutral = RawSeries.NeutralOf(h), Exposure = 1.4, Sharpen = 0, Lens = false };
        using var dev = DngDeveloper.Develop(h, path, spec, 1, 0, sixteen: true, CancellationToken.None);
        var center = Mean8(dev, new Rect(90, 55, 56, 46));
        var edge = Mean8(dev, new Rect(5, 5, 40, 30));
        Console.WriteLine($"Lichter: Mitte {center}, Rand {edge}");
        Math.Max(center.Val0, Math.Max(center.Val1, center.Val2)).Should().BeGreaterThan(225, "überbelichtet bleibt hell");
        (edge.Val0 - edge.Val2).Should().BeGreaterThan(30, "der normal belichtete Himmel bleibt blau");
        // Farbton wie in der ungesättigten Umgebung (Blau vor Grün vor Rot) — kein Magenta (Grün fällt ab) und kein Cyan (Rot fällt ab)
        center.Val0.Should().BeGreaterThanOrEqualTo(center.Val1 - 2, "Blau bleibt vorn");
        center.Val1.Should().BeGreaterThanOrEqualTo(center.Val2 - 2, "Grün fällt nicht unter Rot (kein Magenta)");
        Hue(center).Should().BeApproximately(Hue(edge), 25, "gleicher Farbton wie der Himmel daneben");
    }

    /// <summary>Farbwinkel (Grad) eines BGR-Mittelwerts im HSV-Sinn.</summary>
    private static double Hue(Scalar bgr)
    {
        double b = bgr.Val0, g = bgr.Val1, r = bgr.Val2;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var d = Math.Max(1e-6, max - min);
        var h = max == r ? (g - b) / d : max == g ? 2 + (b - r) / d : 4 + (r - g) / d;
        return (h * 60 + 360) % 360;
    }

    [Fact]
    public void GainMap_hebt_die_Vignettierung_auf()
    {
        using var gray = new Mat(200, 300, MatType.CV_8UC3, new Scalar(150, 150, 150));
        var o = new SyntheticDng.Options { Vignette = 0.5 };
        var path = WriteDng(gray, o);
        var h = DngHeader.Read(path);
        var spec = Plain(h, o);
        using var corrected = DngDeveloper.Develop(h, path, spec with { Lens = true }, 1, 0, true, CancellationToken.None);
        using var raw = DngDeveloper.Develop(h, path, spec, 1, 0, true, CancellationToken.None);
        double Ratio(Mat m) => Mean8(m, new Rect(2, 2, 24, 24)).Val1 / Mean8(m, new Rect(130, 80, 40, 40)).Val1;
        Ratio(corrected).Should().BeInRange(0.95, 1.05);
        Ratio(raw).Should().BeLessThan(0.85);
    }

    [Fact]
    public void Ausrichtung_dreht_das_Entwickelte()
    {
        using var img = new Mat(120, 200, MatType.CV_8UC3, new Scalar(90, 90, 90));
        img.Rectangle(new Rect(4, 4, 40, 30), new Scalar(40, 40, 220), -1); // rote Marke oben links
        var o = new SyntheticDng.Options { Orientation = 6 };
        var path = WriteDng(img, o);
        var h = DngHeader.Read(path);
        h.OutputSize.Should().Be((116, 196));
        using var dev = DngDeveloper.Develop(h, path, Plain(h, o), 1, 0, true, CancellationToken.None);
        (dev.Width, dev.Height).Should().Be((116, 196));
        var topRight = Mean8(dev, new Rect(dev.Width - 30, 4, 24, 36));
        topRight.Val2.Should().BeGreaterThan(topRight.Val0 + 80, "90° im Uhrzeigersinn: oben links → oben rechts");
    }

    [Fact]
    public void Kameraprofil_wirkt_und_Big_Endian_liest_gleich()
    {
        using var img = Patches(out var fields);
        var o = new SyntheticDng.Options { ProfileSaturation = 0.5 };
        var path = WriteDng(img, o);
        var h = DngHeader.Read(path);
        h.HueSatMap1.Should().NotBeNull();
        var spec = Plain(h, o);
        using var with = DngDeveloper.Develop(h, path, spec with { Profile = true }, 1, 0, true, CancellationToken.None);
        using var without = DngDeveloper.Develop(h, path, spec, 1, 0, true, CancellationToken.None);
        static double Chroma(Scalar s) => Math.Max(s.Val0, Math.Max(s.Val1, s.Val2)) - Math.Min(s.Val0, Math.Min(s.Val1, s.Val2));
        var red = new Rect(fields[1].Box.X - 2, fields[1].Box.Y - 2, fields[1].Box.Width, fields[1].Box.Height);
        Chroma(Mean8(with, red)).Should().BeLessThan(Chroma(Mean8(without, red)) * 0.85, "HueSatMap halbiert die Sättigung");
        var gray = new Rect(fields[0].Box.X - 2, fields[0].Box.Y - 2, fields[0].Box.Width, fields[0].Box.Height);
        Chroma(Mean8(with, gray)).Should().BeLessThan(2, "Grau bleibt grau");

        var bePath = WriteDng(img, o with { BigEndian = true }, "be.dng");
        var be = DngHeader.Read(bePath);
        be.IsSupported.Should().BeTrue(be.Unsupported);
        be.LittleEndian.Should().BeFalse();
        using var beDev = DngDeveloper.Develop(be, bePath, spec, 1, 0, true, CancellationToken.None);
        Cv2.Norm(beDev, without, NormTypes.INF).Should().Be(0);
    }

    [Fact]
    public void Quellen_leser_entwickelt_DNG_und_meldet_Leseweg()
    {
        using var img = Patches(out _);
        var path = WriteDng(img, new SyntheticDng.Options { GimbalYaw = 90, GimbalPitch = -45 });
        using var preview = SourceReader.Read(new SourceSpec { Path = path, Index = 3 }, 200, null, sixteen: false);
        preview.Decoder.Should().Be(WireDecoder.Dng);
        preview.RenderBits.Should().Be(16);
        preview.Image.Depth().Should().Be(MatType.CV_8U, "Vorschau 8 bit");
        Math.Max(preview.Image.Width, preview.Image.Height).Should().BeLessThanOrEqualTo(200);
        preview.FullSize.Should().Be(new OpenCvSharp.Size(356, 176));
        (preview.Meta.GimbalYaw, preview.Meta.GimbalPitch, preview.Meta.Focal35, preview.Meta.HasCamera).Should().Be((90.0, -45.0, 28.0, true));
        using var full = SourceReader.Read(new SourceSpec { Path = path, Index = 3 }, 0, null, sixteen: true);
        full.Image.Depth().Should().Be(MatType.CV_16U);
        full.Scale.Should().Be(1);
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
