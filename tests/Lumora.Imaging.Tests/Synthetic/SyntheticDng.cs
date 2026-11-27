using System.Buffers.Binary;
using System.Text;
using OpenCvSharp;

namespace Lumora.Imaging.Tests.Synthetic;

/// <summary>
/// Kleiner DNG-Schreiber für die Tests (ADR-0078 Stufe 3, keine externen Assets): aus einem bekannten sRGB-Bild (8 bit BGR) entsteht
/// ein unkomprimiertes 16-bit-Bayer-DNG wie bei der Drohne — sRGB → linear → XYZ (D65) → Kamera über eine erfundene ColorMatrix,
/// Belichtung, Schwarzwert, Mosaik RGGB, optional Vignettierung samt GainMap (Opcode-Liste 3), Ausrichtung, DJI-Gimbal im XMP.
/// Aufbau wie die DJI-Dateien: IFD0 mit kleiner Vorschau und den Farb-Tags, Rohbild im SubIFD.
/// </summary>
internal static class SyntheticDng
{
    /// <summary>Erfundene Kamera-Matrix XYZ → Kamera (D65), umkehrbar, mit typischen Übersprechungen.</summary>
    public static readonly double[] TestColorMatrix = [0.80, -0.25, -0.05, -0.35, 1.15, 0.20, 0.02, 0.10, 0.55];

    private static readonly double[] SrgbToXyz = [0.4124564, 0.3575761, 0.1804375, 0.2126729, 0.7151522, 0.0721750, 0.0193339, 0.1191920, 0.9503041];

    public sealed record Options
    {
        public double[] ColorMatrix { get; init; } = TestColorMatrix;

        /// <summary>Kamera-Neutral; null = Weiß D65 durch die Matrix (also korrekt).</summary>
        public double[]? Neutral { get; init; }

        /// <summary>Weiß des Bildes (sRGB 255) landet bei diesem Anteil des Rohbereichs (größter Kanal).</summary>
        public double Exposure { get; init; } = 0.5;

        public int Black { get; init; } = 1024;

        public int White { get; init; } = 65535;

        public int Orientation { get; init; } = 1;

        /// <summary>Vignettierung: Anteil des Lichts in der Ecke (1 = keine); mit GainMap, die sie aufhebt.</summary>
        public double Vignette { get; init; } = 1.0;

        /// <summary>GainMap schreiben (hebt die Vignettierung auf).</summary>
        public bool WriteGainMap { get; init; } = true;

        public double? GimbalYaw { get; init; }

        public double? GimbalPitch { get; init; }

        public double Focal35 { get; init; } = 28;

        public string Make { get; init; } = "TestCam";

        public string Model { get; init; } = "TC-DNG";

        public string DateTime { get; init; } = "2024:07:12 10:15:30";

        /// <summary>Faktor auf die Szene je Pixel (z. B. Lichter über Weiß), null = 1.</summary>
        public Func<int, int, double>? Brightness { get; init; }

        /// <summary>DefaultCrop: so viele Pixel Rand je Seite.</summary>
        public int CropMargin { get; init; } = 2;

        /// <summary>BigEndian („MM“) statt Little Endian.</summary>
        public bool BigEndian { get; init; }

        /// <summary>Kompressions-Tag (die Daten bleiben unkomprimiert) — für „nicht unterstützte Variante“.</summary>
        public ushort Compression { get; init; } = 1;

        /// <summary>Kameraprofil: Sättigungsfaktor einer HueSatMap 6 × 2 × 1 (null = ohne Profil).</summary>
        public double? ProfileSaturation { get; init; }

        /// <summary>GPS-Verzeichnis (Breite, Länge, Höhe in m, GPS-Zeit 08:15:32 am 2024-07-12), null = ohne.</summary>
        public (double Lat, double Lon, double Alt)? Gps { get; init; }
    }

    /// <summary>Kamerawerte (linear, vor Belichtung) des sRGB-Weiß.</summary>
    public static double[] CameraWhite(double[] cm)
    {
        var xyz = new[] { 0.95047, 1.0, 1.08883 };
        return [Dot(cm, 0, xyz), Dot(cm, 3, xyz), Dot(cm, 6, xyz)];
    }

    /// <summary>Linearer Faktor, mit dem die Entwicklung (ohne Kurve) das Bild wieder auf sRGB bringt: 1 / (Belichtung · G/max des Weiß).</summary>
    public static double InverseExposure(Options o)
    {
        var w = CameraWhite(o.ColorMatrix);
        return 1 / (o.Exposure * w[1] / w.Max());
    }

    public static void Write(string path, Mat bgr, Options? options = null)
    {
        var o = options ?? new Options();
        int w = bgr.Width, h = bgr.Height;
        var white = CameraWhite(o.ColorMatrix);
        var max = white.Max();
        var neutral = o.Neutral ?? [white[0] / white[1], 1, white[2] / white[1]];
        var raw = new ushort[w * h];
        int[] pattern = [0, 1, 1, 2];
        var lin = Enumerable.Range(0, 256).Select(v =>
        {
            var c = v / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }).ToArray();
        double cx = (w - 1) / 2.0, cy = (h - 1) / 2.0, rMax = Math.Sqrt(cx * cx + cy * cy);
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var p = bgr.At<Vec3b>(y, x);
                double r = lin[p.Item2], g = lin[p.Item1], b = lin[p.Item0];
                var xyz = new[] { SrgbToXyz[0] * r + SrgbToXyz[1] * g + SrgbToXyz[2] * b, SrgbToXyz[3] * r + SrgbToXyz[4] * g + SrgbToXyz[5] * b, SrgbToXyz[6] * r + SrgbToXyz[7] * g + SrgbToXyz[8] * b };
                var c = pattern[(y & 1) * 2 + (x & 1)];
                var cam = Dot(o.ColorMatrix, c * 3, xyz);
                var rr = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) / rMax;
                var vignette = 1 - (1 - o.Vignette) * rr * rr;
                var light = o.Exposure * cam / max * vignette * (o.Brightness?.Invoke(x, y) ?? 1);
                raw[y * w + x] = (ushort)Math.Clamp(Math.Round(o.Black + light * (o.White - o.Black)), 0, o.White);
            }
        }

        var gainMap = o.Vignette < 1 && o.WriteGainMap ? GainMapOpcode(w, h, o.Vignette) : null;
        WriteFile(path, w, h, raw, neutral, gainMap, o);
    }

    private static double Dot(double[] m, int row, double[] v) => m[row] * v[0] + m[row + 1] * v[1] + m[row + 2] * v[2];

    /// <summary>Opcode-Liste 3 mit einer GainMap 9 × 9 (eine Ebene) — Kehrwert der Vignettierung.</summary>
    private static byte[] GainMapOpcode(int w, int h, double vignette)
    {
        const int n = 9;
        var data = new byte[76 + n * n * 4];
        void U(int at, uint v) => BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(at), v);
        void D(int at, double v) => BinaryPrimitives.WriteDoubleBigEndian(data.AsSpan(at), v);
        U(0, 0);
        U(4, 0);
        U(8, (uint)h);
        U(12, (uint)w);
        U(16, 0);
        U(20, 3);
        U(24, 1);
        U(28, 1);
        U(32, n);
        U(36, n);
        D(40, 1.0 / (n - 1));
        D(48, 1.0 / (n - 1));
        D(56, 0);
        D(64, 0);
        U(72, 1);
        double cx = (w - 1) / 2.0, cy = (h - 1) / 2.0, rMax = Math.Sqrt(cx * cx + cy * cy);
        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j < n; j++)
            {
                double y = i / (double)(n - 1) * h - 0.5, x = j / (double)(n - 1) * w - 0.5;
                var rr = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) / rMax;
                var gain = 1 / (1 - (1 - vignette) * rr * rr);
                BinaryPrimitives.WriteSingleBigEndian(data.AsSpan(76 + (i * n + j) * 4), (float)gain);
            }
        }

        var list = new byte[4 + 16 + data.Length];
        BinaryPrimitives.WriteUInt32BigEndian(list, 1);
        BinaryPrimitives.WriteUInt32BigEndian(list.AsSpan(4), 9);
        BinaryPrimitives.WriteUInt32BigEndian(list.AsSpan(8), 0x01030000);
        BinaryPrimitives.WriteUInt32BigEndian(list.AsSpan(12), 0);
        BinaryPrimitives.WriteUInt32BigEndian(list.AsSpan(16), (uint)data.Length);
        data.CopyTo(list, 20);
        return list;
    }

    // ------------------------------------------------------------------ TIFF/DNG schreiben

    private sealed record Tag(ushort Id, ushort Type, uint Count, byte[] Value);

    private static void WriteFile(string path, int w, int h, ushort[] raw, double[] neutral, byte[]? opcodes, Options o)
    {
        var little = !o.BigEndian;
        using var ms = new MemoryStream();
        // Kopf, Platz für die Daten folgt
        ms.Write(little ? "II"u8 : "MM"u8);
        Write16(ms, 42, little);
        Write32(ms, 0, little); // IFD0-Zeiger später
        // Vorschau 16 × 12 RGB 8 bit
        var previewOffset = ms.Position;
        ms.Write(new byte[16 * 12 * 3]);
        // Rohbild
        var rawOffset = ms.Position;
        foreach (var v in raw)
        {
            Write16(ms, v, little);
        }

        var exifOffset = ms.Position + (ms.Position % 2);
        WriteIfd(ms, [
            Ascii(36867, o.DateTime),
            Rational(33434, 1, 1000, little),
            Rational(33437, 28, 10, little),
            Short(34855, 100, little),
            Short(41989, (ushort)o.Focal35, little),
        ], little, 0);
        long? gpsOffset = null;
        if (o.Gps is { } gps)
        {
            gpsOffset = ms.Position + (ms.Position % 2);
            uint[] Dms(double v)
            {
                var milli = (long)Math.Round(Math.Abs(v) * 3_600_000.0);
                return [(uint)(milli / 3_600_000), 1, (uint)(milli % 3_600_000 / 60_000), 1, (uint)(milli % 60_000), 1000];
            }

            WriteIfd(ms, [
                new Tag(0, 1, 4, [2, 3, 0, 0]),
                Ascii(1, gps.Lat < 0 ? "S" : "N"),
                new Tag(2, 5, 3, Longs(little, Dms(gps.Lat))),
                Ascii(3, gps.Lon < 0 ? "W" : "E"),
                new Tag(4, 5, 3, Longs(little, Dms(gps.Lon))),
                new Tag(5, 1, 1, [0]),
                Rational(6, (uint)Math.Round(gps.Alt * 10), 10, little),
                new Tag(7, 5, 3, Longs(little, 8, 1, 15, 1, 32, 1)),
                Ascii(29, "2024:07:12"),
            ], little, 0);
        }

        var rawIfdOffset = ms.Position + (ms.Position % 2);
        var cropX = o.CropMargin;
        var tags = new List<Tag>
        {
            Long(254, 0, little),
            Long(256, (uint)w, little),
            Long(257, (uint)h, little),
            Short(258, 16, little),
            Short(259, o.Compression, little),
            Short(262, 32803, little),
            Long(273, (uint)rawOffset, little),
            Short(277, 1, little),
            Long(278, (uint)h, little),
            Long(279, (uint)(w * h * 2), little),
            Short(284, 1, little),
            new(33421, 3, 2, Shorts(little, 2, 2)),
            new(33422, 1, 4, [0, 1, 1, 2]),
            new(50710, 1, 3, [0, 1, 2]),
            Short(50711, 1, little),
            new(50713, 3, 2, Shorts(little, 2, 2)),
            new(50714, 4, 4, Longs(little, (uint)o.Black, (uint)o.Black, (uint)o.Black, (uint)o.Black)),
            Long(50717, (uint)o.White, little),
            new(50719, 4, 2, Longs(little, (uint)cropX, (uint)cropX)),
            new(50720, 4, 2, Longs(little, (uint)(w - 2 * cropX), (uint)(h - 2 * cropX))),
            new(50829, 4, 4, Longs(little, 0, 0, (uint)h, (uint)w)),
        };
        if (opcodes is not null)
        {
            tags.Add(new Tag(51022, 7, (uint)opcodes.Length, opcodes));
        }

        WriteIfd(ms, tags, little, 0);
        var ifd0Offset = ms.Position + (ms.Position % 2);
        var xmp = o.GimbalYaw is { } yaw && o.GimbalPitch is { } pitch
            ? Encoding.UTF8.GetBytes($"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description xmlns:drone-dji=\"http://www.dji.com/drone-dji/1.0/\" drone-dji:GimbalYawDegree=\"{yaw.ToString("+0.0;-0.0", System.Globalization.CultureInfo.InvariantCulture)}\" drone-dji:GimbalPitchDegree=\"{pitch.ToString("+0.0;-0.0", System.Globalization.CultureInfo.InvariantCulture)}\" drone-dji:GimbalRollDegree=\"+0.0\"/></rdf:RDF></x:xmpmeta>")
            : null;
        var ifd0 = new List<Tag>
        {
            Long(254, 1, little),
            Long(256, 16, little),
            Long(257, 12, little),
            new(258, 3, 3, Shorts(little, 8, 8, 8)),
            Short(259, 1, little),
            Short(262, 2, little),
            Ascii(271, o.Make),
            Ascii(272, o.Model),
            Long(273, (uint)previewOffset, little),
            Short(274, (ushort)o.Orientation, little),
            Short(277, 3, little),
            Long(278, 12, little),
            Long(279, 16 * 12 * 3, little),
            Short(284, 1, little),
            Ascii(306, o.DateTime),
            Long(330, (uint)rawIfdOffset, little),
            Long(34665, (uint)exifOffset, little),
            new(50706, 1, 4, [1, 4, 0, 0]),
            Ascii(50708, o.Make + " " + o.Model),
            new(50721, 10, 9, SRationals(little, o.ColorMatrix)),
            new(50728, 5, 3, Rationals(little, neutral)),
            Short(50778, 21, little),
        };
        if (xmp is not null)
        {
            ifd0.Add(new Tag(700, 1, (uint)xmp.Length, xmp));
        }

        if (gpsOffset is { } go)
        {
            ifd0.Add(Long(34853, (uint)go, little));
        }

        if (o.ProfileSaturation is { } sat)
        {
            // 6 Farbtöne × 2 Sättigungsstufen × 1: Grau bleibt (Stufe 0: Faktor 1), volle Sättigung × sat
            ifd0.Add(new Tag(50937, 4, 3, Longs(little, 6, 2, 1)));
            var floats = new List<float>();
            for (var hue = 0; hue < 6; hue++)
            {
                floats.AddRange([0f, 1f, 1f, 0f, (float)sat, 1f]);
            }

            var mapBytes = new byte[floats.Count * 4];
            for (var i = 0; i < floats.Count; i++)
            {
                if (little)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(mapBytes.AsSpan(i * 4), floats[i]);
                }
                else
                {
                    BinaryPrimitives.WriteSingleBigEndian(mapBytes.AsSpan(i * 4), floats[i]);
                }
            }

            ifd0.Add(new Tag(50938, 11, (uint)floats.Count, mapBytes));
        }

        WriteIfd(ms, ifd0, little, 0);
        var bytes = ms.ToArray();
        if (little)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)ifd0Offset);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4), (uint)ifd0Offset);
        }

        File.WriteAllBytes(path, bytes);
    }

    private static void WriteIfd(MemoryStream ms, List<Tag> tags, bool little, uint next)
    {
        if (ms.Position % 2 == 1)
        {
            ms.WriteByte(0);
        }

        var start = ms.Position;
        var sorted = tags.OrderBy(t => t.Id).ToList();
        var dataStart = start + 2 + sorted.Count * 12 + 4;
        var data = new MemoryStream();
        var entries = new MemoryStream();
        foreach (var t in sorted)
        {
            Write16(entries, t.Id, little);
            Write16(entries, t.Type, little);
            Write32(entries, t.Count, little);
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

                Write32(entries, (uint)(dataStart + data.Length), little);
                data.Write(t.Value);
            }
        }

        Write16(ms, (ushort)sorted.Count, little);
        ms.Write(entries.ToArray());
        Write32(ms, next, little);
        ms.Write(data.ToArray());
    }

    private static Tag Short(ushort id, ushort v, bool little) => new(id, 3, 1, Shorts(little, v));

    private static Tag Long(ushort id, uint v, bool little) => new(id, 4, 1, Longs(little, v));

    private static Tag Ascii(ushort id, string text) => new(id, 2, (uint)(text.Length + 1), Encoding.ASCII.GetBytes(text + "\0"));

    private static Tag Rational(ushort id, uint n, uint d, bool little) => new(id, 5, 1, Longs(little, n, d));

    private static byte[] Shorts(bool little, params ushort[] v)
    {
        var b = new byte[v.Length * 2];
        for (var i = 0; i < v.Length; i++)
        {
            if (little)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(i * 2), v[i]);
            }
            else
            {
                BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(i * 2), v[i]);
            }
        }

        return b;
    }

    private static byte[] Longs(bool little, params uint[] v)
    {
        var b = new byte[v.Length * 4];
        for (var i = 0; i < v.Length; i++)
        {
            if (little)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(i * 4), v[i]);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(i * 4), v[i]);
            }
        }

        return b;
    }

    private static byte[] Rationals(bool little, double[] v) => Longs(little, v.SelectMany(x => new[] { (uint)Math.Round(x * 1_000_000), 1_000_000u }).ToArray());

    private static byte[] SRationals(bool little, double[] v) => Longs(little, v.SelectMany(x => new[] { unchecked((uint)(int)Math.Round(x * 10_000)), 10_000u }).ToArray());

    private static void Write16(Stream s, ushort v, bool little)
    {
        Span<byte> b = stackalloc byte[2];
        if (little)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(b, v);
        }

        s.Write(b);
    }

    private static void Write32(Stream s, uint v, bool little)
    {
        Span<byte> b = stackalloc byte[4];
        if (little)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(b, v);
        }

        s.Write(b);
    }
}
