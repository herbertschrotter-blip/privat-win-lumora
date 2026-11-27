using System.Buffers.Binary;
using System.Text;
using OpenCvSharp;
using Lumora.Imaging.Protocol;

namespace Lumora.Imaging.Worker.Output;

/// <summary>
/// Schreibt das Ergebnis als TIFF 16 bit (ADR-0078 Stufe 3): RGB, unkomprimiert (liest jedes Programm, auch WIC für Vorschaubilder),
/// Streifen zu ≈ 1 MB, Little Endian, eingebettetes sRGB-Profil, Software „Lumora“. EXIF, GPS und XMP hängt Lumora danach an
/// (MergeExifWriter, ohne die Bilddaten zu lesen). Über eine Temp-Datei daneben; klassisches TIFF — über 4 GiB wird nie geschrieben.
/// 8-bit-Bilder werden auf 16 bit gestreckt (× 257).
/// </summary>
internal static class TiffOutput
{
    private const ushort TypeShort = 3, TypeLong = 4, TypeRational = 5, TypeAscii = 2, TypeUndefined = 7;

    public static void Write(Mat image, string path)
    {
        if (image.Width > WorkerLimits.MaxTiffEdge || image.Height > WorkerLimits.MaxTiffEdge)
        {
            throw new WorkerException(WorkerErrorCode.WriteFailed, "Kante über der TIFF-Grenze.");
        }

        int w = image.Width, h = image.Height;
        var rowBytes = (long)w * 6;
        var imageBytes = rowBytes * h;
        if (imageBytes > WorkerLimits.MaxTiffBytes)
        {
            throw new WorkerException(WorkerErrorCode.WriteFailed, "TIFF größer als 4 GiB.");
        }

        var rowsPerStrip = (int)Math.Max(1, Math.Min(h, 1_048_576 / rowBytes));
        var strips = (h + rowsPerStrip - 1) / rowsPerStrip;
        var icc = SrgbProfile.Bytes;
        var software = Encoding.ASCII.GetBytes("Lumora\0");

        // Aufbau: Kopf (8) · Bilddaten · Streifen-Tabellen · Werte · IFD0
        const long dataStart = 8;
        var offsetsAt = dataStart + imageBytes;
        var countsAt = offsetsAt + strips * 4L;
        var bitsAt = countsAt + strips * 4L;
        var resAt = bitsAt + 6;
        var softwareAt = resAt + 16;
        var iccAt = Align(softwareAt + software.Length);
        var ifdAt = Align(iccAt + icc.Length);
        var entries = new List<(ushort Tag, ushort Type, uint Count, uint Value)>
        {
            (256, TypeLong, 1, (uint)w),
            (257, TypeLong, 1, (uint)h),
            (258, TypeShort, 3, (uint)bitsAt),
            (259, TypeShort, 1, 1),
            (262, TypeShort, 1, 2),
            (273, TypeLong, (uint)strips, strips == 1 ? (uint)dataStart : (uint)offsetsAt),
            (274, TypeShort, 1, 1),
            (277, TypeShort, 1, 3),
            (278, TypeLong, 1, (uint)rowsPerStrip),
            (279, TypeLong, (uint)strips, strips == 1 ? (uint)imageBytes : (uint)countsAt),
            (282, TypeRational, 1, (uint)resAt),
            (283, TypeRational, 1, (uint)(resAt + 8)),
            (284, TypeShort, 1, 1),
            (296, TypeShort, 1, 2),
            (305, TypeAscii, (uint)software.Length, (uint)softwareAt),
            (34675, TypeUndefined, (uint)icc.Length, (uint)iccAt),
        };
        if (ifdAt + 2 + entries.Count * 12 + 4 > uint.MaxValue)
        {
            throw new WorkerException(WorkerErrorCode.WriteFailed, "TIFF größer als 4 GiB.");
        }

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var temp = path + ".part";
        try
        {
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                Span<byte> head = stackalloc byte[8];
                head[0] = (byte)'I';
                head[1] = (byte)'I';
                BinaryPrimitives.WriteUInt16LittleEndian(head[2..], 42);
                BinaryPrimitives.WriteUInt32LittleEndian(head[4..], (uint)ifdAt);
                fs.Write(head);
                WritePixels(image, fs, rowsPerStrip);
                var tables = new byte[strips * 8];
                for (var i = 0; i < strips; i++)
                {
                    var rows = Math.Min(rowsPerStrip, h - i * rowsPerStrip);
                    BinaryPrimitives.WriteUInt32LittleEndian(tables.AsSpan(i * 4), (uint)(dataStart + i * rowsPerStrip * rowBytes));
                    BinaryPrimitives.WriteUInt32LittleEndian(tables.AsSpan(strips * 4 + i * 4), (uint)(rows * rowBytes));
                }

                fs.Write(tables);
                Span<byte> bits = stackalloc byte[6];
                BinaryPrimitives.WriteUInt16LittleEndian(bits, 16);
                BinaryPrimitives.WriteUInt16LittleEndian(bits[2..], 16);
                BinaryPrimitives.WriteUInt16LittleEndian(bits[4..], 16);
                fs.Write(bits);
                Span<byte> res = stackalloc byte[16];
                BinaryPrimitives.WriteUInt32LittleEndian(res, 72);
                BinaryPrimitives.WriteUInt32LittleEndian(res[4..], 1);
                BinaryPrimitives.WriteUInt32LittleEndian(res[8..], 72);
                BinaryPrimitives.WriteUInt32LittleEndian(res[12..], 1);
                fs.Write(res);
                fs.Write(software);
                Pad(fs, iccAt);
                fs.Write(icc);
                Pad(fs, ifdAt);
                var ifd = new byte[2 + entries.Count * 12 + 4];
                BinaryPrimitives.WriteUInt16LittleEndian(ifd, (ushort)entries.Count);
                for (var i = 0; i < entries.Count; i++)
                {
                    var (tag, type, count, value) = entries[i];
                    var e = ifd.AsSpan(2 + i * 12, 12);
                    BinaryPrimitives.WriteUInt16LittleEndian(e, tag);
                    BinaryPrimitives.WriteUInt16LittleEndian(e[2..], type);
                    BinaryPrimitives.WriteUInt32LittleEndian(e[4..], count);
                    if (type == TypeShort && count == 1)
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(e[8..], (ushort)value);
                    }
                    else
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(e[8..], value);
                    }
                }

                fs.Write(ifd);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
            {
                // bleibt im Temp-Ordner des Katalogs, Lumora räumt ihn auf
            }

            throw new WorkerException(WorkerErrorCode.WriteFailed, "Ergebnis nicht schreibbar: " + ex.GetType().Name, ex);
        }
    }

    /// <summary>Zeilen als RGB 16 bit (Little Endian), streifenweise aus BGR.</summary>
    private static unsafe void WritePixels(Mat image, Stream output, int rowsPerStrip)
    {
        int w = image.Width, h = image.Height;
        var sixteen = image.Depth() == MatType.CV_16U;
        var buffer = new byte[(long)w * 6 * rowsPerStrip];
        var data = (byte*)image.Data;
        var step = image.Step();
        for (var y0 = 0; y0 < h; y0 += rowsPerStrip)
        {
            var rows = Math.Min(rowsPerStrip, h - y0);
            fixed (byte* bp = buffer)
            {
                var b = bp;
                Parallel.For(0, rows, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(4, WorkerThreads.Count)) }, r =>
                {
                    var dst = (ushort*)(b + (long)r * w * 6);
                    if (sixteen)
                    {
                        var src = (ushort*)(data + (y0 + r) * step);
                        for (var x = 0; x < w; x++)
                        {
                            dst[x * 3] = src[x * 3 + 2];
                            dst[x * 3 + 1] = src[x * 3 + 1];
                            dst[x * 3 + 2] = src[x * 3];
                        }
                    }
                    else
                    {
                        var src = data + (y0 + r) * step;
                        for (var x = 0; x < w; x++)
                        {
                            dst[x * 3] = (ushort)(src[x * 3 + 2] * 257);
                            dst[x * 3 + 1] = (ushort)(src[x * 3 + 1] * 257);
                            dst[x * 3 + 2] = (ushort)(src[x * 3] * 257);
                        }
                    }
                });
            }

            output.Write(buffer, 0, (int)((long)rows * w * 6));
        }
    }

    private static long Align(long position) => (position + 3) & ~3L;

    private static void Pad(Stream s, long target)
    {
        while (s.Position < target)
        {
            s.WriteByte(0);
        }
    }
}

/// <summary>
/// Kleines sRGB-Profil (ICC v2, „sRGB IEC61966-2.1“): Primärfarben D50-angepasst wie das Standardprofil, Weißpunkt D65, Tonkurve als
/// 1 024-Punkte-Tabelle der sRGB-Kurve. Zur Laufzeit erzeugt — keine Profildatei aus dem System und keine im Repo.
/// </summary>
internal static class SrgbProfile
{
    private static readonly Lazy<byte[]> Profile = new(Build);

    public static byte[] Bytes => Profile.Value;

    private static byte[] Build()
    {
        var tags = new List<(string Sig, byte[] Data)>
        {
            ("desc", Desc("sRGB IEC61966-2.1")),
            ("cprt", Text("Public domain (Lumora)")),
            ("wtpt", Xyz(0.95045, 1.0, 1.08905)),
            ("rXYZ", Xyz(0.4360747, 0.2225045, 0.0139322)),
            ("gXYZ", Xyz(0.3850649, 0.7168786, 0.0971045)),
            ("bXYZ", Xyz(0.1430804, 0.0606169, 0.7141733)),
        };
        var curve = Curve();
        tags.Add(("rTRC", curve));
        tags.Add(("gTRC", curve));
        tags.Add(("bTRC", curve));
        using var ms = new MemoryStream();
        var tableSize = 4 + tags.Count * 12;
        var offset = 128 + tableSize;
        var placed = new List<(string Sig, int Offset, int Size)>();
        var data = new MemoryStream();
        var shared = new Dictionary<byte[], int>(ReferenceEqualityComparer.Instance);
        foreach (var (sig, bytes) in tags)
        {
            if (!shared.TryGetValue(bytes, out var at))
            {
                at = offset + (int)data.Length;
                shared[bytes] = at;
                data.Write(bytes);
                while (data.Length % 4 != 0)
                {
                    data.WriteByte(0);
                }
            }

            placed.Add((sig, at, bytes.Length));
        }

        var total = offset + (int)data.Length;
        var header = new byte[128];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)total);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8), 0x02100000);
        Encoding.ASCII.GetBytes("mntr").CopyTo(header, 12);
        Encoding.ASCII.GetBytes("RGB ").CopyTo(header, 16);
        Encoding.ASCII.GetBytes("XYZ ").CopyTo(header, 20);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(24), 2024);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(28), 1);
        Encoding.ASCII.GetBytes("acsp").CopyTo(header, 36);
        Encoding.ASCII.GetBytes("MSFT").CopyTo(header, 40);
        S15(header.AsSpan(68), 0.9642);
        S15(header.AsSpan(72), 1.0);
        S15(header.AsSpan(76), 0.8249);
        ms.Write(header);
        var table = new byte[tableSize];
        BinaryPrimitives.WriteUInt32BigEndian(table, (uint)tags.Count);
        for (var i = 0; i < placed.Count; i++)
        {
            Encoding.ASCII.GetBytes(placed[i].Sig).CopyTo(table, 4 + i * 12);
            BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(8 + i * 12), (uint)placed[i].Offset);
            BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(12 + i * 12), (uint)placed[i].Size);
        }

        ms.Write(table);
        ms.Write(data.ToArray());
        return ms.ToArray();
    }

    private static byte[] Desc(string text)
    {
        var ascii = Encoding.ASCII.GetBytes(text + "\0");
        var b = new byte[12 + ascii.Length + 4 + 4 + 2 + 1 + 67];
        Encoding.ASCII.GetBytes("desc").CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), (uint)ascii.Length);
        ascii.CopyTo(b, 12);
        return b;
    }

    private static byte[] Text(string text)
    {
        var ascii = Encoding.ASCII.GetBytes(text + "\0");
        var b = new byte[8 + ascii.Length];
        Encoding.ASCII.GetBytes("text").CopyTo(b, 0);
        ascii.CopyTo(b, 8);
        return b;
    }

    private static byte[] Xyz(double x, double y, double z)
    {
        var b = new byte[20];
        Encoding.ASCII.GetBytes("XYZ ").CopyTo(b, 0);
        S15(b.AsSpan(8), x);
        S15(b.AsSpan(12), y);
        S15(b.AsSpan(16), z);
        return b;
    }

    private static byte[] Curve()
    {
        const int n = 1024;
        var b = new byte[12 + n * 2];
        Encoding.ASCII.GetBytes("curv").CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), n);
        for (var i = 0; i < n; i++)
        {
            var c = i / (double)(n - 1);
            var l = c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(12 + i * 2), (ushort)Math.Clamp(Math.Round(l * 65535), 0, 65535));
        }

        return b;
    }

    private static void S15(Span<byte> at, double value) => BinaryPrimitives.WriteInt32BigEndian(at, (int)Math.Round(value * 65536));
}
