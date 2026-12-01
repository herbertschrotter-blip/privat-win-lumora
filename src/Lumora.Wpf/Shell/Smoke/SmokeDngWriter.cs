using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Lumora.Shell.Smoke;

/// <summary>
/// Kleiner DNG-Schreiber nur für den Rauchtest (ADR-0078 Stufe 3 Teil B, Punkt 18: keine externen Assets). Er liegt hier im Rauchtest-Code
/// von <c>Lumora.Wpf</c>, weil der Rauchtest in Lumora.exe läuft und das Testprojekt (<c>SyntheticDng</c> in <c>Lumora.Imaging.Tests</c>) nicht
/// erreicht; in <c>Lumora.Imaging</c>/<c>.Protocol</c> wäre er Produktivcode, den keine Funktion braucht. Gebaut nach demselben Muster wie
/// <c>SyntheticDng</c>, nur das Nötigste: ein sRGB-Bild (WPF) → linear → XYZ (D65) → Kamera über eine erfundene ColorMatrix → Mosaik RGGB,
/// 16 bit unkomprimiert, ein Streifen, Intel; IFD0 mit kleiner Vorschau und den Farb-Tags, Rohbild im SubIFD, EXIF mit Aufnahmezeit.
/// </summary>
internal static class SmokeDngWriter
{
    /// <summary>Erfundene Kamera-Matrix XYZ → Kamera (D65), umkehrbar.</summary>
    private static readonly double[] ColorMatrix = [0.80, -0.25, -0.05, -0.35, 1.15, 0.20, 0.02, 0.10, 0.55];

    private static readonly double[] SrgbToXyz = [0.4124564, 0.3575761, 0.1804375, 0.2126729, 0.7151522, 0.0721750, 0.0193339, 0.1191920, 0.9503041];

    private const int Black = 1024;
    private const int White = 65535;
    private const double Exposure = 0.5;

    /// <summary>Schreibt <paramref name="image"/> als unkomprimiertes 16-bit-Bayer-DNG; <paramref name="dateTime"/> im EXIF-Format „yyyy:MM:dd HH:mm:ss“.</summary>
    public static void Write(string path, BitmapSource image, string dateTime)
    {
        var bgra = image.Format == PixelFormats.Bgra32 ? image : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth & ~1, h = bgra.PixelHeight & ~1; // gerade Maße (2 × 2-Muster)
        var stride = bgra.PixelWidth * 4;
        var pixels = new byte[stride * bgra.PixelHeight];
        bgra.CopyPixels(pixels, stride, 0);

        var white = new[] { Dot(0, [0.95047, 1.0, 1.08883]), Dot(3, [0.95047, 1.0, 1.08883]), Dot(6, [0.95047, 1.0, 1.08883]) };
        var max = white.Max();
        var neutral = new[] { white[0] / white[1], 1.0, white[2] / white[1] };
        var lin = Enumerable.Range(0, 256).Select(v =>
        {
            var c = v / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }).ToArray();
        int[] pattern = [0, 1, 1, 2];
        var raw = new byte[w * h * 2];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var o = y * stride + x * 4;
                double b = lin[pixels[o]], g = lin[pixels[o + 1]], r = lin[pixels[o + 2]];
                double[] xyz = [SrgbToXyz[0] * r + SrgbToXyz[1] * g + SrgbToXyz[2] * b, SrgbToXyz[3] * r + SrgbToXyz[4] * g + SrgbToXyz[5] * b, SrgbToXyz[6] * r + SrgbToXyz[7] * g + SrgbToXyz[8] * b];
                var channel = pattern[(y & 1) * 2 + (x & 1)];
                var light = Exposure * Dot(channel * 3, xyz) / max;
                BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan((y * w + x) * 2), (ushort)Math.Clamp(Math.Round(Black + light * (White - Black)), 0, White));
            }
        }

        WriteFile(path, w, h, raw, neutral, dateTime);
    }

    private static double Dot(int row, double[] v) => ColorMatrix[row] * v[0] + ColorMatrix[row + 1] * v[1] + ColorMatrix[row + 2] * v[2];

    private sealed record Tag(ushort Id, ushort Type, uint Count, byte[] Value);

    private static void WriteFile(string path, int w, int h, byte[] raw, double[] neutral, string dateTime)
    {
        using var ms = new MemoryStream();
        ms.Write("II"u8);
        Write16(ms, 42);
        Write32(ms, 0); // IFD0-Zeiger später
        var previewOffset = ms.Position;
        ms.Write(new byte[16 * 12 * 3]); // Vorschau 16 × 12 RGB (grau)
        var rawOffset = ms.Position;
        ms.Write(raw);

        var exifOffset = ms.Position + (ms.Position % 2);
        WriteIfd(ms, [Ascii(36867, dateTime), Rational(33434, 1, 1000), Rational(33437, 28, 10), Short(34855, 100), Short(41989, 28)]);

        var rawIfdOffset = ms.Position + (ms.Position % 2);
        const int crop = 2;
        WriteIfd(ms,
        [
            Long(254, 0), Long(256, (uint)w), Long(257, (uint)h), Short(258, 16), Short(259, 1), Short(262, 32803), Long(273, (uint)rawOffset),
            Short(277, 1), Long(278, (uint)h), Long(279, (uint)raw.Length), Short(284, 1),
            new(33421, 3, 2, Shorts(2, 2)), new(33422, 1, 4, [0, 1, 1, 2]), new(50710, 1, 3, [0, 1, 2]), Short(50711, 1),
            new(50713, 3, 2, Shorts(2, 2)), new(50714, 4, 4, Longs(Black, Black, Black, Black)), Long(50717, White),
            new(50719, 4, 2, Longs(crop, crop)), new(50720, 4, 2, Longs((uint)(w - 2 * crop), (uint)(h - 2 * crop))), new(50829, 4, 4, Longs(0, 0, (uint)h, (uint)w)),
        ]);

        var ifd0Offset = ms.Position + (ms.Position % 2);
        WriteIfd(ms,
        [
            Long(254, 1), Long(256, 16), Long(257, 12), new(258, 3, 3, Shorts(8, 8, 8)), Short(259, 1), Short(262, 2), Ascii(271, "SmokeCam"), Ascii(272, "SC-DNG"),
            Long(273, (uint)previewOffset), Short(274, 1), Short(277, 3), Long(278, 12), Long(279, 16 * 12 * 3), Short(284, 1), Ascii(306, dateTime),
            Long(330, (uint)rawIfdOffset), Long(34665, (uint)exifOffset), new(50706, 1, 4, [1, 4, 0, 0]), Ascii(50708, "SmokeCam SC-DNG"),
            new(50721, 10, 9, SRationals(ColorMatrix)), new(50728, 5, 3, Rationals(neutral)), Short(50778, 21),
        ]);
        var bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)ifd0Offset);
        File.WriteAllBytes(path, bytes);
    }

    private static void WriteIfd(MemoryStream ms, List<Tag> tags)
    {
        if (ms.Position % 2 == 1)
        {
            ms.WriteByte(0);
        }

        var start = ms.Position;
        var sorted = tags.OrderBy(t => t.Id).ToList();
        var dataStart = start + 2 + sorted.Count * 12 + 4;
        using var data = new MemoryStream();
        using var entries = new MemoryStream();
        foreach (var t in sorted)
        {
            Write16(entries, t.Id);
            Write16(entries, t.Type);
            Write32(entries, t.Count);
            if (t.Value.Length <= 4)
            {
                var v = new byte[4];
                t.Value.CopyTo(v, 0);
                entries.Write(v);
            }
            else
            {
                if (data.Length % 2 == 1)
                {
                    data.WriteByte(0);
                }

                Write32(entries, (uint)(dataStart + data.Length));
                data.Write(t.Value);
            }
        }

        Write16(ms, (ushort)sorted.Count);
        ms.Write(entries.ToArray());
        Write32(ms, 0);
        ms.Write(data.ToArray());
    }

    private static Tag Short(ushort id, ushort v) => new(id, 3, 1, Shorts(v));

    private static Tag Long(ushort id, uint v) => new(id, 4, 1, Longs(v));

    private static Tag Ascii(ushort id, string text) => new(id, 2, (uint)(text.Length + 1), Encoding.ASCII.GetBytes(text + "\0"));

    private static Tag Rational(ushort id, uint n, uint d) => new(id, 5, 1, Longs(n, d));

    private static byte[] Shorts(params ushort[] v)
    {
        var b = new byte[v.Length * 2];
        for (var i = 0; i < v.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(i * 2), v[i]);
        }

        return b;
    }

    private static byte[] Longs(params uint[] v)
    {
        var b = new byte[v.Length * 4];
        for (var i = 0; i < v.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(i * 4), v[i]);
        }

        return b;
    }

    private static byte[] Rationals(double[] v) => Longs(v.SelectMany(x => new[] { (uint)Math.Round(x * 1_000_000), 1_000_000u }).ToArray());

    private static byte[] SRationals(double[] v) => Longs(v.SelectMany(x => new[] { unchecked((uint)(int)Math.Round(x * 10_000)), 10_000u }).ToArray());

    private static void Write16(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        s.Write(b);
    }

    private static void Write32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        s.Write(b);
    }
}
