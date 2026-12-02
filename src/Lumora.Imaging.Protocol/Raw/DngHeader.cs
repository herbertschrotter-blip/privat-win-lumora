using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Lumora.Imaging.Protocol.Raw;

/// <summary>Eine Farbtabelle des DNG-Kameraprofils (ProfileHueSatMap bzw. ProfileLookTable): Farbton × Sättigung × Helligkeit.</summary>
/// <param name="Data">Je Eintrag drei Werte (Farbton-Verschiebung in Grad, Sättigungs- und Helligkeitsfaktor); Helligkeit außen, Farbton
/// in der Mitte, Sättigung innen (DNG 1.6, Kap. 6).</param>
/// <param name="SrgbGammaEncoding">Encoding 1: Helligkeit wird im sRGB-Gamma nachgeschlagen (ProfileHueSatMapEncoding bzw. ProfileLookTableEncoding).</param>
public sealed record DngHueSatMap(int HueDivisions, int SatDivisions, int ValDivisions, float[] Data, bool SrgbGammaEncoding = false)
{
    public bool IsValid => HueDivisions >= 1 && SatDivisions >= 2 && ValDivisions >= 1 && Data.Length == HueDivisions * SatDivisions * ValDivisions * 3;
}

/// <summary>
/// Dateikopf einer DNG-Datei (ADR-0078 Stufe 3, Nachtrag 0.5.56): alles, was die eigene 16-bit-Entwicklung im Hilfsprozess braucht —
/// Rohbild-Verzeichnis (Maße, Bittiefe, Kompression, CFA-Muster, aktive Fläche, Schwarz-/Weißwert, Linearisierung, Streifen bzw.
/// Kacheln), Farbe (Kamera-Neutral bzw. Weißpunkt, ColorMatrix/ForwardMatrix je Lichtart, Kalibrierung, Kameraprofil HueSatMap und
/// LookTable, Grundbelichtung), Opcode-Listen (GainMap, WarpRectilinear) und die Aufnahmeangaben (Ausrichtung, Kamera, Brennweite KB,
/// Belichtung, XMP mit den DJI-Gimbal-Winkeln). Liegt in diesem Projekt ohne Abhängigkeiten, weil Lumora (Analyse: „unterstütztes
/// DNG?“) und der Hilfsprozess (Entwicklung) dieselbe Regel brauchen. Liest nur den Kopf — ein paar Kilobyte, nie die Pixel —, wirft
/// nie: ein unlesbarer Kopf ergibt <see cref="Unsupported"/> = „header“.
/// </summary>
public sealed class DngHeader
{
    /// <summary>Größter gelesener Tag-Wert (Opcode-Listen mit GainMap sind ≈ 12 KB, Kameraprofile ≈ 4–100 KB).</summary>
    private const int MaxValueBytes = 4 << 20;

    public bool LittleEndian { get; private set; }

    /// <summary>EXIF-Ausrichtung 1–8 aus IFD0.</summary>
    public int Orientation { get; private set; } = 1;

    public string? Make { get; private set; }

    public string? Model { get; private set; }

    /// <summary>Brennweite KB (EXIF 41989), sonst null.</summary>
    public double? Focal35 { get; private set; }

    public double? ExposureTime { get; private set; }

    public double? FNumber { get; private set; }

    public double? Iso { get; private set; }

    /// <summary>Grundbelichtung in EV (BaselineExposure, + BaselineExposureOffset des Profils).</summary>
    public double BaselineExposure { get; private set; }

    /// <summary>Kamera-Neutral (AsShotNeutral), sonst null.</summary>
    public double[]? AsShotNeutral { get; private set; }

    /// <summary>Weißpunkt als xy (AsShotWhiteXY), wenn kein Kamera-Neutral angegeben ist.</summary>
    public double[]? AsShotWhiteXy { get; private set; }

    public double[]? ColorMatrix1 { get; private set; }

    public double[]? ColorMatrix2 { get; private set; }

    public double[]? ForwardMatrix1 { get; private set; }

    public double[]? ForwardMatrix2 { get; private set; }

    public double[]? CameraCalibration1 { get; private set; }

    public double[]? CameraCalibration2 { get; private set; }

    public double[]? AnalogBalance { get; private set; }

    /// <summary>Lichtart der Kalibrierung (EXIF LightSource; 17 = Normlicht A, 21 = D65), 0 = unbekannt.</summary>
    public int Illuminant1 { get; private set; }

    public int Illuminant2 { get; private set; }

    public DngHueSatMap? HueSatMap1 { get; private set; }

    public DngHueSatMap? HueSatMap2 { get; private set; }

    public DngHueSatMap? LookTable { get; private set; }

    /// <summary>XMP-Paket aus IFD0 (Tag 700), höchstens 1 MB.</summary>
    public byte[]? Xmp { get; private set; }

    // ------------------------------------------------------------------ Rohbild-Verzeichnis

    public int RawWidth { get; private set; }

    public int RawHeight { get; private set; }

    public int BitsPerSample { get; private set; }

    public int Compression { get; private set; } = 1;

    public int Photometric { get; private set; }

    public int SamplesPerPixel { get; private set; } = 1;

    public int PlanarConfiguration { get; private set; } = 1;

    public long[] StripOffsets { get; private set; } = [];

    public long[] StripByteCounts { get; private set; } = [];

    public int RowsPerStrip { get; private set; }

    public int TileWidth { get; private set; }

    public int TileLength { get; private set; }

    public long[] TileOffsets { get; private set; } = [];

    /// <summary>CFA-Muster 2 × 2 (0 = Rot, 1 = Grün, 2 = Blau), Zeile für Zeile ab dem Ursprung der aktiven Fläche.</summary>
    public int[] CfaPattern { get; private set; } = [];

    public int CfaRepeatRows { get; private set; }

    public int CfaRepeatCols { get; private set; }

    public int CfaLayout { get; private set; } = 1;

    /// <summary>Aktive Fläche: oben, links, unten, rechts (Pixel des Rohbilds).</summary>
    public int[] ActiveArea { get; private set; } = [];

    /// <summary>Standard-Zuschnitt relativ zur aktiven Fläche: Ursprung (x, y) und Größe (Breite, Höhe).</summary>
    public double[] DefaultCropOrigin { get; private set; } = [0, 0];

    public double[] DefaultCropSize { get; private set; } = [];

    public int BlackRepeatRows { get; private set; } = 1;

    public int BlackRepeatCols { get; private set; } = 1;

    public double[] BlackLevel { get; private set; } = [0];

    public double[] BlackLevelDeltaH { get; private set; } = [];

    public double[] BlackLevelDeltaV { get; private set; } = [];

    public double[] WhiteLevel { get; private set; } = [];

    public ushort[]? Linearization { get; private set; }

    public byte[]? OpcodeList1 { get; private set; }

    public byte[]? OpcodeList2 { get; private set; }

    public byte[]? OpcodeList3 { get; private set; }

    /// <summary>
    /// null = unterstützt (eigene 16-bit-Entwicklung), sonst ein Code des Grundes: „header“ (Kopf unlesbar), „no-raw“ (kein
    /// Rohbild-Verzeichnis), „compression:N“ (z. B. 7 = verlustfrei JPEG, 34892 = verlustbehaftet), „linear-raw“ (schon entmosaikt),
    /// „bits:N“ (gepackte Bittiefe), „cfa“ (Muster nicht 2 × 2 aus R/G/B), „planar“, „no-color“ (keine ColorMatrix), „no-white“ (weder
    /// Kamera-Neutral noch Weißpunkt).
    /// </summary>
    public string? Unsupported { get; private set; }

    public bool IsSupported => Unsupported is null;

    /// <summary>Breite der aktiven Fläche.</summary>
    public int ActiveWidth => ActiveArea.Length == 4 ? ActiveArea[3] - ActiveArea[1] : RawWidth;

    public int ActiveHeight => ActiveArea.Length == 4 ? ActiveArea[2] - ActiveArea[0] : RawHeight;

    /// <summary>Maße nach Standard-Zuschnitt (vor der Ausrichtung).</summary>
    public (int Width, int Height) CroppedSize
    {
        get
        {
            var w = DefaultCropSize.Length == 2 ? (int)Math.Round(DefaultCropSize[0]) : ActiveWidth;
            var h = DefaultCropSize.Length == 2 ? (int)Math.Round(DefaultCropSize[1]) : ActiveHeight;
            return (Math.Clamp(w, 1, Math.Max(1, ActiveWidth)), Math.Clamp(h, 1, Math.Max(1, ActiveHeight)));
        }
    }

    /// <summary>Maße der fertigen Entwicklung (Zuschnitt und Ausrichtung angewandt).</summary>
    public (int Width, int Height) OutputSize
    {
        get
        {
            var (w, h) = CroppedSize;
            return Orientation is >= 5 and <= 8 ? (h, w) : (w, h);
        }
    }

    /// <summary>true, wenn EXIF Hersteller oder Modell nennt.</summary>
    public bool HasCamera => !string.IsNullOrWhiteSpace(Make) || !string.IsNullOrWhiteSpace(Model);

    /// <summary>Kopf einer Datei lesen (geteilt geöffnet, nur lesend).</summary>
    public static DngHeader Read(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 16_384, FileOptions.RandomAccess);
            return Read(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new DngHeader { Unsupported = "header" };
        }
    }

    /// <summary>Kopf aus einem lesbaren, suchbaren Datenstrom.</summary>
    public static DngHeader Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var header = new DngHeader();
        try
        {
            new Parser(stream, header).Run();
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidDataException or ArgumentException or OverflowException or IndexOutOfRangeException)
        {
            header.Unsupported = "header";
        }

        return header;
    }

    // ------------------------------------------------------------------ Lesen

    private readonly record struct Entry(ushort Tag, ushort Type, uint Count, long ValueOffset, bool Inline, byte[] InlineBytes);

    private sealed class Parser(Stream stream, DngHeader h)
    {
        private bool _little;

        public void Run()
        {
            var head = ReadBytes(0, 8);
            _little = head[0] == 'I' && head[1] == 'I';
            if (!_little && !(head[0] == 'M' && head[1] == 'M'))
            {
                throw new InvalidDataException("Kein TIFF.");
            }

            h.LittleEndian = _little;
            if (U16(head, 2) != 42)
            {
                throw new InvalidDataException("Kein klassisches TIFF.");
            }

            var ifd0Offset = U32(head, 4);
            var ifd0 = ReadIfd(ifd0Offset);
            var isDng = ifd0.ContainsKey(50706);
            ReadProfileAndCamera(ifd0);

            // Rohbild: IFD0 selbst oder ein SubIFD mit NewSubfileType 0 (volle Auflösung) und CFA bzw. LinearRaw
            Dictionary<ushort, Entry>? raw = null;
            if (IsMainImage(ifd0))
            {
                raw = ifd0;
            }

            if (raw is null && ifd0.TryGetValue(330, out var subs))
            {
                foreach (var offset in Numbers(subs).Take(32))
                {
                    var sub = ReadIfd((long)offset);
                    if (IsMainImage(sub))
                    {
                        raw = sub;
                        break;
                    }
                }
            }

            if (ifd0.TryGetValue(34665, out var exifPointer) && Numbers(exifPointer).FirstOrDefault() is var exifOffset and > 0)
            {
                ReadExif(ReadIfd((long)exifOffset));
            }

            if (!isDng || raw is null)
            {
                h.Unsupported = isDng ? "no-raw" : "header";
                return;
            }

            ReadRaw(raw);
            h.Unsupported = Check();
        }

        private bool IsMainImage(Dictionary<ushort, Entry> ifd)
        {
            var subfile = ifd.TryGetValue(254, out var t) ? Numbers(t).FirstOrDefault() : 0;
            var photometric = ifd.TryGetValue(262, out var p) ? Numbers(p).FirstOrDefault() : -1;
            return subfile == 0 && photometric is 32803 or 34892;
        }

        private void ReadProfileAndCamera(Dictionary<ushort, Entry> ifd0)
        {
            h.Orientation = ifd0.TryGetValue(274, out var o) && Numbers(o).FirstOrDefault() is var orientation and >= 1 and <= 8 ? (int)orientation : 1;
            h.Make = Text(ifd0, 271);
            h.Model = Text(ifd0, 272);
            h.AsShotNeutral = Vector(ifd0, 50728, 3);
            h.AsShotWhiteXy = Vector(ifd0, 50729, 2);
            h.ColorMatrix1 = Vector(ifd0, 50721, 9);
            h.ColorMatrix2 = Vector(ifd0, 50722, 9);
            h.ForwardMatrix1 = Vector(ifd0, 50964, 9);
            h.ForwardMatrix2 = Vector(ifd0, 50965, 9);
            h.CameraCalibration1 = Vector(ifd0, 50723, 9);
            h.CameraCalibration2 = Vector(ifd0, 50724, 9);
            h.AnalogBalance = Vector(ifd0, 50727, 3);
            h.Illuminant1 = ifd0.TryGetValue(50778, out var i1) ? (int)Numbers(i1).FirstOrDefault() : 0;
            h.Illuminant2 = ifd0.TryGetValue(50779, out var i2) ? (int)Numbers(i2).FirstOrDefault() : 0;
            h.BaselineExposure = (ifd0.TryGetValue(50730, out var be) ? Numbers(be).FirstOrDefault() : 0)
                                 + (ifd0.TryGetValue(51109, out var beo) ? Numbers(beo).FirstOrDefault() : 0);
            if (ifd0.TryGetValue(50937, out var dims) && Numbers(dims).Select(d => (int)d).ToArray() is { Length: 3 } hs)
            {
                var srgb = ifd0.TryGetValue(51107, out var enc) && Numbers(enc).FirstOrDefault() == 1;
                h.HueSatMap1 = Map(ifd0, 50938, hs, srgb);
                h.HueSatMap2 = Map(ifd0, 50939, hs, srgb);
            }

            if (ifd0.TryGetValue(50981, out var lookDims) && Numbers(lookDims).Select(d => (int)d).ToArray() is { Length: 3 } ls)
            {
                var srgb = ifd0.TryGetValue(51108, out var enc) && Numbers(enc).FirstOrDefault() == 1;
                h.LookTable = Map(ifd0, 50982, ls, srgb);
            }

            if (ifd0.TryGetValue(700, out var xmp) && xmp.Count is > 0 and <= 1 << 20)
            {
                h.Xmp = Bytes(xmp);
            }
        }

        private DngHueSatMap? Map(Dictionary<ushort, Entry> ifd, ushort tag, int[] dims, bool srgb)
        {
            if (!ifd.TryGetValue(tag, out var e) || e.Type != 11)
            {
                return null;
            }

            var raw = Bytes(e);
            var data = new float[raw.Length / 4];
            for (var i = 0; i < data.Length; i++)
            {
                data[i] = _little ? BinaryPrimitives.ReadSingleLittleEndian(raw.AsSpan(i * 4)) : BinaryPrimitives.ReadSingleBigEndian(raw.AsSpan(i * 4));
            }

            var map = new DngHueSatMap(dims[0], dims[1], Math.Max(1, dims[2]), data, srgb);
            return map.IsValid ? map : null;
        }

        private void ReadExif(Dictionary<ushort, Entry> exif)
        {
            h.ExposureTime = Positive(exif, 33434);
            h.FNumber = Positive(exif, 33437);
            h.Iso = Positive(exif, 34855);
            h.Focal35 = Positive(exif, 41989) is { } f and > 1 and < 2000 ? f : null;
        }

        private void ReadRaw(Dictionary<ushort, Entry> raw)
        {
            h.RawWidth = (int)First(raw, 256);
            h.RawHeight = (int)First(raw, 257);
            h.BitsPerSample = (int)First(raw, 258, 1);
            h.Compression = (int)First(raw, 259, 1);
            h.Photometric = (int)First(raw, 262);
            h.SamplesPerPixel = (int)First(raw, 277, 1);
            h.PlanarConfiguration = (int)First(raw, 284, 1);
            h.RowsPerStrip = (int)Math.Min(int.MaxValue, First(raw, 278, h.RawHeight));
            h.StripOffsets = raw.TryGetValue(273, out var so) ? Numbers(so).Select(v => (long)v).ToArray() : [];
            h.StripByteCounts = raw.TryGetValue(279, out var sb) ? Numbers(sb).Select(v => (long)v).ToArray() : [];
            h.TileWidth = (int)First(raw, 322);
            h.TileLength = (int)First(raw, 323);
            h.TileOffsets = raw.TryGetValue(324, out var to) ? Numbers(to).Select(v => (long)v).ToArray() : [];
            if (raw.TryGetValue(33421, out var repeat) && Numbers(repeat).Select(v => (int)v).ToArray() is { Length: 2 } rd)
            {
                h.CfaRepeatRows = rd[0];
                h.CfaRepeatCols = rd[1];
            }

            if (raw.TryGetValue(33422, out var pattern))
            {
                h.CfaPattern = Bytes(pattern).Select(b => (int)b).ToArray();
            }

            h.CfaLayout = (int)First(raw, 50711, 1);
            if (raw.TryGetValue(50829, out var area) && Numbers(area).Select(v => (int)v).ToArray() is { Length: 4 } a)
            {
                h.ActiveArea = a;
            }

            if (raw.TryGetValue(50719, out var cropOrigin) && Numbers(cropOrigin).ToArray() is { Length: 2 } co)
            {
                h.DefaultCropOrigin = co;
            }

            if (raw.TryGetValue(50720, out var cropSize) && Numbers(cropSize).ToArray() is { Length: 2 } cs)
            {
                h.DefaultCropSize = cs;
            }

            if (raw.TryGetValue(50713, out var blackRepeat) && Numbers(blackRepeat).Select(v => (int)v).ToArray() is { Length: 2 } br)
            {
                h.BlackRepeatRows = Math.Max(1, br[0]);
                h.BlackRepeatCols = Math.Max(1, br[1]);
            }

            if (raw.TryGetValue(50714, out var black))
            {
                h.BlackLevel = Numbers(black).ToArray();
            }

            if (raw.TryGetValue(50715, out var dh))
            {
                h.BlackLevelDeltaH = Numbers(dh).ToArray();
            }

            if (raw.TryGetValue(50716, out var dv))
            {
                h.BlackLevelDeltaV = Numbers(dv).ToArray();
            }

            if (raw.TryGetValue(50717, out var white))
            {
                h.WhiteLevel = Numbers(white).ToArray();
            }

            if (raw.TryGetValue(50712, out var lin) && lin.Count is > 1 and <= 65536)
            {
                h.Linearization = Numbers(lin).Select(v => (ushort)Math.Clamp(v, 0, 65535)).ToArray();
            }

            h.OpcodeList1 = raw.TryGetValue(51008, out var op1) ? Bytes(op1) : null;
            h.OpcodeList2 = raw.TryGetValue(51009, out var op2) ? Bytes(op2) : null;
            h.OpcodeList3 = raw.TryGetValue(51022, out var op3) ? Bytes(op3) : null;
        }

        private string? Check()
        {
            if (h.Photometric == 34892)
            {
                return "linear-raw";
            }

            if (h.Compression != 1)
            {
                return "compression:" + h.Compression.ToString(CultureInfo.InvariantCulture);
            }

            if (h.BitsPerSample is not (8 or 16))
            {
                return "bits:" + h.BitsPerSample.ToString(CultureInfo.InvariantCulture);
            }

            if (h.SamplesPerPixel != 1 || h.PlanarConfiguration != 1)
            {
                return "planar";
            }

            if (h.CfaRepeatRows != 2 || h.CfaRepeatCols != 2 || h.CfaLayout != 1 || !IsBayer(h.CfaPattern))
            {
                return "cfa";
            }

            if (h.ColorMatrix1 is null)
            {
                return "no-color";
            }

            if (h.AsShotNeutral is null && h.AsShotWhiteXy is null)
            {
                return "no-white";
            }

            if (h.RawWidth <= 0 || h.RawHeight <= 0 || h.ActiveWidth <= 1 || h.ActiveHeight <= 1)
            {
                return "header";
            }

            var tiled = h.TileWidth > 0 && h.TileLength > 0;
            if (tiled ? h.TileOffsets.Length == 0 : h.StripOffsets.Length == 0)
            {
                return "header";
            }

            return Plausible() ? null : "header";
        }

        /// <summary>
        /// Maße passen zu den Daten (Nachtrag 0.5.59 H12): aktive Fläche im Rohbild, höchstens 65 535 px je Seite, Streifen bzw. Kacheln
        /// decken das Rohbild und liegen in der Datei — sonst forderte ein beschädigter Kopf (z. B. Breite 0x7FFFFFFF) beim Entwickeln
        /// gigabyteweise Speicher an und der Hilfsprozess endete mit „zu wenig Arbeitsspeicher“, bei jedem Versuch.
        /// </summary>
        private bool Plausible()
        {
            if (h.RawWidth > 65_535 || h.RawHeight > 65_535)
            {
                return false;
            }

            if (h.ActiveArea is { Length: 4 } a && (a[0] < 0 || a[1] < 0 || a[2] > h.RawHeight || a[3] > h.RawWidth || a[2] <= a[0] || a[3] <= a[1]))
            {
                return false;
            }

            var bytes = h.BitsPerSample / 8;
            var length = stream.Length;
            if (h.TileWidth > 0 && h.TileLength > 0)
            {
                long across = (h.RawWidth + h.TileWidth - 1) / h.TileWidth, down = (h.RawHeight + h.TileLength - 1) / h.TileLength;
                var tileBytes = (long)h.TileWidth * h.TileLength * bytes;
                return h.TileWidth <= 65_535 && h.TileLength <= 65_535 && h.TileOffsets.Length >= across * down
                       && h.TileOffsets.All(o => o >= 0 && o + tileBytes <= length);
            }

            var rows = Math.Max(1, h.RowsPerStrip);
            var stripsNeeded = (h.RawHeight + (long)rows - 1) / rows;
            if (h.StripOffsets.Length < stripsNeeded)
            {
                return false;
            }

            var rowBytes = (long)h.RawWidth * bytes;
            for (var i = 0; i < stripsNeeded; i++)
            {
                var stripRows = Math.Min(rows, h.RawHeight - (long)i * rows);
                var need = stripRows * rowBytes;
                if (h.StripOffsets[i] < 0 || h.StripOffsets[i] + need > length
                    || (h.StripByteCounts.Length > i && h.StripByteCounts[i] < need))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Bayer-Muster 2 × 2: zwei Grün auf einer Diagonale, Rot und Blau auf der anderen (RGGB, BGGR, GRBG, GBRG).</summary>
        private static bool IsBayer(int[] p)
            => p.Length == 4 && ((p[1] == 1 && p[2] == 1 && p[0] + p[3] == 2 && p[0] != 1) || (p[0] == 1 && p[3] == 1 && p[1] + p[2] == 2 && p[1] != 1));

        // ------------------------------------------------------------------ TIFF-Bausteine

        private Dictionary<ushort, Entry> ReadIfd(long offset)
        {
            var result = new Dictionary<ushort, Entry>();
            if (offset < 8 || offset + 2 > stream.Length)
            {
                return result;
            }

            var countBytes = ReadBytes(offset, 2);
            var count = U16(countBytes, 0);
            if (count == 0 || count > 1024)
            {
                return result;
            }

            var raw = ReadBytes(offset + 2, count * 12);
            for (var i = 0; i < count; i++)
            {
                var at = i * 12;
                var tag = U16(raw, at);
                var type = U16(raw, at + 2);
                var n = U32(raw, at + 4);
                var size = TypeSize(type) * (long)n;
                var inline = size <= 4;
                result.TryAdd(tag, new Entry(tag, type, n, inline ? 0 : U32(raw, at + 8), inline, raw.AsSpan(at + 8, 4).ToArray()));
            }

            return result;
        }

        private byte[] Bytes(Entry e)
        {
            var size = TypeSize(e.Type) * (long)e.Count;
            if (size <= 0 || size > MaxValueBytes)
            {
                return [];
            }

            return e.Inline ? e.InlineBytes.AsSpan(0, (int)size).ToArray() : ReadBytes(e.ValueOffset, (int)size);
        }

        private IEnumerable<double> Numbers(Entry e)
        {
            var data = Bytes(e);
            var size = TypeSize(e.Type);
            if (size == 0)
            {
                yield break;
            }

            for (var i = 0; i + size <= data.Length; i += size)
            {
                yield return e.Type switch
                {
                    1 or 7 => data[i],
                    2 => data[i],
                    6 => (sbyte)data[i],
                    3 => U16(data, i),
                    8 => (short)U16(data, i),
                    4 or 13 => U32(data, i),
                    9 => (int)U32(data, i),
                    5 => U32(data, i + 4) == 0 ? 0 : U32(data, i) / (double)U32(data, i + 4),
                    10 => (int)U32(data, i + 4) == 0 ? 0 : (int)U32(data, i) / (double)(int)U32(data, i + 4),
                    11 => _little ? BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(i)) : BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(i)),
                    12 => _little ? BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(i)) : BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(i)),
                    _ => double.NaN,
                };
            }
        }

        private double First(Dictionary<ushort, Entry> ifd, ushort tag, double fallback = 0)
            => ifd.TryGetValue(tag, out var e) && Numbers(e).FirstOrDefault(double.NaN) is var v && double.IsFinite(v) ? v : fallback;

        private double? Positive(Dictionary<ushort, Entry> ifd, ushort tag)
            => ifd.TryGetValue(tag, out var e) && Numbers(e).FirstOrDefault(double.NaN) is var v && double.IsFinite(v) && v > 0 ? v : null;

        private double[]? Vector(Dictionary<ushort, Entry> ifd, ushort tag, int length)
        {
            if (!ifd.TryGetValue(tag, out var e))
            {
                return null;
            }

            var values = Numbers(e).ToArray();
            return values.Length >= length && values.Take(length).All(double.IsFinite) ? values.Take(length).ToArray() : null;
        }

        private string? Text(Dictionary<ushort, Entry> ifd, ushort tag)
        {
            if (!ifd.TryGetValue(tag, out var e) || e.Type != 2)
            {
                return null;
            }

            var text = Encoding.ASCII.GetString(Bytes(e)).TrimEnd('\0', ' ');
            return text.Length == 0 ? null : text;
        }

        private byte[] ReadBytes(long offset, int count)
        {
            if (offset < 0 || count < 0 || offset + count > stream.Length)
            {
                throw new EndOfStreamException("Außerhalb der Datei.");
            }

            var buffer = new byte[count];
            stream.Position = offset;
            stream.ReadExactly(buffer);
            return buffer;
        }

        private static int TypeSize(ushort type) => type switch
        {
            1 or 2 or 6 or 7 => 1,
            3 or 8 => 2,
            4 or 9 or 11 or 13 => 4,
            5 or 10 or 12 => 8,
            _ => 0,
        };

        private ushort U16(byte[] b, int at) => _little ? BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at)) : BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(at));

        private uint U32(byte[] b, int at) => _little ? BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at)) : BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at));
    }
}
