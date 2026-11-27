using System.Buffers.Binary;
using System.Globalization;

namespace Lumora.Services.Metadata;

/// <summary>
/// TIFF-Ergebnis (ADR-0078 Stufe 3): EXIF (Kamera, Aufnahmezeit, Zeitversatz, sRGB, Maße), das GANZE GPS-Verzeichnis der Ortsquelle
/// (auch wenn sie ein DNG ist — jeder Container) und XMP (CreatorTool, Verfahren, Quellenzahl, GPano bei 2 : 1) werden HINTEN an die
/// Datei angehängt: neues IFD0 mit allen Bild-Einträgen des Hilfsprozesses plus den Verweisen, dann der Zeiger im Kopf umgestellt. Die
/// Bilddaten (bis 4 GiB) werden weder gelesen noch kopiert — Lumora hält das Ergebnis nie im Speicher.
/// </summary>
public static partial class MergeExifWriter
{
    private const ushort TagDateTime = 0x0132;
    private const ushort TagXmp = 700;
    private const ushort TypeUndefined = 7;

    /// <summary>Schreibt EXIF/GPS/XMP in <paramref name="targetTiff"/>; false, wenn die Datei kein (klassisches) TIFF ist oder über 4 GiB käme.</summary>
    public static bool WriteTiff(string targetTiff, MergeExifInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        using var fs = new FileStream(targetTiff, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.RandomAccess);
        var head = new byte[8];
        if (!ReadAt(fs, 0, head))
        {
            return false;
        }

        var little = head[0] == 'I' && head[1] == 'I';
        if ((!little && !(head[0] == 'M' && head[1] == 'M')) || U16(head, 2, little) != 42)
        {
            return false;
        }

        var ifd0Offset = U32(head, 4, little);
        var countBytes = new byte[2];
        if (!ReadAt(fs, ifd0Offset, countBytes))
        {
            return false;
        }

        var count = U16(countBytes, 0, little);
        var raw = new byte[count * 12 + 4];
        if (count == 0 || !ReadAt(fs, ifd0Offset + 2, raw))
        {
            return false;
        }

        // Bild-Einträge behalten (Versätze bleiben gültig: die Daten liegen unverändert davor); was wir neu setzen, fällt weg
        var replaced = new HashSet<ushort> { TagMake, TagModel, TagSoftware, TagOrientation, TagDateTime, TagXmp, TagExifIfd, TagGpsIfd };
        var keep = new List<byte[]>();
        for (var i = 0; i < count; i++)
        {
            var e = raw.AsSpan(i * 12, 12).ToArray();
            if (!replaced.Contains(U16(e, 0, little)))
            {
                keep.Add(e);
            }
        }

        var nextIfd = U32(raw, count * 12, little);
        var gps = ReadGpsDirectory(input.GpsSourcePath);
        if (gps is null && input.FallbackLocation is { } fallback)
        {
            gps = new GpsDirectory(LatLonEntries(fallback));
        }

        var ifd0 = new List<Entry>();
        if (!string.IsNullOrWhiteSpace(input.Camera))
        {
            var parts = input.Camera.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            ifd0.Add(Ascii(TagMake, parts[0]));
            ifd0.Add(Ascii(TagModel, parts.Length == 2 ? parts[1] : parts[0]));
        }

        ifd0.Add(new Entry(TagOrientation, TypeShort, 1, Short(1, little)));
        ifd0.Add(Ascii(TagSoftware, "Lumora"));
        var exif = new List<Entry>();
        if (input.CapturedAtLocal is { } t)
        {
            var stamp = t.ToString("yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture);
            ifd0.Add(Ascii(TagDateTime, stamp));
            exif.Add(Ascii(TagDateTimeOriginal, stamp));
            if (input.OffsetMinutes is { } off)
            {
                var sign = off < 0 ? '-' : '+';
                var a = Math.Abs(off);
                exif.Add(Ascii(TagOffsetTimeOriginal, string.Create(CultureInfo.InvariantCulture, $"{sign}{a / 60:00}:{a % 60:00}")));
            }
        }

        exif.Add(new Entry(TagColorSpace, TypeShort, 1, Short(1, little)));
        if (input.Width > 0 && input.Height > 0)
        {
            exif.Add(new Entry(TagPixelX, TypeLong, 1, Long((uint)input.Width, little)));
            exif.Add(new Entry(TagPixelY, TypeLong, 1, Long((uint)input.Height, little)));
        }

        var xmp = BuildXmpPacket(input);
        ifd0.Add(new Entry(TagXmp, TypeByte, (uint)xmp.Length, xmp));

        // Anhang: EXIF-Verzeichnis, GPS-Verzeichnis, Werte von IFD0, IFD0 — Versätze absolut ab Dateianfang
        var start = (fs.Length + 3) & ~3L;
        using var tail = new MemoryStream();
        long Position() => start + tail.Length;
        var exifOffset = Position();
        WriteDirectoryAt(tail, start, exif, little);
        AlignStream(tail);
        long? gpsOffset = null;
        if (gps is { } g)
        {
            gpsOffset = Position();
            WriteDirectoryAt(tail, start, Reorder(g.Entries, little), little);
            AlignStream(tail);
        }

        // Werte über 4 Byte der neuen IFD0-Einträge
        var placed = new List<byte[]>(keep);
        foreach (var e in ifd0)
        {
            var entry = new byte[12];
            W16(entry, 0, e.Tag, little);
            W16(entry, 2, e.Type, little);
            W32(entry, 4, e.Count, little);
            if (e.Value.Length <= 4)
            {
                e.Value.CopyTo(entry, 8);
            }
            else
            {
                W32(entry, 8, (uint)Position(), little);
                tail.Write(e.Value);
                AlignStream(tail);
            }

            placed.Add(entry);
        }

        placed.Add(Pointer(TagExifIfd, (uint)exifOffset, little));
        if (gpsOffset is { } go)
        {
            placed.Add(Pointer(TagGpsIfd, (uint)go, little));
        }

        var newIfd0 = Position();
        var sorted = placed.OrderBy(e => U16(e, 0, little)).ToList();
        var dir = new byte[2 + sorted.Count * 12 + 4];
        W16(dir, 0, (ushort)sorted.Count, little);
        for (var i = 0; i < sorted.Count; i++)
        {
            sorted[i].CopyTo(dir, 2 + i * 12);
        }

        W32(dir, 2 + sorted.Count * 12, nextIfd, little);
        tail.Write(dir);
        if (start + tail.Length > uint.MaxValue)
        {
            return false;
        }

        fs.SetLength(start);
        fs.Position = start;
        tail.Position = 0;
        tail.CopyTo(fs);
        var pointer = new byte[4];
        W32(pointer, 0, (uint)newIfd0, little);
        fs.Position = 4;
        fs.Write(pointer);
        fs.Flush(flushToDisk: true);
        return true;
    }

    /// <summary>Verzeichnis samt Werten direkt dahinter; Versätze absolut (<paramref name="baseOffset"/> = Dateistelle des Datenstroms).</summary>
    private static void WriteDirectoryAt(MemoryStream output, long baseOffset, List<Entry> entries, bool little)
    {
        var start = baseOffset + output.Length;
        var sorted = entries.OrderBy(e => e.Tag).ToList();
        var dataStart = start + 2 + sorted.Count * 12 + 4;
        var data = new MemoryStream();
        var raw = new List<byte[]>();
        foreach (var e in sorted)
        {
            var entry = new byte[12];
            W16(entry, 0, e.Tag, little);
            W16(entry, 2, e.Type, little);
            W32(entry, 4, e.Count, little);
            if (e.Value.Length <= 4)
            {
                e.Value.CopyTo(entry, 8);
            }
            else
            {
                if (data.Length % 2 == 1)
                {
                    data.WriteByte(0);
                }

                W32(entry, 8, (uint)(dataStart + data.Length), little);
                data.Write(e.Value);
            }

            raw.Add(entry);
        }

        Span<byte> countBytes = stackalloc byte[2];
        W16(countBytes, 0, (ushort)sorted.Count, little);
        output.Write(countBytes);
        foreach (var e in raw)
        {
            output.Write(e);
        }

        output.Write(new byte[4]);
        output.Write(data.ToArray());
    }

    private static void AlignStream(MemoryStream s)
    {
        while (s.Length % 4 != 0)
        {
            s.WriteByte(0);
        }
    }
}
