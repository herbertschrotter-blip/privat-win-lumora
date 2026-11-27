using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Protocol;

namespace Lumora.Imaging.Tests.Merge;

/// <summary>
/// Größenwahl mit Speicherprüfung (ADR-0078 Stufe 3, Abnahme Nr. 11): voll ist Standard, 16K und 8K lange Kante; je Größe machbar
/// ja/nein mit Grund und Zahl — Speicher-Budget, JPEG-Kante 65 500 px, TIFF-Kante 65 535 px und TIFF-Grenze 4 GiB.
/// </summary>
public sealed class MergeSizeTests
{
    private static MergePreview Preview(int fullWidth, int fullHeight)
        => new("p.jpg", 2000, 1000, fullWidth, fullHeight, PanoramaProjection.Spherical360, PanoramaProjection.Spherical360, MergeSphereForm.Full,
            new MergeQuality(true, [], 1, 0.8, 1, 26, 26), [], [], TimeSpan.Zero);

    [Fact]
    public void Lange_Kante_16K_und_8K_nie_groesser_als_voll()
    {
        MergePreviewSession.TargetScale(MergeSize.Full, 30_000, 15_000).Should().Be(1);
        MergePreviewSession.TargetScale(MergeSize.K16, 30_000, 15_000).Should().BeApproximately(16_384 / 30_000.0, 1e-9);
        MergePreviewSession.TargetScale(MergeSize.K8, 15_000, 30_000).Should().BeApproximately(8_192 / 30_000.0, 1e-9);
        MergePreviewSession.TargetScale(MergeSize.K16, 9_000, 3_000).Should().Be(1);

        var small = MergePreviewSession.SizeEstimate(Preview(9_000, 3_000), MergeSize.K16, MergeOutputFormat.Jpeg, 2_000_000_000, 0);
        (small.Feasible, small.SameAsFull, small.Width).Should().Be((true, true, 9_000));
    }

    [Fact]
    public void Grenzen_von_JPEG_TIFF_und_Speicher_nennen_Grund_und_groesste_Stufe()
    {
        var wide = Preview(70_000, 12_000);
        var jpeg = MergePreviewSession.SizeEstimate(wide, MergeSize.Full, MergeOutputFormat.Jpeg, 1, 0);
        jpeg.Feasible.Should().BeFalse();
        jpeg.Reason!.Code.Should().Be("size-reduced:jpeg-edge");
        jpeg.Width.Should().BeLessThanOrEqualTo(WorkerLimits.MaxJpegEdge);
        jpeg.Reason.Text.Should().Contain("70.000 × 12.000");
        MergePreviewSession.SizeEstimate(wide, MergeSize.Full, MergeOutputFormat.Tiff16, 1, 0).Reason!.Code.Should().Be("size-reduced:tiff-edge");
        MergePreviewSession.SizeEstimate(wide, MergeSize.K16, MergeOutputFormat.Jpeg, 1, 0).Feasible.Should().BeTrue("16K passt");

        var kugel = Preview(30_000, 15_000); // 450 MP: TIFF 2,7 GB
        MergePreviewSession.SizeEstimate(kugel, MergeSize.Full, MergeOutputFormat.Tiff16, 1, 0).Feasible.Should().BeTrue();
        var huge = MergePreviewSession.SizeEstimate(Preview(40_000, 20_000), MergeSize.Full, MergeOutputFormat.Tiff16, 1, 0);
        (huge.Feasible, huge.Reason!.Code).Should().Be((false, "size-reduced:tiff-size"));
        (huge.Width * (double)huge.Height * 6).Should().BeLessThan(WorkerLimits.MaxTiffBytes);

        var memory = MergePreviewSession.SizeEstimate(kugel, MergeSize.Full, MergeOutputFormat.Jpeg, 10_000_000_000, 4_000_000_000);
        (memory.Feasible, memory.Reason!.Code).Should().Be((false, "size-reduced:memory"));
        memory.PeakBytes.Should().BeLessThanOrEqualTo(4_000_000_000);
        memory.Scale.Should().BeLessThan(1);
        MergePreviewSession.SizeEstimate(kugel, MergeSize.K8, MergeOutputFormat.Jpeg, 10_000_000_000, 4_000_000_000).Feasible.Should().BeTrue("8K braucht nur ein Viertel");
    }
}
