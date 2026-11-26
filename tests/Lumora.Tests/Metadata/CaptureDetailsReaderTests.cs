using Lumora.Services.Metadata;

namespace Lumora.Tests.Metadata;

/// <summary>
/// Aufnahmeangaben der Serien-Erkennung (ADR-0078 Punkt 4, Stufe B): EXIF-Belichtung, Brennweite KB, Fokusabstand, SubSec und
/// DJI-Gimbal aus dem XMP — im JPEG aus dem eigenen APP1-Segment, im DNG aus Tag 700; in beiden Byte-Reihenfolgen; aus demselben
/// Öffnen wie Datum und GPS (<see cref="FileMetadataProbe"/>).
/// </summary>
public sealed class CaptureDetailsReaderTests : IDisposable
{
    private static readonly DateTime Taken = new(2025, 6, 14, 10, 20, 30);
    private readonly string _dir = Directory.CreateTempSubdirectory("lumora-capture-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Jpeg_liefert_Belichtung_Brennweite_SubSec_und_Gimbal_aus_dem_XMP_Segment(bool little)
    {
        var bytes = CaptureTestFiles.Jpeg("DJI", "FC3170", Taken,
            new CaptureTestFiles.Exposure(Time: 1 / 250.0, FNumber: 2.8, Iso: 400, Bias: -0.7, Mode: 2, Focal35: 24, Distance: 3.5, SubSec: "42"),
            new DjiGimbal(45.2, -17.0, 0.1, 44.9), little: little);

        var details = CaptureDetailsReader.Read(new MemoryStream(bytes));

        details.Should().NotBeNull();
        var d = details!.Value;
        d.ExposureTime.Should().BeApproximately(0.004, 1e-6);
        d.FNumber.Should().BeApproximately(2.8, 1e-6);
        d.Iso.Should().Be(400);
        d.ExposureBias.Should().BeApproximately(-0.7, 1e-6);
        d.ExposureMode.Should().Be(2);
        d.FocalLength35.Should().Be(24);
        d.FocusDistance.Should().BeApproximately(3.5, 1e-6);
        d.SubSecMs.Should().Be(420, "„42“ ist ein Bruchteil der Sekunde: 0,42 s");
        d.HasGimbal.Should().BeTrue();
        d.GimbalYaw.Should().BeApproximately(45.2, 1e-9);
        d.GimbalPitch.Should().BeApproximately(-17.0, 1e-9);
        d.GimbalRoll.Should().BeApproximately(0.1, 1e-9);
        d.FlightYaw.Should().BeApproximately(44.9, 1e-9);
    }

    [Fact]
    public void Dng_liefert_den_Gimbal_aus_Tag_700_und_die_Belichtung_aus_dem_EXIF()
    {
        var bytes = CaptureTestFiles.Dng("Hasselblad", "L1D-20c", Taken, new CaptureTestFiles.Exposure(Time: 1 / 8000.0, FNumber: 4, Iso: 100), new DjiGimbal(-159.5, -75.0, 0, null));

        var d = CaptureDetailsReader.Read(new MemoryStream(bytes))!.Value;

        d.GimbalYaw.Should().BeApproximately(-159.5, 1e-9);
        d.GimbalPitch.Should().BeApproximately(-75.0, 1e-9);
        d.ExposureTime.Should().BeApproximately(1 / 8000.0, 1e-7);
        d.Iso.Should().Be(100);
    }

    [Fact]
    public void Gimbal_in_Element_Schreibweise_wird_gelesen()
    {
        var bytes = CaptureTestFiles.Jpeg("DJI", "FC220", Taken, null, new DjiGimbal(90, -30, 0, null), xmpElements: true);

        var d = CaptureDetailsReader.Read(new MemoryStream(bytes))!.Value;

        d.GimbalYaw.Should().Be(90);
        d.GimbalPitch.Should().Be(-30);
    }

    [Fact]
    public void Ohne_EXIF_und_ohne_XMP_gibt_es_keine_Angaben_und_keine_Ausnahme()
    {
        CaptureDetailsReader.Read(new MemoryStream(Lumora.Tests.Merge.ExifTestJpeg.Plain())).Should().BeNull();
        CaptureDetailsReader.Read(new MemoryStream([1, 2, 3])).Should().BeNull();
        CaptureDetailsReader.ParseGimbal("<x drone-dji:GimbalYawDegree=\"abc\"/>").Should().BeNull();
    }

    [Theory]
    [InlineData("5", 500)]
    [InlineData("05", 50)]
    [InlineData("123456", 123)]
    [InlineData(" 7 ", 700)]
    [InlineData("", null)]
    [InlineData("x", null)]
    public void SubSec_ist_ein_Bruchteil_der_Sekunde(string text, int? expected)
        => CaptureDetailsReader.ParseSubSec(text).Should().Be(expected);

    [Fact]
    public void Der_Probe_liefert_die_Angaben_aus_demselben_Oeffnen_und_aus_dem_Gedaechtnis()
    {
        var path = Path.Combine(_dir, "a.jpg");
        File.WriteAllBytes(path, CaptureTestFiles.Jpeg("DJI", "FC3170", Taken, new CaptureTestFiles.Exposure(Iso: 200), new DjiGimbal(10, 0, 0, null)));
        var probe = new FileMetadataProbe();

        var first = probe.Read(path);
        var second = probe.Read(path);

        first.MediaDate.Should().NotBeNull();
        first.Capture!.Value.Iso.Should().Be(200);
        first.Capture.Value.GimbalYaw.Should().Be(10);
        second.Should().BeSameAs(first);
        probe.Reads.Should().Be(1, "Datum, Orte, Genauigkeit und Serien teilen sich ein Öffnen");
    }
}
