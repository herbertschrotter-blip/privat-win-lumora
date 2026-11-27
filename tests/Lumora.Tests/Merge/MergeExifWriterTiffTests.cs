using System.Buffers.Binary;
using System.Text;
using Lumora.Services.Enhance;
using Lumora.Services.Metadata;

namespace Lumora.Tests.Merge;

/// <summary>
/// Aufnahmedaten eines TIFF-Ergebnisses (ADR-0078 Stufe 3): EXIF, das ganze GPS-Verzeichnis der Ortsquelle (auch aus einem DNG/TIFF) und
/// XMP werden hinten angehängt; die Bilddaten und die Bild-Einträge (Streifen, Profil) bleiben Byte für Byte, der Kopf zeigt auf das
/// neue IFD0. Kein Lesen der Bilddaten.
/// </summary>
public sealed class MergeExifWriterTiffTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Lumora.Tests", "tiff-" + Guid.NewGuid().ToString("N"));

    public MergeExifWriterTiffTests() => Directory.CreateDirectory(_dir);

    /// <summary>Kleines TIFF 16 bit RGB wie der Hilfsprozess (Little Endian, Profil-Tag), optional mit GPS-Verzeichnis (wie ein DNG der Drohne).</summary>
    internal static byte[] Tiff(int w, int h, bool withGps = false)
    {
        var pixels = new byte[w * h * 6];
        new Random(3).NextBytes(pixels);
        var icc = Encoding.ASCII.GetBytes("sRGB-Platzhalterprofil-nur-fuer-den-Test");
        using var ms = new MemoryStream();
        ms.Write("II*\0"u8);
        ms.Write(new byte[4]);
        var data = ms.Position;
        ms.Write(pixels);
        var bits = ms.Position;
        ms.Write([16, 0, 16, 0, 16, 0]);
        var iccAt = ms.Position;
        ms.Write(icc);
        if (ms.Position % 2 == 1)
        {
            ms.WriteByte(0);
        }

        long gpsAt = 0;
        if (withGps)
        {
            gpsAt = ms.Position;
            var gps = new List<(ushort, ushort, uint, byte[])>
            {
                (0, 1, 4, [2, 3, 0, 0]),
                (1, 2, 2, "N\0"u8.ToArray()),
                (2, 5, 3, Rationals(47, 1, 30, 1, 0, 1)),
                (3, 2, 2, "E\0"u8.ToArray()),
                (4, 5, 3, Rationals(13, 1, 30, 1, 0, 1)),
                (5, 1, 1, [0]),
                (6, 5, 1, Rationals(21000, 10)),
                (7, 5, 3, Rationals(8, 1, 15, 1, 32, 1)),
                (29, 2, 11, "2024:07:12\0"u8.ToArray()),
            };
            WriteDirectory(ms, gps);
        }

        var ifd = ms.Position;
        var entries = new List<(ushort, ushort, uint, byte[])>
        {
            (256, 4, 1, U32(w)),
            (257, 4, 1, U32(h)),
            (258, 3, 3, U32((int)bits)),
            (259, 3, 1, [1, 0, 0, 0]),
            (262, 3, 1, [2, 0, 0, 0]),
            (273, 4, 1, U32((int)data)),
            (277, 3, 1, [3, 0, 0, 0]),
            (278, 4, 1, U32(h)),
            (279, 4, 1, U32(pixels.Length)),
            (34675, 7, (uint)icc.Length, U32((int)iccAt)),
        };
        if (withGps)
        {
            entries.Add((34853, 4, 1, U32((int)gpsAt)));
        }

        WriteDirectory(ms, entries);
        var bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)ifd);
        return bytes;
    }

    private static void WriteDirectory(MemoryStream ms, List<(ushort Tag, ushort Type, uint Count, byte[] Value)> entries)
    {
        var start = ms.Position;
        var dataAt = start + 2 + entries.Count * 12 + 4;
        var blob = new MemoryStream();
        var dir = new MemoryStream();
        dir.Write(BitConverter.GetBytes((ushort)entries.Count));
        foreach (var (tag, type, count, value) in entries.OrderBy(e => e.Tag))
        {
            dir.Write(BitConverter.GetBytes(tag));
            dir.Write(BitConverter.GetBytes(type));
            dir.Write(BitConverter.GetBytes(count));
            if (value.Length <= 4)
            {
                var v = new byte[4];
                value.CopyTo(v, 0);
                dir.Write(v);
            }
            else
            {
                dir.Write(BitConverter.GetBytes((uint)(dataAt + blob.Length)));
                blob.Write(value);
                if (blob.Length % 2 == 1)
                {
                    blob.WriteByte(0);
                }
            }
        }

        dir.Write(new byte[4]);
        ms.Write(dir.ToArray());
        ms.Write(blob.ToArray());
    }

    private static byte[] U32(int v) => BitConverter.GetBytes((uint)v);

    private static byte[] Rationals(params uint[] v) => v.SelectMany(BitConverter.GetBytes).ToArray();

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static MergeExifInput Input(string? primary, string? gps, GeoCoordinate? fallback = null) => new(
        primary, gps, fallback, new DateTime(2024, 7, 12, 10, 15, 30), 120, "TestCam TC-DNG", 64, 32, "Panorama", 26, Equirectangular: true);

    [Fact]
    public void Haengt_EXIF_GPS_und_XMP_an_ohne_die_Bilddaten_anzufassen()
    {
        var original = Tiff(64, 32);
        var target = Write("ergebnis.tif", original);
        // Ortsquelle: ein DNG/TIFF mit ganzem GPS-Verzeichnis (Höhe, GPS-Zeit)
        var gpsSource = Write("quelle.dng", Tiff(8, 8, withGps: true));

        MergeExifWriter.WriteTiff(target, Input(gpsSource, gpsSource)).Should().BeTrue();

        var after = File.ReadAllBytes(target);
        after.AsSpan(8, 64 * 32 * 6 + 6).SequenceEqual(original.AsSpan(8, 64 * 32 * 6 + 6)).Should().BeTrue("Bilddaten Byte für Byte gleich");
        BinaryPrimitives.ReadUInt32LittleEndian(after.AsSpan(4)).Should().BeGreaterThan((uint)original.Length - 1, "neues IFD0 hinten angehängt");
        MediaDateReader.Read(target)!.Value.Local.Should().Be(new DateTime(2024, 7, 12, 10, 15, 30));
        var details = ExifGpsDetailsReader.Read(target)!.Value;
        details.HasAltitude.Should().BeTrue("ganzes GPS-Verzeichnis der Ortsquelle");
        details.GpsTimeUtc.Should().Be(new DateTime(2024, 7, 12, 8, 15, 32, DateTimeKind.Utc));
        MediaGpsReader.Read(target)!.Value.Coordinate.Latitude.Should().BeApproximately(47.5, 1e-6);
        var text = Encoding.UTF8.GetString(after);
        text.Should().Contain("xmp:CreatorTool=\"Lumora\"").And.Contain("lumora:SourceCount=\"26\"").And.Contain("GPano:ProjectionType=\"equirectangular\"");
        text.Should().Contain("sRGB-Platzhalterprofil", "das Profil des Hilfsprozesses bleibt");
    }

    [Fact]
    public void Ohne_GPS_in_der_Datei_gilt_der_Ort_aus_dem_Katalog_und_ein_Nicht_TIFF_bleibt_unberuehrt()
    {
        var target = Write("ergebnis.tif", Tiff(16, 8));
        MergeExifWriter.WriteTiff(target, Input(null, null, new GeoCoordinate(46.25, 11.75))).Should().BeTrue();
        MediaGpsReader.Read(target)!.Value.Coordinate.Longitude.Should().BeApproximately(11.75, 1e-6);
        ExifGpsDetailsReader.Read(target)!.Value.HasAltitude.Should().BeFalse();

        var jpeg = Write("x.tif", [0xFF, 0xD8, 0xFF, 0xD9]);
        MergeExifWriter.WriteTiff(jpeg, Input(null, null)).Should().BeFalse();
        File.ReadAllBytes(jpeg).Should().Equal(0xFF, 0xD8, 0xFF, 0xD9);
    }

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
