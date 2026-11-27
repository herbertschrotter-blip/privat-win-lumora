using System.Buffers.Binary;
using OpenCvSharp;

namespace Lumora.Imaging.Worker.Raw;

/// <summary>
/// GainMap (Opcode 9) der DNG-Opcode-Listen: Verstärkung je Ebene über ein Raster, bilinear (wie das DNG-SDK: relative Lage zum ganzen
/// Bild, Pixelmitte). In Liste 2 auf den Rohwerten vor dem Entmosaiken (Ebene 0, mit Zeilen-/Spaltenabstand je Bayer-Stelle), in
/// Liste 3 auf dem entmosaikten Bild (Ebenen R, G, B) — beides gegen die Vignettierung des Objektivs.
/// </summary>
internal sealed class DngGainMap
{
    public int Top { get; init; }

    public int Left { get; init; }

    public int Bottom { get; init; }

    public int Right { get; init; }

    public int Plane { get; init; }

    public int Planes { get; init; }

    public int RowPitch { get; init; } = 1;

    public int ColPitch { get; init; } = 1;

    public int PointsV { get; init; }

    public int PointsH { get; init; }

    public double SpacingV { get; init; }

    public double SpacingH { get; init; }

    public double OriginV { get; init; }

    public double OriginH { get; init; }

    public int MapPlanes { get; init; }

    public required float[] Gains { get; init; }

    public bool Covers(int row, int col) => row >= Top && row < Bottom && col >= Left && col < Right
                                            && (row - Top) % RowPitch == 0 && (col - Left) % ColPitch == 0;

    /// <summary>Stützstellen einer Achse (Index links, Index rechts, Anteil rechts) für Bildzeile bzw. -spalte.</summary>
    public (int I0, int I1, float A) Axis(int pixel, int imageSize, bool vertical)
    {
        var rel = (pixel + 0.5) / Math.Max(1, imageSize);
        double origin = vertical ? OriginV : OriginH, spacing = vertical ? SpacingV : SpacingH;
        var points = vertical ? PointsV : PointsH;
        var f = spacing > 0 ? (rel - origin) / spacing : 0;
        f = Math.Clamp(f, 0, points - 1);
        var i0 = (int)Math.Floor(f);
        var i1 = Math.Min(i0 + 1, points - 1);
        return (i0, i1, (float)(f - i0));
    }

    /// <summary>Verstärkung für Ebene <paramref name="plane"/> an den vorbereiteten Stützstellen.</summary>
    public float Gain((int I0, int I1, float A) v, (int I0, int I1, float A) h, int plane)
    {
        var mp = Math.Min(plane, MapPlanes - 1);
        var g = Gains;
        float g00 = g[(v.I0 * PointsH + h.I0) * MapPlanes + mp], g01 = g[(v.I0 * PointsH + h.I1) * MapPlanes + mp];
        float g10 = g[(v.I1 * PointsH + h.I0) * MapPlanes + mp], g11 = g[(v.I1 * PointsH + h.I1) * MapPlanes + mp];
        return (g00 * (1 - h.A) + g01 * h.A) * (1 - v.A) + (g10 * (1 - h.A) + g11 * h.A) * v.A;
    }
}

/// <summary>WarpRectilinear (Opcode 1): Verzeichnung und Farbsaum je Ebene, Mittelpunkt relativ zum Bild.</summary>
internal sealed class DngWarp
{
    /// <summary>Je Ebene kr0…kr3, kt0, kt1.</summary>
    public required double[][] Coefficients { get; init; }

    public double CenterX { get; init; }

    public double CenterY { get; init; }

    /// <summary>
    /// Rückwärts-Abbildung korrigiertes Bild → Rohbild für eine Ebene (DNG 1.6, WarpRectilinear): normierte Lage zum Mittelpunkt,
    /// radiales Polynom und tangentiale Anteile.
    /// </summary>
    public void MapToRaw(double[] k, double x, double y, double xc, double yc, double m, out double xr, out double yr)
    {
        double dx = (x - xc) / m, dy = (y - yc) / m;
        var r2 = dx * dx + dy * dy;
        var f = k[0] + r2 * (k[1] + r2 * (k[2] + r2 * k[3]));
        var dxt = k[4] * (2 * dx * dy) + k[5] * (r2 + 2 * dx * dx);
        var dyt = k[5] * (2 * dx * dy) + k[4] * (r2 + 2 * dy * dy);
        xr = xc + m * (f * dx + dxt);
        yr = yc + m * (f * dy + dyt);
    }

    /// <summary>
    /// Wendet die Korrektur auf ein ganzes Bild an (in Streifen, damit die Tabellen klein bleiben); <paramref name="scale"/> = Breite
    /// des Bildes / Breite der Stufe-3-Fläche (verkleinert gelesene Vorschau). Grün-Ebene für alle Kanäle — der Farbsaum-Anteil ist
    /// bei den gemessenen Kameras unter einem Pixel. Liefert ein neues Bild.
    /// </summary>
    public unsafe Mat Apply(Mat src, int fullWidth, int fullHeight, double scale, InterpolationFlags interpolation)
    {
        var k = Coefficients[Math.Min(1, Coefficients.Length - 1)];
        double xc = CenterX * (fullWidth - 1), yc = CenterY * (fullHeight - 1);
        double mx = Math.Max(xc, fullWidth - 1 - xc), my = Math.Max(yc, fullHeight - 1 - yc);
        var m = Math.Sqrt(mx * mx + my * my);
        int w = src.Width, h = src.Height;
        var dst = new Mat(h, w, src.Type());
        const int strip = 256;
        for (var y0 = 0; y0 < h; y0 += strip)
        {
            var rows = Math.Min(strip, h - y0);
            using var mapX = new Mat(rows, w, MatType.CV_32FC1);
            using var mapY = new Mat(rows, w, MatType.CV_32FC1);
            var px = (float*)mapX.Data;
            var py = (float*)mapY.Data;
            Parallel.For(0, rows, new ParallelOptions { MaxDegreeOfParallelism = WorkerThreads.Count }, yy =>
            {
                var Y = (y0 + yy + 0.5) / scale - 0.5;
                for (var x = 0; x < w; x++)
                {
                    var X = (x + 0.5) / scale - 0.5;
                    MapToRaw(k, X, Y, xc, yc, m, out var xr, out var yr);
                    px[(long)yy * w + x] = (float)((xr + 0.5) * scale - 0.5);
                    py[(long)yy * w + x] = (float)((yr + 0.5) * scale - 0.5);
                }
            });
            using var view = new Mat(dst, new Rect(0, y0, w, rows));
            Cv2.Remap(src, view, mapX, mapY, interpolation, BorderTypes.Reflect101);
        }

        return dst;
    }
}

/// <summary>Opcode-Listen einer DNG-Datei (immer Big Endian): die beiden genutzten Opcodes, übrige werden übergangen.</summary>
internal static class DngOpcodes
{
    public static (List<DngGainMap> Gains, DngWarp? Warp) Parse(byte[]? list)
    {
        var gains = new List<DngGainMap>();
        DngWarp? warp = null;
        if (list is null || list.Length < 4)
        {
            return (gains, warp);
        }

        try
        {
            var count = BinaryPrimitives.ReadUInt32BigEndian(list);
            var p = 4;
            for (var i = 0; i < count && p + 16 <= list.Length; i++)
            {
                var id = BinaryPrimitives.ReadUInt32BigEndian(list.AsSpan(p));
                var size = (int)BinaryPrimitives.ReadUInt32BigEndian(list.AsSpan(p + 12));
                p += 16;
                if (size < 0 || p + size > list.Length)
                {
                    break;
                }

                var d = list.AsSpan(p, size);
                if (id == 9 && size >= 76)
                {
                    gains.Add(GainMap(d.ToArray()));
                }
                else if (id == 1 && size >= 4)
                {
                    warp ??= Warp(d);
                }

                p += size;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            // kaputte Liste: ohne Korrektur weiter
        }

        return (gains, warp);
    }

    private static DngGainMap GainMap(byte[] d)
    {
        uint U(int o) => BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(o));
        double D(int o) => BinaryPrimitives.ReadDoubleBigEndian(d.AsSpan(o));
        int pointsV = (int)U(32), pointsH = (int)U(36), planes = (int)Math.Max(1, U(72));
        var n = pointsV * pointsH * planes;
        if (pointsV < 1 || pointsH < 1 || 76 + n * 4L > d.Length)
        {
            throw new ArgumentException("GainMap abgeschnitten.");
        }

        var gains = new float[n];
        for (var i = 0; i < n; i++)
        {
            gains[i] = BinaryPrimitives.ReadSingleBigEndian(d.AsSpan(76 + i * 4));
        }

        return new DngGainMap
        {
            Top = (int)U(0),
            Left = (int)U(4),
            Bottom = (int)U(8),
            Right = (int)U(12),
            Plane = (int)U(16),
            Planes = (int)Math.Max(1, U(20)),
            RowPitch = (int)Math.Max(1, U(24)),
            ColPitch = (int)Math.Max(1, U(28)),
            PointsV = pointsV,
            PointsH = pointsH,
            SpacingV = D(40),
            SpacingH = D(48),
            OriginV = D(56),
            OriginH = D(64),
            MapPlanes = planes,
            Gains = gains,
        };
    }

    private static DngWarp? Warp(ReadOnlySpan<byte> d)
    {
        var planes = (int)BinaryPrimitives.ReadUInt32BigEndian(d);
        if (planes < 1 || 4 + planes * 48 + 16 > d.Length)
        {
            return null;
        }

        var k = new double[planes][];
        for (var p = 0; p < planes; p++)
        {
            k[p] = new double[6];
            for (var j = 0; j < 6; j++)
            {
                k[p][j] = BinaryPrimitives.ReadDoubleBigEndian(d[(4 + (p * 6 + j) * 8)..]);
            }
        }

        var cx = BinaryPrimitives.ReadDoubleBigEndian(d[(4 + planes * 48)..]);
        var cy = BinaryPrimitives.ReadDoubleBigEndian(d[(4 + planes * 48 + 8)..]);
        // ohne Wirkung (Einheits-Polynom) nicht anwenden
        var identity = k.All(c => Math.Abs(c[0] - 1) < 1e-9 && Math.Abs(c[1]) < 1e-12 && Math.Abs(c[2]) < 1e-12 && Math.Abs(c[3]) < 1e-12 && Math.Abs(c[4]) < 1e-12 && Math.Abs(c[5]) < 1e-12);
        return identity ? null : new DngWarp { Coefficients = k, CenterX = cx, CenterY = cy };
    }
}
