using OpenCvSharp;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Protocol.Raw;
using Lumora.Imaging.Tests.Synthetic;
using Lumora.Imaging.Worker;
using Lumora.Imaging.Worker.Panorama;
using Lumora.Imaging.Worker.Raw;

namespace Lumora.Imaging.Tests.Raw;

/// <summary>
/// Befunde aus der Prüfung von Stufe 3 (ADR-0078 Nachtrag 0.5.59): Lichter um eine Sonne (weicher Schein statt harter Scheibe, kein
/// Magenta-Ring, keine lila Säume), Weiß bleibt beim Belichtungsausgleich weiß, GainMap der Liste 2 auf der aktiven Fläche, eine GainMap je
/// Ebene, gemeinsamer Weißpunkt zweier Kameramodelle, Schärfung ohne Streifen, beschädigter Kopf. DNG zur Laufzeit (SyntheticDng).
/// </summary>
public sealed class DngHighlightTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Lumora.Imaging.Tests", "dnghl-" + Guid.NewGuid().ToString("N"));

    public DngHighlightTests()
    {
        Directory.CreateDirectory(_dir);
        WorkerThreads.Set(Math.Max(2, Environment.ProcessorCount / 2));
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

    private string WriteDng(Mat image, SyntheticDng.Options options, string name = "a.dng")
    {
        var path = Path.Combine(_dir, name);
        SyntheticDng.Write(path, image, options);
        return path;
    }

    private static Vec3b At8(Mat img, int x, int y)
    {
        var v = img.At<Vec3w>(y, x);
        return new Vec3b((byte)(v.Item0 / 257), (byte)(v.Item1 / 257), (byte)(v.Item2 / 257));
    }

    /// <summary>
    /// Himmel mit Sonne: in der Mitte sättigen alle drei Kanäle, darum ein Schein aus weißem Licht, der nach außen abklingt — dort sättigt erst
    /// Grün, dann auch Blau, Rot zuletzt (wie die Drohne im Gegenlicht). Der Schein ist weißer als der Himmel ringsum.
    /// </summary>
    private (DngHeader Header, string Path, Mat Developed) Sun()
    {
        using var sky = new Mat(200, 260, MatType.CV_8UC3, new Scalar(225, 165, 105));
        var o = new SyntheticDng.Options
        {
            Exposure = 0.5,
            Glow = (x, y) =>
            {
                var r = Math.Sqrt((x - 130) * (x - 130) + (y - 100) * (y - 100));
                return 40 * Math.Exp(-(r / 9) * (r / 9)) + 5 * Math.Exp(-r / 22);
            },
        };
        var path = WriteDng(sky, o);
        var h = DngHeader.Read(path);
        var spec = new RawDevelopSpec { Neutral = RawSeries.NeutralOf(h), Exposure = 1.0, Sharpen = 0, Lens = false, Profile = false, NoiseReduction = false };
        return (h, path, DngDeveloper.Develop(h, path, spec, 1, 0, sixteen: true, CancellationToken.None));
    }

    [Fact]
    public void Sonne_hat_weichen_Schein_ohne_Magenta_Ring_und_der_Himmel_bleibt_blau()
    {
        var (_, _, dev) = Sun();
        using (dev)
        {
            // Mitte weiß
            var center = At8(dev, dev.Width / 2, dev.Height / 2);
            Math.Min(center.Item0, Math.Min(center.Item1, center.Item2)).Should().BeGreaterThan(245, "die Sonne ist weiß");

            // nirgends Magenta: Grün nie deutlich unter Rot und Blau (der Ring entstand, wo Grün sättigte und Blau noch nicht)
            var magenta = 0;
            int height = dev.Height, width = dev.Width;
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var p = At8(dev, x, y);
                    if (p.Item1 + 4 < Math.Min(p.Item0, p.Item2))
                    {
                        magenta++;
                    }
                }
            }

            magenta.Should().Be(0, "kein Magenta-Ring um die Sonne");

            // weicher Übergang: vom Rand der Sonne nach außen fällt der schwächste Kanal (Rot) ohne Sprung — vorher sprang er an der Kante der
            // ganz gesättigten Scheibe von Himmelblau auf Weiß
            var profile = Enumerable.Range(0, 110).Select(d => (int)At8(dev, dev.Width / 2 + d, dev.Height / 2).Item2).ToArray();
            var steps = profile.Zip(profile.Skip(1), (a, b) => Math.Abs(a - b)).ToArray();
            Console.WriteLine("Rot entlang des Radius: " + string.Join(" ", profile));
            steps.Max().Should().BeLessThan(20, "kein harter Rand (größter Schritt je Pixel)");
            var whiteish = profile.Count(v => v > 200);
            whiteish.Should().BeGreaterThan(18, "die Sonne hat einen Schein, nicht nur eine Scheibe");

            // weit weg bleibt der Himmel blau
            var far = At8(dev, 4, 4);
            (far.Item0 - far.Item2).Should().BeGreaterThan(60, "der normal belichtete Himmel bleibt blau");
        }
    }

    [Fact]
    public void Weissanteil_folgt_dem_Ueberschuss_ueber_der_Saettigung()
    {
        // Pixel unter der Sättigung bleiben, wie sie sind; zwei Blenden darüber ganz weiß; dazwischen nur ein Teil — und der Farbton (HSV) bleibt
        double r = 0.5, g = 0.8, b = 0.95;
        DngDeveloper.ToWhite(ref r, ref g, ref b, 0, 2, 1, 1.5);
        (r, g, b).Should().Be((0.5, 0.8, 0.95), "unter der Sättigung unverändert");

        double r2 = 1.0, g2 = 1.6, b2 = 2.4;
        DngDeveloper.ToWhite(ref r2, ref g2, ref b2, 0, 2, 1, 1.5);
        r2.Should().BeGreaterThan(1.0).And.BeLessThan(2.4);
        ((g2 - r2) / (b2 - r2)).Should().BeApproximately((1.6 - 1.0) / (2.4 - 1.0), 1e-9, "zum hellsten Kanal hin: Farbton bleibt");

        double r3 = 2, g3 = 3, b3 = 4.5;
        DngDeveloper.ToWhite(ref r3, ref g3, ref b3, 0, 2, 1, 1.5);
        (r3, g3, b3).Should().Be((4.5, 4.5, 4.5), "drei Mal die Sättigung: weiß");
    }

    [Fact]
    public void Belichtungsausgleich_laesst_Weiss_weiss_und_den_Farbton_der_Lichter()
    {
        // Bild abdunkeln (Faktor 0,8): Weiß blieb bis 0.5.58 grau (Kugel-15: die Sonne L* 88), heller Himmel kippte je Kanal ins Violette
        using var img = new Mat(1, 3, MatType.CV_16UC3);
        img.Set(0, 0, new Vec3w(65535, 65535, 65535));   // Weiß
        img.Set(0, 1, new Vec3w(65000, 52000, 40000));  // heller Himmel (BGR)
        img.Set(0, 2, new Vec3w(30000, 30000, 30000));  // Mittelgrau
        var before = img.Clone();
        var photo = new Photometric { E = [Math.Log(1 / 0.8)], Wr = [0], Wb = [0] };
        photo.Apply(img, 0);
        img.At<Vec3w>(0, 0).Item1.Should().BeGreaterThan(65400, "Weiß bleibt weiß");
        var gray = img.At<Vec3w>(0, 2).Item1 / 65535.0;
        var grayLin = Math.Pow((gray + 0.055) / 1.055, 2.4);
        var beforeLin = Math.Pow((30000 / 65535.0 + 0.055) / 1.055, 2.4);
        (grayLin / beforeLin).Should().BeApproximately(0.8, 0.01, "Mitteltöne gleichen aus wie bisher");
        var sky = img.At<Vec3w>(0, 1);
        var skyBefore = before.At<Vec3w>(0, 1);
        static double Ratio(Vec3w v) => (v.Item1 - v.Item2) / (double)Math.Max(1, v.Item0 - v.Item2);
        Ratio(sky).Should().BeApproximately(Ratio(skyBefore), 0.08, "alle Kanäle gleich zurückgenommen — kein Violett");

        // Blockverstärkung: dasselbe auf den kodierten Werten
        using var blocks = before.Clone();
        using var gain = new Mat(1, 1, MatType.CV_32FC1, Scalar.All(0.8));
        BlocksGain.Apply(blocks, gain);
        blocks.At<Vec3w>(0, 0).Item1.Should().BeGreaterThan(65400, "Weiß bleibt weiß");
        blocks.At<Vec3w>(0, 2).Item1.Should().Be((ushort)Math.Round(30000 * 0.8), "darunter wie bisher");
        before.Dispose();
    }

    [Fact]
    public void GainMap_der_Liste_2_wirkt_auf_die_aktive_Flaeche()
    {
        // Handy-Art: Bayer-GainMaps in Liste 2 (je Stelle, Abstand 2), aktive Fläche mit ungeradem Versatz — bis 0.5.58 verschoben adressiert
        using var gray = new Mat(160, 240, MatType.CV_8UC3, new Scalar(140, 140, 140));
        var o = new SyntheticDng.Options { Vignette = 0.5, GainMapInList2 = true, ActiveOffset = (8, 9) };
        var path = WriteDng(gray, o);
        var h = DngHeader.Read(path);
        h.IsSupported.Should().BeTrue(h.Unsupported);
        h.OpcodeList2.Should().NotBeNull();
        (h.ActiveWidth, h.ActiveHeight).Should().Be((240, 160));
        var spec = new RawDevelopSpec { Neutral = RawSeries.NeutralOf(h), Exposure = SyntheticDng.InverseExposure(o), Tone = false, Profile = false, Lens = true, Sharpen = 0, NoiseReduction = false };
        using var dev = DngDeveloper.Develop(h, path, spec, 1, 0, true, CancellationToken.None);
        var corner = Cv2.Mean(new Mat(dev, new Rect(2, 2, 20, 20)));
        var center = Cv2.Mean(new Mat(dev, new Rect(100, 60, 30, 30)));
        (corner.Val1 / center.Val1).Should().BeInRange(0.95, 1.05, "Vignettierung aufgehoben, auch am Rand");
        Math.Abs(corner.Val0 - corner.Val2).Should().BeLessThan(0.03 * corner.Val1, "kein Farbschatten in der Ecke");
    }

    [Fact]
    public void Je_Ebene_eine_GainMap_wirkt_nur_auf_ihre_Farbe()
    {
        // drei Karten (Plane 0, 1, 2) gegen Farb-Vignettierung — bis 0.5.58 wirkte die Rot-Karte auf alle drei Ebenen (farbige Ecken)
        using var gray = new Mat(160, 240, MatType.CV_8UC3, new Scalar(140, 140, 140));
        var o = new SyntheticDng.Options { PlaneVignette = (0.55, 0.85, 0.7) };
        var path = WriteDng(gray, o);
        var h = DngHeader.Read(path);
        DngOpcodes.Parse(h.OpcodeList3).Gains.Should().HaveCount(3);
        var spec = new RawDevelopSpec { Neutral = RawSeries.NeutralOf(h), Exposure = SyntheticDng.InverseExposure(o), Tone = false, Profile = false, Lens = true, Sharpen = 0, NoiseReduction = false };
        using var dev = DngDeveloper.Develop(h, path, spec, 1, 0, true, CancellationToken.None);
        var corner = Cv2.Mean(new Mat(dev, new Rect(2, 2, 16, 16)));
        var center = Cv2.Mean(new Mat(dev, new Rect(100, 60, 30, 30)));
        for (var c = 0; c < 3; c++)
        {
            (corner[c] / center[c]).Should().BeInRange(0.95, 1.05, $"Kanal {c} in der Ecke wie in der Mitte");
        }
    }

    [Fact]
    public void Serie_aus_zwei_Kameramodellen_bekommt_einen_gemeinsamen_Weisspunkt()
    {
        // Drohne und Handy: andere Farbmatrix, gleiche graue Szene unter gleichem Licht — der Median der Kamera-Neutrale passte zu keiner der
        // beiden (Farbstich); der Median des Weißpunkts gilt für beide
        using var gray = new Mat(80, 120, MatType.CV_8UC3, new Scalar(128, 128, 128));
        var a = new SyntheticDng.Options { Make = "Drohne", Model = "D1" };
        var b = new SyntheticDng.Options { Make = "Handy", Model = "H1", ColorMatrix = [0.62, -0.10, -0.06, -0.42, 1.25, 0.18, -0.05, 0.22, 0.70] };
        var pa = WriteDng(gray, a, "a.dng");
        var pb = WriteDng(gray, b, "b.dng");
        var ha = DngHeader.Read(pa);
        var hb = DngHeader.Read(pb);
        var spec = RawSeries.Plan([(0, ha, pa), (1, hb, pb)], CancellationToken.None) with { Tone = false, Profile = false, Lens = false, Sharpen = 0, NoiseReduction = false };
        spec.WhiteXy.Should().NotBeNull("zwei Modelle");
        foreach (var (h, p) in new[] { (ha, pa), (hb, pb) })
        {
            using var dev = DngDeveloper.Develop(h, p, spec, 1, 0, true, CancellationToken.None);
            var m = Cv2.Mean(new Mat(dev, new Rect(20, 20, 60, 30)));
            var max = Math.Max(m.Val0, Math.Max(m.Val1, m.Val2));
            var min = Math.Min(m.Val0, Math.Min(m.Val1, m.Val2));
            ((max - min) / max).Should().BeLessThan(0.03, $"{h.Make}: Grau bleibt grau");
        }

        var single = RawSeries.Plan([(0, ha, pa)], CancellationToken.None);
        single.WhiteXy.Should().BeNull("ein Modell: Neutral wie bisher");
    }

    [Fact]
    public void Schaerfen_in_Streifen_gleicht_dem_Schaerfen_am_Stueck()
    {
        // Kanten um die Streifengrenze bei Zeile 512: der Streifen darunter las seinen Rand bis 0.5.58 aus dem schon geschärften Bild
        using var img = new Mat(1100, 120, MatType.CV_16UC3, Scalar.All(20000));
        for (var y = 0; y < 1100; y += 6)
        {
            img.Rectangle(new Rect(0, y, 120, 3), Scalar.All(42000), -1);
        }

        using var whole = img.Clone();
        DngDeveloper.Sharpen(whole, 0.9, 0.7, 3 * 257);
        using var part = new Mat(img, new Rect(0, 400, 120, 300)).Clone(); // ein einziger Streifen, Zeile 512 liegt mitten darin
        DngDeveloper.Sharpen(part, 0.9, 0.7, 3 * 257);
        using var a = new Mat(whole, new Rect(0, 500, 120, 30));
        using var b = new Mat(part, new Rect(0, 100, 120, 30));
        Cv2.Norm(a, b, NormTypes.INF).Should().Be(0, "an der Streifengrenze genau wie am Stück");
    }

    [Fact]
    public void Kopf_mit_unmoeglichen_Massen_gilt_als_nicht_lesbar()
    {
        // beschädigte Breite: vorher „unterstützt“, beim Entwickeln Speicher-Abbruch bei jedem Versuch
        using var gray = new Mat(40, 60, MatType.CV_8UC3, Scalar.All(100));
        var h = DngHeader.Read(WriteDng(gray, new SyntheticDng.Options { CorruptRawWidth = 0x7FFFFFFF }));
        h.IsSupported.Should().BeFalse();
        h.Unsupported.Should().Be("header");
        DngHeader.Read(WriteDng(gray, new SyntheticDng.Options(), "ok.dng")).IsSupported.Should().BeTrue();
    }
}
