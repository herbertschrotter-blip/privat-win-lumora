using Lumora.Imaging.Protocol;
using Lumora.Imaging.Tests.Synthetic;
using Lumora.Imaging.Worker;
using Lumora.Imaging.Worker.Decoding;
using Lumora.Imaging.Worker.Panorama;

namespace Lumora.Imaging.Tests.Chain;

/// <summary>
/// Handy-Schwenk in zwei Reihen mit voller Drehung (ADR-0078 Nachtrag 0.5.50): untere Reihe nach unten geneigt (Grund), obere
/// nach oben (fast nur Himmel, Merkmale nur in einem schmalen Streifen am unteren Rand), freihändig, Hochformat, 32 Bilder — also
/// über der Grenze, bis zu der alle Paare abgeglichen werden. Bis 0.5.49 verglich die Kette nur Nachbarn in Aufnahmereihenfolge:
/// Nachbarreihe und Schluss der Runde fehlten, die obere Reihe lag falsch und der Vorschlag war „Zylinder“.
/// </summary>
public sealed class TwoRowPanoramaTests : IDisposable
{
    /// <summary>≈ 66° hoch und 40° breit im Hochformat 360 × 640 wie ein Handy (26 mm KB).</summary>
    private const double F = 493;
    private const int W = 360, H = 640;
    private const int LowerCount = 14, UpperCount = 18;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Lumora.Imaging.Tests", Guid.NewGuid().ToString("N"));

    public TwoRowPanoramaTests() => WorkerThreads.Set(Math.Max(2, Environment.ProcessorCount / 2));

    private static readonly Action<WorkerStep, int, int> NoProgress = (_, _, _) => { };

    private static ComposeOutcome Compose(List<SourceImage> sources, AlignmentOutcome a, ComposeSpec spec)
        => PanoComposer.Compose(sources, a, spec, false, ownsSources: false, 0, WorkerLimits.MaxJpegEdge, NoProgress, CancellationToken.None);

    /// <summary>
    /// Aufnahme wie in der Hand: 14 Bilder unten (−20°, je 25,7°), 18 oben (+25°, je 20°), Gier/Neigung/Rollen je ±2° zufällig;
    /// dazu zwei Bilder fast senkrecht in den leeren Himmel. Liefert Quellen und die wahren Rotationen.
    /// </summary>
    private (List<SourceImage> Sources, double[][] Truth) Shoot(SyntheticScene scene)
    {
        var rnd = new Random(42);
        double Jitter() => (rnd.NextDouble() * 2 - 1) * 2;
        var poses = new List<(double Yaw, double Pitch, double Roll)>();
        for (var k = 0; k < LowerCount; k++)
        {
            poses.Add((k * 360.0 / LowerCount + Jitter(), -20 + Jitter(), Jitter()));
        }

        for (var k = 0; k < UpperCount; k++)
        {
            poses.Add((k * 360.0 / UpperCount + Jitter(), 25 + Jitter(), Jitter()));
        }

        poses.Add((40, 78, 0));
        poses.Add((220, 80, 0));
        var focal35 = F / Math.Sqrt(W * W + H * H) * 43.2666;
        var list = new List<SourceImage>();
        var truth = new double[poses.Count][];
        for (var i = 0; i < poses.Count; i++)
        {
            var (yaw, pitch, roll) = poses[i];
            using var view = scene.Render(yaw, pitch, F, W, H, rollDeg: roll);
            var path = SyntheticScene.Save(view, Path.Combine(_dir, $"r{i:00}.jpg"));
            list.Add(WicSourceDecoder.Read(i, path, 0, new SourceMeta { Focal35 = focal35, HasCamera = true }));
            truth[i] = SyntheticScene.Rotation(yaw, pitch, roll);
        }

        return (list, truth);
    }

    /// <summary>Winkelfehler je eingebundener Kamera gegen die Wahrheit, nach der besten gemeinsamen Drehung (Grad).</summary>
    private static Dictionary<int, double> AngleErrors(IReadOnlyList<PanoCamera> cams, double[][] truth)
    {
        var sum = M3.Zero;
        foreach (var c in cams)
        {
            sum += c.R * M3.From(truth[c.Source]).T;
        }

        var g = sum.Orthonormalized();
        return cams.ToDictionary(c => c.Source, c => (c.R.T * g * M3.From(truth[c.Source])).ToRodrigues().Norm * 180 / Math.PI);
    }

    [Fact]
    public void Zwei_Reihen_volle_Drehung_obere_Reihe_merkmalsarm_ohne_Brueche_und_Vorschlag_Kugel()
    {
        using var scene = new SyntheticScene(seed: 21, skyAboveDeg: 10);
        var (list, truth) = Shoot(scene);
        try
        {
            var a = PanoAligner.Align(list, 2.0, 7, NoProgress, CancellationToken.None);
            var errors = AngleErrors(a.Cameras, truth);

            // jedes eingebundene Bild sitzt an seiner Stelle; was sich nicht sicher einsetzen lässt, fehlt — nie falsch eingebaut
            errors.Values.Max().Should().BeLessThan(0.75, "Fehler je Bild: " + string.Join(" ", errors.OrderBy(e => e.Key).Select(e => $"{e.Key}:{e.Value:0.00}")));
            a.Cameras.Select(c => c.Source).Should().Contain(Enumerable.Range(0, LowerCount + UpperCount).Where(i => i % 3 == 0), "beide Reihen sind eingebunden");
            a.Cameras.Count.Should().BeGreaterThanOrEqualTo(LowerCount + UpperCount - 2);
            a.Dropped.Should().Contain([LowerCount + UpperCount, LowerCount + UpperCount + 1], "die Bilder in den leeren Himmel lassen sich nicht sicher einsetzen");
            a.Is360.Should().BeTrue();
            a.Problems.Should().BeEmpty(string.Join(" ", AlignmentCheck.Evaluate(a.Cameras, a.PairSamples).Where(e => e.Fraction > 0.01).Select(e => $"{e.A}-{e.B}:{e.Fraction:P1}/{e.Inliers}")) + " ausgelassen " + string.Join(",", a.Dropped));
            a.WorstPairFraction.Should().BeLessThan(0.01, "schlechtestes Paar unter 1 % der Bilddiagonale");

            // volle Drehung in zwei Reihen → Kugel 360°, mit Begründung
            PanoComposer.Suggest(list, a, out var reason).Should().Be(WireProjection.Spherical360);
            reason.Should().Be("full-turn:2");

            using var band = Compose(list, a, new ComposeSpec { Projection = WireProjection.Spherical360, SphereForm = WireSphereForm.Band, Scale = 0.5 });
            band.Check.Passed.Should().BeTrue(string.Join(",", band.Check.Problems));
            band.Check.WorstPairPercent.Should().BeLessThan(1.0);

            // Zylinder von Hand: Höhe begrenzt statt absurd gestreckt (Mercator bis ±55°, mit Hinweis)
            using var cylinder = Compose(list, a, new ComposeSpec { Projection = WireProjection.Cylindrical, Crop = WireCrop.None, Scale = 0.5 });
            cylinder.Notes.Should().Contain("cylinder-clipped");
            var limit = Math.Atanh(Math.Sin(PanoComposer.MaxCylinderDeg * Math.PI / 180));
            var s = a.Cameras.Select(c => c.F).OrderBy(v => v).ElementAt(a.Cameras.Count / 2) * cylinder.Scale;
            ((double)cylinder.Image.Height).Should().BeLessThanOrEqualTo(2 * limit * s + 8, "nicht höher als ±55° in Mercator-Teilung");
        }
        finally
        {
            list.ForEach(x => x.Dispose());
        }
    }

    [Fact]
    public void Pruefung_erkennt_ein_falsch_platziertes_Bild_der_oberen_Reihe()
    {
        using var scene = new SyntheticScene(seed: 22, skyAboveDeg: 10);
        var (list, _) = Shoot(scene);
        try
        {
            var good = PanoAligner.Align(list, 2.0, 7, NoProgress, CancellationToken.None);
            good.Problems.Should().BeEmpty();

            // ein Bild der oberen Reihe um 6° in der Reihe verschoben (wie ein über Himmel-Treffer falsch eingesetztes Bild):
            // Mittelwerte und Zuschnitt bleiben unauffällig, die Paare dieses Bildes nicht
            var cams = good.Cameras.Select(c => c.Clone()).ToList();
            var victim = cams.Where(c => c.Source >= LowerCount && c.Source < LowerCount + UpperCount).OrderBy(c => c.Source).ElementAt(5);
            victim.R = M3.RotY(6 * Math.PI / 180) * victim.R;
            var broken = new AlignmentOutcome
            {
                Cameras = cams,
                Dropped = good.Dropped,
                Is360 = good.Is360,
                ResidualMedianPx = good.ResidualMedianPx,
                ResidualP90Px = good.ResidualP90Px,
                PairSamples = good.PairSamples,
            };

            var errors = AlignmentCheck.Evaluate(cams, good.PairSamples);
            AlignmentCheck.MisplacedImages(errors).Should().Equal([victim.Source], "nur das verschobene Bild sitzt falsch, nicht seine Nachbarn");

            using var outcome = Compose(list, broken, new ComposeSpec { Projection = WireProjection.Spherical360, SphereForm = WireSphereForm.Band, Scale = 0.5 });
            outcome.Check.Passed.Should().BeFalse();
            outcome.Check.Problems.Should().Contain("misplaced");
            outcome.Check.WorstPairPercent.Should().BeGreaterThan(AlignmentCheck.MisplacedFraction * 100);

            // dieselbe Ausrichtung unverfälscht besteht
            using var fine = Compose(list, good, new ComposeSpec { Projection = WireProjection.Spherical360, SphereForm = WireSphereForm.Band, Scale = 0.5 });
            fine.Check.Passed.Should().BeTrue(string.Join(",", fine.Check.Problems));
        }
        finally
        {
            list.ForEach(x => x.Dispose());
        }
    }

    [Fact]
    public void Bild_sitzt_falsch_erst_ab_zwei_Widerspruechen_einzelne_Fehlpaare_und_schwache_Paare_zaehlen_nicht()
    {
        static PairError E(int a, int b, double fraction, int inliers = 50) => new(a, b, inliers, fraction * 4600, fraction);

        // zwei widersprüchliche Paare gegen zwei stimmige: das Bild sitzt falsch
        AlignmentCheck.MisplacedImages([E(3, 1, 0.06), E(3, 2, 0.07), E(3, 4, 0.004), E(3, 5, 0.005), E(1, 2, 0.003)]).Should().Equal(3);

        // ein einzelnes Fehlpaar (Zufallstreffer) zwischen sonst stimmigen Bildern zählt nicht — auch nicht als schlechtestes Paar
        var lone = new[] { E(1, 2, 0.5), E(1, 3, 0.003), E(2, 3, 0.012) };
        AlignmentCheck.MisplacedImages(lone).Should().BeEmpty();
        AlignmentCheck.WorstFraction(lone).Should().BeApproximately(0.012, 1e-9);

        // Paare mit großem Fehler, aber wenigen Treffern stützen nicht (verdecken also kein falsch sitzendes Bild)
        AlignmentCheck.MisplacedImages([E(3, 1, 0.06), E(3, 2, 0.07), E(3, 6, 0.3, 10), E(3, 7, 0.3, 10), E(3, 8, 0.3, 10)]).Should().Equal(3);

        // Parallaxe im Nahbereich (Boden, Felsen in 1–3 m: Nachbarpaare bis ≈ 3 %) ist stimmig
        AlignmentCheck.MisplacedImages([E(1, 2, 0.03), E(1, 3, 0.035), E(2, 3, 0.027)]).Should().BeEmpty();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
