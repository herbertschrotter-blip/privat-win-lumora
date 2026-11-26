using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Lumora.Services.Metadata;

/// <summary>
/// Aufnahmeangaben für die Serien-Erkennung (ADR-0078 Punkt 4, Stufe B): Belichtung, Blende, ISO, Belichtungskorrektur,
/// <c>ExposureMode</c>, Brennweite KB, Fokusabstand und Bruchteil der Sekunde aus dem EXIF, dazu die DJI-Gimbal-Winkel aus dem
/// XMP (<c>drone-dji:GimbalYawDegree</c> …). Kamera und Zeit stehen schon im Katalog (aus dem EXIF, nie aus dem XMP).
/// </summary>
public readonly record struct CaptureDetails(
    int? SubSecMs,
    double? ExposureTime,
    double? FNumber,
    int? Iso,
    double? ExposureBias,
    int? ExposureMode,
    double? FocalLength35,
    double? FocusDistance,
    double? GimbalYaw,
    double? GimbalPitch,
    double? GimbalRoll,
    double? FlightYaw)
{
    public static CaptureDetails Empty { get; } = default;

    /// <summary>Gier und Neigung des Gimbals bekannt (DJI-XMP).</summary>
    public bool HasGimbal => GimbalYaw is not null && GimbalPitch is not null;

    /// <summary>Mit den Gimbal-Winkeln aus dem XMP ergänzt.</summary>
    public CaptureDetails WithGimbal(DjiGimbal? gimbal)
        => gimbal is { } g ? this with { GimbalYaw = g.Yaw, GimbalPitch = g.Pitch, GimbalRoll = g.Roll, FlightYaw = g.FlightYaw } : this;
}

/// <summary>Gimbal-Winkel einer DJI-Aufnahme in Grad.</summary>
public readonly record struct DjiGimbal(double Yaw, double Pitch, double? Roll, double? FlightYaw);

/// <summary>
/// Liest <see cref="CaptureDetails"/> aus denselben Containern wie Datum und GPS (<see cref="MediaDateReader.ReadContainer{T}"/>):
/// EXIF-IFD des TIFF-Blocks, XMP aus dem JPEG-Segment APP1 (<c>http://ns.adobe.com/xap/1.0/</c>) bzw. aus dem TIFF-Tag 700
/// (DNG und andere TIFF-Rohformate). Nur Kopf und Verzeichnisse — bei großen Rohdateien wenige KB. Fehlerhaftes ergibt null bzw.
/// fehlende Felder, nie eine Ausnahme.
/// </summary>
public static class CaptureDetailsReader
{
    private const ushort TagExifIfd = 0x8769;
    private const ushort TagXmp = 700;
    private const ushort TagExposureTime = 0x829A;
    private const ushort TagFNumber = 0x829D;
    private const ushort TagIso = 0x8827;
    private const ushort TagIsoSpeed = 0x8833;
    private const ushort TagExposureBias = 0x9204;
    private const ushort TagSubjectDistance = 0x9206;
    private const ushort TagSubSecOriginal = 0x9291;
    private const ushort TagExposureMode = 0xA402;
    private const ushort TagFocal35 = 0xA405;
    private const int MaxEntries = 1024;
    private const int MaxXmpBytes = 1 << 20;
    private const int MaxJpegSegments = 64;
    private static readonly byte[] XmpIdent = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");

    private static readonly Regex DjiValue = new(
        "drone-dji:(GimbalYawDegree|GimbalPitchDegree|GimbalRollDegree|FlightYawDegree)\\s*(?:=\\s*\"([-+0-9.eE]+)\"|>\\s*([-+0-9.eE]+)\\s*<)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly record struct Entry(ushort Tag, ushort Type, uint Count, uint ValueOrOffset);

    /// <summary>Angaben aus der Datei (öffnet sie einmal) oder null.</summary>
    public static CaptureDetails? Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, FileOptions.RandomAccess);
            return Read(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Angaben aus einem lesbaren, suchbaren Stream; null ohne EXIF und ohne DJI-XMP.</summary>
    public static CaptureDetails? Read(Stream stream)
    {
        try
        {
            var details = MediaDateReader.ReadContainer<CaptureDetails>(stream, ReadTiff, static (_, _) => null);
            if (details is { HasGimbal: true })
            {
                return details;
            }

            // JPEG: das XMP steht in einem eigenen APP1-Segment (nicht im TIFF-Block)
            var gimbal = IsJpeg(stream) ? ParseGimbal(ReadJpegXmp(stream)) : null;
            return gimbal is null ? details : (details ?? CaptureDetails.Empty).WithGimbal(gimbal);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or OverflowException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>EXIF-Felder und (bei TIFF-Rohformaten) das XMP aus Tag 700 des TIFF-Blocks an <paramref name="tiffStart"/>.</summary>
    public static CaptureDetails? ReadTiff(Stream stream, long tiffStart)
    {
        try
        {
            Span<byte> header = stackalloc byte[8];
            if (!ReadAt(stream, tiffStart, header))
            {
                return null;
            }

            bool little;
            if (header[0] == (byte)'I' && header[1] == (byte)'I')
            {
                little = true;
            }
            else if (header[0] == (byte)'M' && header[1] == (byte)'M')
            {
                little = false;
            }
            else
            {
                return null;
            }

            var ifd0 = ReadIfd(stream, tiffStart, U32(header[4..], little), little);
            if (ifd0 is null)
            {
                return null;
            }

            DjiGimbal? gimbal = null;
            if (ifd0.TryGetValue(TagXmp, out var xmpEntry) && xmpEntry.Count is > 0 and <= MaxXmpBytes && xmpEntry.Type is 1 or 7)
            {
                var bytes = new byte[xmpEntry.Count];
                if (ReadAt(stream, tiffStart + xmpEntry.ValueOrOffset, bytes))
                {
                    gimbal = ParseGimbal(Encoding.UTF8.GetString(bytes));
                }
            }

            if (!ifd0.TryGetValue(TagExifIfd, out var exifPointer) || ReadIfd(stream, tiffStart, exifPointer.ValueOrOffset, little) is not { } exif)
            {
                return gimbal is null ? null : CaptureDetails.Empty.WithGimbal(gimbal);
            }

            double? Rational(ushort tag) => exif.TryGetValue(tag, out var e) ? ReadRational(stream, tiffStart, e, little) : null;
            int? Integer(ushort tag) => exif.TryGetValue(tag, out var e) ? ReadInteger(e, little) : null;

            var iso = Integer(TagIso) ?? Integer(TagIsoSpeed);
            var subSec = exif.TryGetValue(TagSubSecOriginal, out var subSecEntry) ? ParseSubSec(ReadAscii(stream, tiffStart, subSecEntry, little)) : null;
            var distance = Rational(TagSubjectDistance);
            var details = new CaptureDetails(
                subSec,
                Positive(Rational(TagExposureTime)),
                Positive(Rational(TagFNumber)),
                iso is > 0 ? iso : null,
                Rational(TagExposureBias) is { } bias && Math.Abs(bias) <= 20 ? bias : null,
                Integer(TagExposureMode) is { } mode and >= 0 and <= 2 ? mode : null,
                Integer(TagFocal35) is { } focal and > 1 and < 2000 ? focal : null,
                distance is > 0 and < 1e5 ? distance : null, // 0 = unbekannt, 0xFFFFFFFF = unendlich
                null,
                null,
                null,
                null);
            return details.WithGimbal(gimbal);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>Gimbal aus einem XMP-Text (Attribut- oder Element-Schreibweise), sonst null.</summary>
    public static DjiGimbal? ParseGimbal(string? xmp)
    {
        if (string.IsNullOrEmpty(xmp) || !xmp.Contains("drone-dji:", StringComparison.Ordinal))
        {
            return null;
        }

        double? yaw = null, pitch = null, roll = null, flight = null;
        foreach (Match m in DjiValue.Matches(xmp))
        {
            var text = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v) || Math.Abs(v) > 720)
            {
                continue;
            }

            switch (m.Groups[1].Value)
            {
                case "GimbalYawDegree":
                    yaw ??= v;
                    break;
                case "GimbalPitchDegree":
                    pitch ??= v;
                    break;
                case "GimbalRollDegree":
                    roll ??= v;
                    break;
                default:
                    flight ??= v;
                    break;
            }
        }

        return yaw is { } y && pitch is { } p ? new DjiGimbal(y, p, roll, flight) : null;
    }

    /// <summary>„123“ (Ziffern = Bruchteil der Sekunde) → Millisekunden; sonst null.</summary>
    public static int? ParseSubSec(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var digits = new string(text.Trim().TrimEnd('\0').Trim().TakeWhile(char.IsAsciiDigit).ToArray());
        if (digits.Length == 0)
        {
            return null;
        }

        // Bruchteil: „5“ = 0,5 s, „05“ = 0,05 s, „123456“ = 0,123 s
        var padded = digits.Length >= 3 ? digits[..3] : digits.PadRight(3, '0');
        return int.Parse(padded, CultureInfo.InvariantCulture);
    }

    private static double? Positive(double? value) => value is > 0 and < 1e6 ? value : null;

    private static bool IsJpeg(Stream stream)
    {
        Span<byte> head = stackalloc byte[2];
        return ReadAt(stream, 0, head) && head[0] == 0xFF && head[1] == 0xD8;
    }

    /// <summary>XMP-Paket aus dem ersten APP1-Segment mit XMP-Kennung vor den Bilddaten, sonst null.</summary>
    private static string? ReadJpegXmp(Stream stream)
    {
        long position = 2;
        Span<byte> marker = stackalloc byte[4];
        var ident = new byte[XmpIdent.Length];
        for (var i = 0; i < MaxJpegSegments; i++)
        {
            if (!ReadAt(stream, position, marker) || marker[0] != 0xFF)
            {
                return null;
            }

            var code = marker[1];
            if (code == 0xFF)
            {
                position++;
                continue;
            }

            if (code is 0xD9 or 0xDA)
            {
                return null;
            }

            if (code is 0x01 or (>= 0xD0 and <= 0xD7))
            {
                position += 2;
                continue;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(marker[2..]);
            if (length < 2)
            {
                return null;
            }

            if (code == 0xE1 && length > ident.Length + 2 && ReadAt(stream, position + 4, ident) && ident.AsSpan().SequenceEqual(XmpIdent))
            {
                var payload = new byte[length - 2 - ident.Length];
                return ReadAt(stream, position + 4 + ident.Length, payload) ? Encoding.UTF8.GetString(payload) : null;
            }

            position += 2 + length;
        }

        return null;
    }

    private static int? ReadInteger(Entry entry, bool little)
    {
        if (entry.Count < 1)
        {
            return null;
        }

        return entry.Type switch
        {
            3 => little ? (int)(entry.ValueOrOffset & 0xFFFF) : (int)(entry.ValueOrOffset >> 16), // SHORT im Wertfeld
            4 => entry.ValueOrOffset <= int.MaxValue ? (int)entry.ValueOrOffset : null,
            9 => (int)entry.ValueOrOffset,
            _ => null,
        };
    }

    private static double? ReadRational(Stream stream, long tiffStart, Entry entry, bool little)
    {
        if (entry.Type is not (5 or 10) || entry.Count < 1)
        {
            return null;
        }

        Span<byte> bytes = stackalloc byte[8];
        if (!ReadAt(stream, tiffStart + entry.ValueOrOffset, bytes))
        {
            return null;
        }

        double numerator = entry.Type == 10 ? (int)U32(bytes, little) : U32(bytes, little);
        double denominator = entry.Type == 10 ? (int)U32(bytes[4..], little) : U32(bytes[4..], little);
        if (denominator == 0)
        {
            return null;
        }

        var value = numerator / denominator;
        return double.IsFinite(value) ? value : null;
    }

    private static string? ReadAscii(Stream stream, long tiffStart, Entry entry, bool little)
    {
        if (entry.Type is not (2 or 7) || entry.Count == 0 || entry.Count > 64)
        {
            return null;
        }

        var bytes = new byte[entry.Count];
        if (entry.Count <= 4)
        {
            Span<byte> raw = stackalloc byte[4];
            if (little)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(raw, entry.ValueOrOffset);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(raw, entry.ValueOrOffset);
            }

            raw[..(int)entry.Count].CopyTo(bytes);
            return Encoding.ASCII.GetString(bytes);
        }

        return ReadAt(stream, tiffStart + entry.ValueOrOffset, bytes) ? Encoding.ASCII.GetString(bytes) : null;
    }

    private static Dictionary<ushort, Entry>? ReadIfd(Stream stream, long tiffStart, uint ifdOffset, bool little)
    {
        Span<byte> countBytes = stackalloc byte[2];
        if (ifdOffset < 8 || !ReadAt(stream, tiffStart + ifdOffset, countBytes))
        {
            return null;
        }

        var count = U16(countBytes, little);
        if (count == 0 || count > MaxEntries)
        {
            return null;
        }

        var entries = new byte[count * 12];
        if (!ReadAt(stream, tiffStart + ifdOffset + 2, entries))
        {
            return null;
        }

        var result = new Dictionary<ushort, Entry>(count);
        for (var i = 0; i < count; i++)
        {
            var e = entries.AsSpan(i * 12, 12);
            var tag = U16(e, little);
            result.TryAdd(tag, new Entry(tag, U16(e[2..], little), U32(e[4..], little), U32(e[8..], little)));
        }

        return result;
    }

    private static bool ReadAt(Stream stream, long position, Span<byte> buffer)
    {
        if (position < 0 || position + buffer.Length > stream.Length)
        {
            return false;
        }

        stream.Position = position;
        stream.ReadExactly(buffer);
        return true;
    }

    private static ushort U16(ReadOnlySpan<byte> b, bool little)
        => little ? BinaryPrimitives.ReadUInt16LittleEndian(b) : BinaryPrimitives.ReadUInt16BigEndian(b);

    private static uint U32(ReadOnlySpan<byte> b, bool little)
        => little ? BinaryPrimitives.ReadUInt32LittleEndian(b) : BinaryPrimitives.ReadUInt32BigEndian(b);
}
