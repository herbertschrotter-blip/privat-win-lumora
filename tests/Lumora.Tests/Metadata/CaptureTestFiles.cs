using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Lumora.Services.Metadata;

namespace Lumora.Tests.Metadata;

/// <summary>
/// Baut Testdateien mit Aufnahmeangaben für die Serien-Erkennung (ADR-0078 Stufe B): JPEG mit EXIF-Segment und eigenem
/// XMP-Segment bzw. eine DNG-förmige TIFF-Datei mit dem XMP in Tag 700 — Belichtung, Blende, ISO, Korrektur, Modus, Brennweite KB,
/// Fokusabstand, SubSec und DJI-Gimbal. Keine echten Fotos, keine Pixel (nur Kopf und Verzeichnisse).
/// </summary>
public static class CaptureTestFiles
{
    public sealed record Exposure(
        double? Time = null,
        double? FNumber = null,
        ushort? Iso = null,
        double? Bias = null,
        ushort? Mode = null,
        ushort? Focal35 = null,
        double? Distance = null,
        string? SubSec = null);

    private sealed record E(ushort Tag, ushort Type, uint Count, byte[] Value);

    /// <summary>JPEG: APP1 „Exif“ + (mit Gimbal) APP1 XMP + kleinster Bildteil.</summary>
    public static byte[] Jpeg(string? make, string? model, DateTime? taken, Exposure? exposure = null, DjiGimbal? gimbal = null, bool xmpElements = false, bool little = true)
    {
        var tiff = Tiff(make, model, taken, exposure, xmp: null, little);
        var exif = Segment(0xE1, [.. "Exif\0\0"u8.ToArray(), .. tiff]);
        var xmp = gimbal is { } g ? Segment(0xE1, [.. Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0"), .. Encoding.UTF8.GetBytes(Xmp(g, xmpElements))]) : [];
        return [0xFF, 0xD8, .. exif, .. xmp, .. Lumora.Tests.Merge.ExifTestJpeg.ImageBody()];
    }

    /// <summary>DNG-förmig: ein TIFF-Block mit dem XMP-Paket in IFD0 (Tag 700) wie bei den Drohnen-DNG.</summary>
    public static byte[] Dng(string? make, string? model, DateTime? taken, Exposure? exposure = null, DjiGimbal? gimbal = null, bool little = true)
        => Tiff(make, model, taken, exposure, gimbal is { } g ? Encoding.UTF8.GetBytes(Xmp(g, elements: false)) : null, little);

    public static string Xmp(DjiGimbal g, bool elements)
    {
        string F(double v) => v.ToString("+0.00;-0.00;+0.00", CultureInfo.InvariantCulture);
        var body = elements
            ? $"<rdf:Description><drone-dji:GimbalYawDegree>{F(g.Yaw)}</drone-dji:GimbalYawDegree><drone-dji:GimbalPitchDegree>{F(g.Pitch)}</drone-dji:GimbalPitchDegree>"
              + $"<drone-dji:GimbalRollDegree>{F(g.Roll ?? 0)}</drone-dji:GimbalRollDegree></rdf:Description>"
            : $"<rdf:Description drone-dji:GimbalRollDegree=\"{F(g.Roll ?? 0)}\" drone-dji:GimbalYawDegree=\"{F(g.Yaw)}\" drone-dji:GimbalPitchDegree=\"{F(g.Pitch)}\""
              + (g.FlightYaw is { } fy ? $" drone-dji:FlightYawDegree=\"{F(fy)}\"" : string.Empty) + "/>";
        return "<?xpacket begin=\"\"?><x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\" "
               + "xmlns:drone-dji=\"http://www.dji.com/drone-dji/1.0/\">" + body + "</rdf:RDF></x:xmpmeta><?xpacket end=\"w\"?>";
    }

    private static byte[] Segment(byte marker, byte[] payload)
    {
        var segment = new byte[4 + payload.Length];
        segment[0] = 0xFF;
        segment[1] = marker;
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(2), (ushort)(payload.Length + 2));
        payload.CopyTo(segment, 4);
        return segment;
    }

    private static byte[] Tiff(string? make, string? model, DateTime? taken, Exposure? exposure, byte[]? xmp, bool little)
    {
        var ifd0 = new List<E>();
        if (make is not null)
        {
            ifd0.Add(Ascii(0x010F, make));
        }

        if (model is not null)
        {
            ifd0.Add(Ascii(0x0110, model));
        }

        if (xmp is not null)
        {
            ifd0.Add(new E(700, 1, (uint)xmp.Length, xmp));
        }

        var exif = new List<E>();
        if (taken is { } t)
        {
            exif.Add(Ascii(0x9003, t.ToString("yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture)));
        }

        if (exposure is { } x)
        {
            if (x.Time is { } time)
            {
                exif.Add(new E(0x829A, 5, 1, Rational(time, little)));
            }

            if (x.FNumber is { } f)
            {
                exif.Add(new E(0x829D, 5, 1, Rational(f, little)));
            }

            if (x.Iso is { } iso)
            {
                exif.Add(new E(0x8827, 3, 1, Short(iso, little)));
            }

            if (x.Bias is { } bias)
            {
                exif.Add(new E(0x9204, 10, 1, SRational(bias, little)));
            }

            if (x.Distance is { } d)
            {
                exif.Add(new E(0x9206, 5, 1, Rational(d, little)));
            }

            if (x.SubSec is { } s)
            {
                exif.Add(Ascii(0x9291, s));
            }

            if (x.Mode is { } mode)
            {
                exif.Add(new E(0xA402, 3, 1, Short(mode, little)));
            }

            if (x.Focal35 is { } focal)
            {
                exif.Add(new E(0xA405, 3, 1, Short(focal, little)));
            }
        }

        using var ms = new MemoryStream();
        ms.Write(little ? "II"u8 : "MM"u8);
        ms.Write(Short(42, little));
        ms.Write(Long(8, little));
        var ifd0Count = ifd0.Count + 1;
        var exifStart = 8 + 2 + (ifd0Count * 12) + 4;
        var dataStart = exifStart + 2 + (Math.Max(1, exif.Count) * 12) + 4;
        var data = new MemoryStream();

        byte[] Entry(E e)
        {
            var b = new byte[12];
            Put16(b, 0, e.Tag, little);
            Put16(b, 2, e.Type, little);
            Put32(b, 4, e.Count, little);
            if (e.Value.Length <= 4)
            {
                e.Value.CopyTo(b, 8);
            }
            else
            {
                if (data.Length % 2 == 1)
                {
                    data.WriteByte(0);
                }

                Put32(b, 8, (uint)(dataStart + data.Length), little);
                data.Write(e.Value);
            }

            return b;
        }

        var all0 = ifd0.ToList();
        all0.Add(new E(0x8769, 4, 1, Long((uint)exifStart, little)));
        WriteIfd(ms, all0.OrderBy(e => e.Tag).Select(Entry).ToList(), little);
        if (exif.Count == 0)
        {
            exif.Add(new E(0xA001, 3, 1, Short(1, little))); // ColorSpace, damit das Verzeichnis nicht leer ist
        }

        WriteIfd(ms, exif.OrderBy(e => e.Tag).Select(Entry).ToList(), little);
        ms.Write(data.ToArray());
        return ms.ToArray();
    }

    private static void WriteIfd(MemoryStream ms, List<byte[]> entries, bool little)
    {
        ms.Write(Short((ushort)entries.Count, little));
        foreach (var e in entries)
        {
            ms.Write(e);
        }

        ms.Write(Long(0, little));
    }

    private static E Ascii(ushort tag, string text)
    {
        var b = Encoding.ASCII.GetBytes(text + "\0");
        return new E(tag, 2, (uint)b.Length, b);
    }

    private static byte[] Rational(double value, bool little)
    {
        const uint denominator = 1_000_000;
        return [.. Long((uint)Math.Round(value * denominator), little), .. Long(denominator, little)];
    }

    private static byte[] SRational(double value, bool little)
    {
        const int denominator = 1000;
        return [.. Long(unchecked((uint)(int)Math.Round(value * denominator)), little), .. Long(denominator, little)];
    }

    private static byte[] Short(ushort v, bool little)
    {
        var b = new byte[2];
        Put16(b, 0, v, little);
        return b;
    }

    private static byte[] Long(uint v, bool little)
    {
        var b = new byte[4];
        Put32(b, 0, v, little);
        return b;
    }

    private static void Put16(byte[] b, int at, ushort v, bool little)
    {
        if (little)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), v);
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(at), v);
        }
    }

    private static void Put32(byte[] b, int at, uint v, bool little)
    {
        if (little)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), v);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(at), v);
        }
    }
}
