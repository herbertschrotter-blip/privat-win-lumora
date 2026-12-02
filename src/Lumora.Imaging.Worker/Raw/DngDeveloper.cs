using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OpenCvSharp;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Protocol.Raw;

namespace Lumora.Imaging.Worker.Raw;

/// <summary>
/// Eigene 16-bit-Entwicklung der DNG (ADR-0078 Stufe 3, Abnahme 2026-11-18 Nr. 3; Port aus Spike 20, an den Hilfsprozess angepasst):
/// Rohwerte direkt aus der Datei (unkomprimiert, 2 × 2-Bayer), Linearisierung, Schwarz-/Weißwert, gemeinsamer Weißabgleich der Serie,
/// GainMap der Opcode-Liste 2, Entmosaiken (OpenCV kantenbewusst, 16 bit; für die Vorschau 2 × 2 zusammengefasst), Lichter-Rekonstruktion
/// (Farbverhältnisse aus der ungesättigten Umgebung), GainMap der Liste 3, Kamera → ProPhoto nach der DNG-Spezifikation, Kameraprofil
/// (HueSatMap, LookTable), Belichtung der Serie, farbtonerhaltende Schulter, sRGB-Gamma, sanftes S, Farbrauschminderung,
/// Verzeichnung (WarpRectilinear), Standard-Zuschnitt, Ausrichtung und Schärfung in voller Auflösung. Ergebnis BGR 16 bit (bzw.
/// 8 bit für die Vorschau), sRGB. WIC-frei; ein Lauf je Bild, thread-sicher.
/// </summary>
internal static class DngDeveloper
{
    /// <summary>Lineares Licht → sRGB (16 bit), 2^18 Stufen.</summary>
    private static readonly ushort[] GammaLut = Enumerable.Range(0, (1 << 18) + 1).Select(i =>
    {
        var l = i / (double)(1 << 18);
        var c = l <= 0.0031308 ? l * 12.92 : 1.055 * Math.Pow(l, 1 / 2.4) - 0.055;
        return (ushort)Math.Clamp(Math.Round(c * 65535), 0, 65535);
    }).ToArray();

    /// <summary>Schulter: linear bis hierhin, darüber weich gegen 1 (Steigung stetig; Spike 20).</summary>
    internal const double Knee = 0.8;

    /// <summary>Stärke des sanften S im Gamma-Raum (wie Rohkonverter; Spike 20 und Stufe 1 kalibriert mit 0,2).</summary>
    internal const double SCurve = 0.2;

    /// <summary>Entwickelt ein DNG. <paramref name="maxEdge"/>: längste Kante (0 = volle Größe).</summary>
    public static Mat Develop(DngHeader h, string path, RawDevelopSpec spec, double exposureFactor, int maxEdge, bool sixteen, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(h);
        ArgumentNullException.ThrowIfNull(spec);
        if (!h.IsSupported)
        {
            throw new NotSupportedException("DNG-Variante nicht unterstützt: " + h.Unsupported);
        }

        var (cropW, cropH) = h.CroppedSize;
        var half = maxEdge > 0 && maxEdge * 2 <= Math.Max(cropW, cropH);
        var neutral = Normalize3(RawSeries.NeutralFor(h, spec.Neutral, spec.WhiteXy));
        var mul = new[] { 1 / neutral[0], 1 / neutral[1], 1 / neutral[2] };
        var head = Math.Max(4.0, 1.2 * mul.Max());
        var conversion = DngColor.ForNeutral(h, neutral);
        var lens = spec.Lens ? DngOpcodes.Parse(h.OpcodeList3) : (new List<DngGainMap>(), null);
        var list2 = spec.Lens ? DngOpcodes.Parse(h.OpcodeList2).Gains : [];
        Mat bgr;
        using (var cfa = ReadCfa(h, path, ct))
        {
            ct.ThrowIfCancellationRequested();
            Normalize(h, cfa, mul, head, list2);
            ct.ThrowIfCancellationRequested();
            bgr = half ? HalfSize(cfa, h.CfaPattern) : Demosaic(cfa, h.CfaPattern);
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            var scale = half ? 0.5 : 1.0;
            if (!half)
            {
                FixClipEdge(bgr, mul[1], head);
            }

            var ratios = RatioMap.Build(bgr, head, mul[0], mul[1], mul[2]);
            var hueSat = spec.Profile ? DngColor.Blend(h.HueSatMap1, h.HueSatMap2, conversion.Weight1) : null;
            var look = spec.Profile ? h.LookTable : null;
            var exposure = spec.Exposure * exposureFactor * Math.Pow(2, h.BaselineExposure);
            Render(bgr, head, mul, conversion.CameraToProPhoto, lens.Gains, h.ActiveWidth, h.ActiveHeight, scale, ratios, hueSat, look, exposure, spec.Tone);
            ct.ThrowIfCancellationRequested();
            if (spec.NoiseReduction)
            {
                ChromaNoiseReduction(bgr, scale);
            }

            if (lens.Warp is { } warp)
            {
                var warped = warp.Apply(bgr, h.ActiveWidth, h.ActiveHeight, scale, half ? InterpolationFlags.Linear : InterpolationFlags.Lanczos4);
                bgr.Dispose();
                bgr = warped;
            }

            bgr = Crop(bgr, h, scale);
            bgr = Orient(bgr, h.Orientation);
            var longEdge = Math.Max(bgr.Width, bgr.Height);
            if (maxEdge > 0 && longEdge > maxEdge)
            {
                var f = maxEdge / (double)longEdge;
                var small = new Mat();
                Cv2.Resize(bgr, small, new Size(Math.Max(1, (int)Math.Round(bgr.Width * f)), Math.Max(1, (int)Math.Round(bgr.Height * f))), 0, 0, InterpolationFlags.Area);
                bgr.Dispose();
                bgr = small;
            }
            else if (!half && spec.Sharpen > 0)
            {
                Sharpen(bgr, 0.9, Math.Clamp(spec.Sharpen, 0, 1.5), 3 * 257);
            }

            if (!sixteen)
            {
                var eight = new Mat();
                bgr.ConvertTo(eight, MatType.CV_8UC3, 1 / 257.0);
                bgr.Dispose();
                bgr = eight;
            }

            return bgr;
        }
        catch
        {
            bgr.Dispose();
            throw;
        }
    }

    private static double[] Normalize3(double[] n)
    {
        if (n is not { Length: 3 } || n.Any(v => !(v > 0)))
        {
            return [1, 1, 1];
        }

        var g = n[1];
        return [n[0] / g, 1, n[2] / g];
    }

    // ------------------------------------------------------------------ Rohwerte

    /// <summary>Rohwerte der aktiven Fläche (CV_16UC1), Linearisierung angewandt.</summary>
    internal static unsafe Mat ReadCfa(DngHeader h, string path, CancellationToken ct)
    {
        int top = h.ActiveArea.Length == 4 ? h.ActiveArea[0] : 0;
        int left = h.ActiveArea.Length == 4 ? h.ActiveArea[1] : 0;
        int w = h.ActiveWidth, hh = h.ActiveHeight;
        var bps = h.BitsPerSample / 8;
        var mat = new Mat(hh, w, MatType.CV_16UC1);
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
            var length = RandomAccess.GetLength(handle);
            var swap = !h.LittleEndian && bps == 2;
            var lin = h.Linearization;
            if (h.TileWidth > 0 && h.TileLength > 0)
            {
                ReadTiles(h, handle, length, mat, top, left, bps, swap, ct);
            }
            else
            {
                ReadStrips(h, handle, length, mat, top, left, bps, swap, ct);
            }

            if (lin is { Length: > 1 })
            {
                var p = (ushort*)mat.Data;
                var step = mat.Step() / 2;
                var max = lin.Length - 1;
                Parallel.For(0, hh, new ParallelOptions { MaxDegreeOfParallelism = WorkerThreads.Count }, y =>
                {
                    var row = p + y * step;
                    for (var x = 0; x < w; x++)
                    {
                        row[x] = lin[Math.Min(row[x], max)];
                    }
                });
            }

            return mat;
        }
        catch
        {
            mat.Dispose();
            throw;
        }
    }

    private static unsafe void ReadStrips(DngHeader h, SafeFileHandle handle, long length, Mat mat, int top, int left, int bps, bool swap, CancellationToken ct)
    {
        int w = mat.Width, hh = mat.Height, rawW = h.RawWidth;
        var rps = Math.Max(1, h.RowsPerStrip);
        var rowBytes = (long)rawW * bps;
        var buffer = new byte[(long)w * bps];
        var step = mat.Step();
        for (var y = 0; y < hh; y++)
        {
            if ((y & 63) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var ry = y + top;
            var strip = ry / rps;
            if (strip >= h.StripOffsets.Length)
            {
                throw new InvalidDataException("Rohbild kürzer als angegeben.");
            }

            var offset = h.StripOffsets[strip] + (ry - strip * rps) * rowBytes + (long)left * bps;
            if (offset + buffer.Length > length)
            {
                throw new InvalidDataException("Rohbild abgeschnitten.");
            }

            RandomAccess.Read(handle, buffer, offset);
            CopyRow(buffer, (byte*)mat.Data + y * step, w, bps, swap);
        }
    }

    private static unsafe void ReadTiles(DngHeader h, SafeFileHandle handle, long length, Mat mat, int top, int left, int bps, bool swap, CancellationToken ct)
    {
        int tw = h.TileWidth, tl = h.TileLength, across = (h.RawWidth + tw - 1) / tw;
        var tileRow = new byte[(long)tw * bps];
        var step = mat.Step();
        var bottom = top + mat.Height;
        var right = left + mat.Width;
        for (var ty = top / tl; ty * tl < bottom; ty++)
        {
            ct.ThrowIfCancellationRequested();
            for (var tx = left / tw; tx * tw < right; tx++)
            {
                var index = ty * across + tx;
                if (index >= h.TileOffsets.Length)
                {
                    throw new InvalidDataException("Kachel fehlt.");
                }

                var x0 = Math.Max(left, tx * tw);
                var x1 = Math.Min(right, (tx + 1) * tw);
                for (var ry = Math.Max(top, ty * tl); ry < Math.Min(bottom, (ty + 1) * tl); ry++)
                {
                    var offset = h.TileOffsets[index] + ((long)(ry - ty * tl) * tw + (x0 - tx * tw)) * bps;
                    var count = (x1 - x0) * bps;
                    if (offset + count > length)
                    {
                        throw new InvalidDataException("Kachel abgeschnitten.");
                    }

                    RandomAccess.Read(handle, tileRow.AsSpan(0, count), offset);
                    CopyRow(tileRow, (byte*)mat.Data + (ry - top) * step + (long)(x0 - left) * 2, x1 - x0, bps, swap);
                }
            }
        }
    }

    private static unsafe void CopyRow(byte[] src, byte* dst, int count, int bps, bool swap)
    {
        var d = (ushort*)dst;
        if (bps == 1)
        {
            for (var x = 0; x < count; x++)
            {
                d[x] = src[x];
            }

            return;
        }

        if (!swap)
        {
            Marshal.Copy(src, 0, (IntPtr)dst, count * 2);
            return;
        }

        for (var x = 0; x < count; x++)
        {
            d[x] = (ushort)(src[2 * x] << 8 | src[2 * x + 1]);
        }
    }

    /// <summary>
    /// Schwarzwert abziehen (je Stelle des Wiederholmusters plus Zeilen-/Spaltenversatz), auf den Weißwert normieren, Weißabgleich und
    /// GainMap der Liste 2 anwenden — in place als 16 bit mit 65 535 ≙ <paramref name="head"/> (Weiß nach Weißabgleich = Faktor des Kanals).
    /// </summary>
    private static unsafe void Normalize(DngHeader h, Mat cfa, double[] mul, double head, List<DngGainMap> list2)
    {
        int w = cfa.Width, hh = cfa.Height;
        var pattern = h.CfaPattern;
        var white = h.WhiteLevel.Length > 0 ? h.WhiteLevel[0] : (1 << h.BitsPerSample) - 1;
        int br = h.BlackRepeatRows, bc = h.BlackRepeatCols;
        var black = h.BlackLevel;
        var dh = h.BlackLevelDeltaH;
        var dv = h.BlackLevelDeltaV;
        var p0 = (ushort*)cfa.Data;
        var step = cfa.Step() / 2;
        var outScale = 65535.0 / head;
        Parallel.For(0, hh, new ParallelOptions { MaxDegreeOfParallelism = WorkerThreads.Count }, y =>
        {
            var row = p0 + y * step;
            var deltaV = dv.Length > y ? dv[y] : 0;
            for (var x = 0; x < w; x++)
            {
                var bIndex = (y % br) * bc + x % bc;
                var b = (bIndex < black.Length ? black[bIndex] : black[0]) + deltaV + (dh.Length > x ? dh[x] : 0);
                var c = pattern[(y & 1) * 2 + (x & 1)];
                var v = (row[x] - b) / Math.Max(1, white - b) * mul[c];
                if (list2.Count > 0)
                {
                    foreach (var g in list2)
                    {
                        // Liste 2 wirkt auf das Stufe-2-Bild: die aktive Fläche mit Ursprung 0/0 (DNG-SDK, Android-DngCreator) — nicht auf
                        // das Rohbild mit Rand (bis 0.5.58: um die aktive Fläche verschoben, bei ungeradem Versatz kippte die Bayer-Stelle)
                        if (g.Covers(y, x))
                        {
                            v *= g.Gain(g.Axis(y, hh, true), g.Axis(x, w, false), 0);
                        }
                    }
                }

                var s = v * outScale;
                row[x] = (ushort)(s <= 0 ? 0 : s >= 65535 ? 65535 : s + 0.5);
            }
        });
    }

    private static ColorConversionCodes BayerCode(int[] pattern) => (pattern[0], pattern[1]) switch
    {
        // OpenCV benennt nach der zweiten Zeile: RGGB ↔ BayerBG
        (0, 1) => ColorConversionCodes.BayerBG2BGR_EA,
        (1, 0) => ColorConversionCodes.BayerGB2BGR_EA,
        (2, 1) => ColorConversionCodes.BayerRG2BGR_EA,
        _ => ColorConversionCodes.BayerGR2BGR_EA,
    };

    private static Mat Demosaic(Mat cfa, int[] pattern)
    {
        var bgr = new Mat();
        Cv2.Demosaicing(cfa, bgr, BayerCode(pattern), 3);
        return bgr;
    }

    /// <summary>Halbe Größe ohne Entmosaiken: je 2 × 2-Feld Rot, Mittel der Grün, Blau (Vorschau, schnell).</summary>
    private static unsafe Mat HalfSize(Mat cfa, int[] pattern)
    {
        int w = cfa.Width / 2, h = cfa.Height / 2;
        var bgr = new Mat(h, w, MatType.CV_16UC3);
        var src = (ushort*)cfa.Data;
        var sst = cfa.Step() / 2;
        var dst = (ushort*)bgr.Data;
        var dstStep = bgr.Step() / 2;
        Parallel.For(0, h, new ParallelOptions { MaxDegreeOfParallelism = WorkerThreads.Count }, y =>
        {
            var r0 = src + 2 * y * sst;
            var r1 = r0 + sst;
            var d = dst + y * dstStep;
            for (var x = 0; x < w; x++)
            {
                int r = 0, g = 0, b = 0;
                Span<int> v = [r0[2 * x], r0[2 * x + 1], r1[2 * x], r1[2 * x + 1]];
                for (var i = 0; i < 4; i++)
                {
                    switch (pattern[i])
                    {
                        case 0: r = v[i]; break;
                        case 1: g += v[i]; break;
                        default: b = v[i]; break;
                    }
                }

                d[x * 3] = (ushort)b;
                d[x * 3 + 1] = (ushort)((g + 1) / 2);
                d[x * 3 + 2] = (ushort)r;
            }
        });
        return bgr;
    }

    /// <summary>
    /// Rand der gesättigten Fläche (meist Silhouette vor hellem Himmel): das Entmosaiken hinterlässt dort einen 1-px-Reißverschluss —
    /// in einem 2 px breiten Band durch den 3 × 3-Median ersetzen (Spike 20).
    /// </summary>
    private static void FixClipEdge(Mat bgr16, double greenClip, double head)
    {
        using var g = new Mat();
        Cv2.ExtractChannel(bgr16, g, 1);
        using var clip = new Mat();
        Cv2.Threshold(g, clip, greenClip * 0.95 * 65535 / head, 255, ThresholdTypes.Binary);
        using var clip8 = new Mat();
        clip.ConvertTo(clip8, MatType.CV_8U);
        using var dil = new Mat();
        using var ero = new Mat();
        Cv2.Dilate(clip8, dil, null);
        Cv2.Erode(clip8, ero, null);
        using var band = new Mat();
        Cv2.Subtract(dil, ero, band);
        if (Cv2.CountNonZero(band) == 0)
        {
            return;
        }

        using var median = new Mat();
        Cv2.MedianBlur(bgr16, median, 3);
        median.CopyTo(bgr16, band);
    }

    // ------------------------------------------------------------------ Farbe und Tonwert

    /// <summary>
    /// Je Pixel (in place, 16 bit): Lichter-Rekonstruktion, GainMap der Liste 3, Lichter nach Weiß, Kamera → ProPhoto, Kameraprofil,
    /// Belichtung, LookTable, sRGB linear (außerhalb des Farbraums zur Leuchtdichte hin entsättigt), Schulter, sRGB-Gamma, sanftes S.
    /// </summary>
    private static unsafe void Render(Mat bgr, double head, double[] mul, Mat3 toProPhoto, List<DngGainMap> gains, int stageW, int stageH, double scale,
        RatioMap ratios, DngHueSatMap? hueSat, DngHueSatMap? look, double exposure, bool tone)
    {
        int w = bgr.Width, h = bgr.Height;
        var p0 = (ushort*)bgr.Data;
        var step = bgr.Step() / 2;
        var sc = head / 65535.0;
        double clipR = mul[0], clipG = mul[1], clipB = mul[2];
        var m = toProPhoto;
        var s = DngColor.ProPhotoToSrgb;
        // Jede GainMap auf ihre Ebenen [Plane, Plane + Planes) und ihre Fläche (Stufe-3-Koordinaten, Zeilen-/Spaltenabstand)
        var maps = gains.Where(g => g.Plane < 3).ToArray();
        var cols = Enumerable.Range(0, w).Select(x => (int)((x + 0.5) / scale - 0.5)).ToArray();
        var gxs = maps.Select(g => cols.Select(c => g.Axis(c, stageW, false)).ToArray()).ToArray();
        Parallel.For(0, h, new ParallelOptions { MaxDegreeOfParallelism = WorkerThreads.Count }, y =>
        {
            var row = p0 + y * step;
            var stageY = (int)((y + 0.5) / scale - 0.5);
            var gys = maps.Select(g => g.Axis(stageY, stageH, true)).ToArray();
            for (var x = 0; x < w; x++)
            {
                var px = row + x * 3;
                double cb = px[0] * sc, cg = px[1] * sc, cr = px[2] * sc;
                double tr = Ramp(cr / clipR), tg = Ramp(cg / clipG), tb = Ramp(cb / clipB);
                if (tr + tg + tb > 0)
                {
                    Reconstruct(ref cr, ref cg, ref cb, tr, tg, tb, ratios, x, y);
                }

                for (var i = 0; i < maps.Length; i++)
                {
                    var g = maps[i];
                    if (!g.Covers(stageY, cols[x]))
                    {
                        continue;
                    }

                    var hx = gxs[i][x];
                    for (var plane = g.Plane; plane < Math.Min(3, g.Plane + g.Planes); plane++)
                    {
                        var k = g.Gain(gys[i], hx, plane - g.Plane);
                        switch (plane)
                        {
                            case 0: cr *= k; break;
                            case 1: cg *= k; break;
                            default: cb *= k; break;
                        }
                    }
                }

                ToWhite(ref cr, ref cg, ref cb, Math.Min(tr, Math.Min(tg, tb)), clipR, clipG, clipB);
                var (pr, pg, pb) = m.Apply(cr, cg, cb);
                float fr = (float)Math.Max(0, pr), fg = (float)Math.Max(0, pg), fb = (float)Math.Max(0, pb);
                if (hueSat is not null)
                {
                    DngColor.ApplyMap(hueSat, ref fr, ref fg, ref fb);
                }

                fr *= (float)exposure;
                fg *= (float)exposure;
                fb *= (float)exposure;
                if (look is not null)
                {
                    DngColor.ApplyMap(look, ref fr, ref fg, ref fb);
                }

                var (lr, lg, lb) = s.Apply(fr, fg, fb);
                var min = Math.Min(lr, Math.Min(lg, lb));
                if (min < 0)
                {
                    // außerhalb von sRGB: zur Leuchtdichte hin entsättigen, bis kein Kanal negativ ist
                    var yl = Math.Max(0, 0.2126 * lr + 0.7152 * lg + 0.0722 * lb);
                    var t = yl / Math.Max(1e-9, yl - min);
                    lr = yl + (lr - yl) * t;
                    lg = yl + (lg - yl) * t;
                    lb = yl + (lb - yl) * t;
                }

                var mx = Math.Max(lr, Math.Max(lg, lb));
                if (tone && mx > Knee)
                {
                    var k = Shoulder(mx) / mx;
                    lr *= k;
                    lg *= k;
                    lb *= k;
                }
                else if (mx > 1)
                {
                    lr /= mx;
                    lg /= mx;
                    lb /= mx;
                }

                px[2] = Encode(lr, tone);
                px[1] = Encode(lg, tone);
                px[0] = Encode(lb, tone);
            }
        });
    }

    /// <summary>
    /// Lichter-Rekonstruktion eines Pixels mit (fast) gesättigten Kanälen (Werte nach Weißabgleich, <paramref name="tr"/>…: Anteil der
    /// Sättigung 0…1; Nachtrag 0.5.59 — lila Säume, Magenta-Ring um die Sonne):
    /// <list type="number">
    /// <item>Jeder gesättigte Kanal wird aus <b>beiden</b> anderen geschätzt (Farbverhältnisse der hellen, ungesättigten Umgebung,
    /// gewichtetes geometrisches Mittel nach deren Ungesättigtheit) und nur angehoben. Bisher schätzte Grün nur aus Blau, solange Blau
    /// ungesättigt war — im weißlichen Dunst über dem Horizont und im Schein um die Sonne ist Rot im Verhältnis höher als im blauen
    /// Himmel der Umgebung, das geschätzte Grün fiel zu niedrig aus.</item>
    /// <item>Ein gesättigter Kanal ist nie der schwächste: er liegt mindestens beim kleineren der beiden anderen (sein wahrer Wert ist
    /// mindestens die Sättigung; ein Grün unter Rot und Blau ist eine Folge der Kappung, nicht des Motivs).</item>
    /// <item>Gesättigtes Grün nie magentastichiger als die Umgebung: Grün mindestens beim geometrischen Mittel von Rot und Blau mal dem
    /// Verhältnis der Umgebung (höchstens 1 — nie grünstichig). Sonst blieben, wo Grün und Blau sättigen, beide auf ihrer Kappung
    /// stehen (ihr Verhältnis ist dann ein Zufall der Weißabgleich-Faktoren) und mit dem echten Rot entstand Lila — so im Dunst über dem
    /// Horizont, wo das Verhältnis der Umgebung von Bergen und Dunst stammt.</item>
    /// </list>
    /// Ungesättigte Pixel ändert das nicht.
    /// </summary>
    internal static void Reconstruct(ref double cr, ref double cg, ref double cb, double tr, double tg, double tb, RatioMap ratios, int x, int y)
    {
        ratios.Sample(x, y, out var rGb, out var rGr, out var rBr);
        rGb = Math.Max(rGb, 1e-3);
        rGr = Math.Max(rGr, 1e-3);
        rBr = Math.Max(rBr, 1e-3);
        var eg = Estimate(cb * rGb, 1 - tb, cr * rGr, 1 - tr);
        var eb = Estimate(cr * rBr, 1 - tr, cg / rGb, 1 - tg);
        var er = Estimate(cg / rGr, 1 - tg, cb / rBr, 1 - tb);
        double ng = cg + tg * Math.Max(0, eg - cg), nb = cb + tb * Math.Max(0, eb - cb), nr = cr + tr * Math.Max(0, er - cr);
        ng += tg * Math.Max(0, Math.Min(nr, nb) - ng);
        ng += tg * Math.Max(0, Math.Sqrt(nr * nb) * Math.Min(1, rGr / Math.Sqrt(rBr)) - ng);
        nb += tb * Math.Max(0, Math.Min(nr, ng) - nb);
        nr += tr * Math.Max(0, Math.Min(ng, nb) - nr);
        cr = nr;
        cg = ng;
        cb = nb;
    }

    /// <summary>
    /// Lichter weich nach Weiß (Nachtrag 0.5.59 — Sonne als harte Scheibe ohne Schein): Je weiter ein Kanal über seiner Sättigung liegt
    /// (nach der Vignettierungs-Korrektur gemessen, also unabhängig von der Lage im Bild — sonst entstünden je Bild Ellipsen), desto
    /// unsicherer ist die Farbe der Rekonstruktion; sie wird zum hellsten Kanal hin gezogen (<see cref="WhiteSpan"/>), wo alle drei
    /// Kanäle sättigen ganz. Vorher blieb der Schein um die Sonne im Farbton des Himmels (die Schulter erhält den Farbton) und sprang erst
    /// am Rand der ganz gesättigten Scheibe nach Weiß. Pixel unter der Sättigung (Vignettierung herausgerechnet) bleiben, wie sie sind.
    /// </summary>
    internal static void ToWhite(ref double cr, ref double cg, ref double cb, double full, double clipR, double clipG, double clipB)
    {
        var over = Math.Max(cr / clipR, Math.Max(cg / clipG, cb / clipB)) - 1;
        var white = Math.Max(full, Smooth(over / WhiteSpan));
        if (white <= 0)
        {
            return;
        }

        var mm = Math.Max(cr, Math.Max(cg, cb));
        cr += (mm - cr) * white;
        cg += (mm - cg) * white;
        cb += (mm - cb) * white;
    }

    /// <summary>
    /// Überschuss über der Sättigung (Anteil), ab dem die Lichter ganz weiß sind: 2 = beim Dreifachen der Sättigung (gut 1,5 Blenden).
    /// Mit 1 (eine Blende) wurde der Schein im Gegenlicht zu einem weißen Fleck mit sichtbarer Kante zum Himmel (Kugel-15).
    /// </summary>
    internal const double WhiteSpan = 2.0;

    /// <summary>
    /// Schätzung eines gesättigten Kanals aus zwei anderen: gewichtetes geometrisches Mittel nach Ungesättigtheit; sind beide selbst
    /// gesättigt, die größere (beide sind nur Untergrenzen) — stetig dazwischen.
    /// </summary>
    private static double Estimate(double a, double wa, double b, double wb)
    {
        var low = Math.Max(a, b);
        var w = wa + wb;
        if (w <= 1e-6)
        {
            return low;
        }

        var geo = Math.Exp((wa * Math.Log(Math.Max(a, 1e-6)) + wb * Math.Log(Math.Max(b, 1e-6))) / w);
        var s = Math.Min(1, w);
        return s * geo + (1 - s) * low;
    }

    private static double Smooth(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static double Ramp(double q)
    {
        var t = Math.Clamp((q - 0.88) / 0.10, 0, 1);
        return t * t * (3 - 2 * t);
    }

    /// <summary>Farbtonerhaltende Schulter: linear bis <see cref="Knee"/>, darüber weich gegen 1.</summary>
    internal static double Shoulder(double x) => x <= Knee ? x : Knee + (1 - Knee) * (x - Knee) / ((x - Knee) + (1 - Knee));

    private static ushort Encode(double linear, bool tone)
    {
        var g = GammaLut[(int)(Math.Clamp(linear, 0, 1) * (1 << 18) + 0.5)] / 65535.0;
        if (tone)
        {
            g = (1 - SCurve) * g + SCurve * (3 * g * g - 2 * g * g * g);
        }

        return (ushort)Math.Clamp(Math.Round(g * 65535), 0, 65535);
    }

    /// <summary>Farbrauschen mindern wie die Standard-Farbrauschminderung der Rohkonverter: Cr/Cb leicht weichzeichnen.</summary>
    private static void ChromaNoiseReduction(Mat bgr, double scale)
    {
        using var ycc = new Mat();
        Cv2.CvtColor(bgr, ycc, ColorConversionCodes.BGR2YCrCb);
        var ch = ycc.Split();
        try
        {
            var sigma = 1.5 * scale;
            Cv2.GaussianBlur(ch[1], ch[1], new Size(0, 0), sigma);
            Cv2.GaussianBlur(ch[2], ch[2], new Size(0, 0), sigma);
            Cv2.Merge(ch, ycc);
        }
        finally
        {
            foreach (var c in ch)
            {
                c.Dispose();
            }
        }

        Cv2.CvtColor(ycc, bgr, ColorConversionCodes.YCrCb2BGR);
    }

    /// <summary>Standard-Zuschnitt (relativ zur aktiven Fläche), im Maßstab des Bildes.</summary>
    private static Mat Crop(Mat bgr, DngHeader h, double scale)
    {
        var (cw, ch) = h.CroppedSize;
        var x = (int)Math.Round(h.DefaultCropOrigin[0] * scale);
        var y = (int)Math.Round(h.DefaultCropOrigin[1] * scale);
        var rect = new Rect(x, y, (int)Math.Round(cw * scale), (int)Math.Round(ch * scale)) & new Rect(0, 0, bgr.Width, bgr.Height);
        if (rect.Width <= 0 || rect.Height <= 0 || (rect.Width == bgr.Width && rect.Height == bgr.Height))
        {
            return bgr;
        }

        var cropped = new Mat(bgr, rect).Clone();
        bgr.Dispose();
        return cropped;
    }

    /// <summary>EXIF-Ausrichtung anwenden (gleiche Zuordnung wie der WIC-Leser).</summary>
    internal static Mat Orient(Mat bgr, int orientation)
    {
        if (orientation is < 2 or > 8)
        {
            return bgr;
        }

        var result = new Mat();
        switch (orientation)
        {
            case 2:
                Cv2.Flip(bgr, result, FlipMode.Y);
                break;
            case 3:
                Cv2.Rotate(bgr, result, RotateFlags.Rotate180);
                break;
            case 4:
                Cv2.Flip(bgr, result, FlipMode.X);
                break;
            case 5:
                using (var t = new Mat())
                {
                    Cv2.Rotate(bgr, t, RotateFlags.Rotate90Clockwise);
                    Cv2.Flip(t, result, FlipMode.Y);
                }

                break;
            case 6:
                Cv2.Rotate(bgr, result, RotateFlags.Rotate90Clockwise);
                break;
            case 7:
                using (var t = new Mat())
                {
                    Cv2.Rotate(bgr, t, RotateFlags.Rotate90Counterclockwise);
                    Cv2.Flip(t, result, FlipMode.Y);
                }

                break;
            default:
                Cv2.Rotate(bgr, result, RotateFlags.Rotate90Counterclockwise);
                break;
        }

        bgr.Dispose();
        return result;
    }

    /// <summary>
    /// Unschärfemaske (σ, Anteil, Schwelle in 16-bit-Stufen), Überschwinger auf Min/Max der 3 × 3-Nachbarschaft begrenzt — kein Lichthof
    /// an harten Kanten (Spike 20, Ausgabeschärfung der Drohne). In Streifen.
    /// </summary>
    internal static unsafe void Sharpen(Mat img, double sigma, double amount, int threshold)
    {
        const int strip = 512, pad = 8;
        int rows = img.Rows, cols = img.Cols, n = cols * 3;
        // Die oberen Randzeilen eines Streifens gehören zum vorigen, der dann schon geschärft ist: sie kommen aus seiner ungeschärften
        // Kopie (bis 0.5.58 aus dem geschärften Bild — feine Streifen alle 512 Zeilen an Kanten)
        Mat? carry = null;
        try
        {
            for (var y0 = 0; y0 < rows; y0 += strip)
            {
                int a = Math.Max(0, y0 - pad), b = Math.Min(rows, y0 + strip + pad);
                using var src = new Mat(img, new Rect(0, a, cols, b - a)).Clone();
                var count = Math.Min(strip, rows - y0);
                var off = y0 - a;
                if (carry is not null && off > 0)
                {
                    using var head = new Mat(src, new Rect(0, 0, cols, off));
                    carry.CopyTo(head);
                }

                carry?.Dispose();
                var keep = Math.Min(pad, count);
                carry = new Mat(src, new Rect(0, off + count - keep, cols, keep)).Clone();
                using var blur = new Mat();
                Cv2.GaussianBlur(src, blur, new Size(0, 0), sigma);
                var srcRows = b - a;
                var sp = (byte*)src.Data;
                var bp = (byte*)blur.Data;
                var dp = (byte*)img.Data;
                long ss = src.Step(), bs = blur.Step(), ds = img.Step();
                Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = WorkerThreads.Count }, y =>
                {
                    var yy = y + off;
                    var s = (ushort*)(sp + yy * ss);
                    var bl = (ushort*)(bp + yy * bs);
                    var d = (ushort*)(dp + (y0 + y) * ds);
                    var su = (ushort*)(sp + Math.Max(0, yy - 1) * ss);
                    var sd = (ushort*)(sp + Math.Min(srcRows - 1, yy + 1) * ss);
                    for (var i = 0; i < n; i++)
                    {
                        var diff = s[i] - bl[i];
                        if (Math.Abs(diff) <= threshold)
                        {
                            continue;
                        }

                        var v = (int)(s[i] + amount * diff + (diff > 0 ? 0.5 : -0.5));
                        int il = i >= 3 ? i - 3 : i, ir = i + 3 < n ? i + 3 : i;
                        var lo = Math.Min(Math.Min(Math.Min(s[il], s[i]), s[ir]), Math.Min(Math.Min(su[il], su[i]), Math.Min(su[ir], Math.Min(Math.Min(sd[il], sd[i]), sd[ir]))));
                        var hi = Math.Max(Math.Max(Math.Max(s[il], s[i]), s[ir]), Math.Max(Math.Max(su[il], su[i]), Math.Max(su[ir], Math.Max(Math.Max(sd[il], sd[i]), sd[ir]))));
                        d[i] = (ushort)Math.Clamp(v, lo, hi);
                    }
                });
            }
        }
        finally
        {
            carry?.Dispose();
        }
    }
}

/// <summary>
/// Lichter-Rekonstruktion (Spike 20): Farbverhältnisse G/B, G/R, B/R aus ungesättigten, hellen Pixeln auf 1/8 Auflösung, Lücken
/// (gesättigte Bereiche) per Push-Pull aus der Umgebung gefüllt — am Rand der Sättigung stetig, keine harte Kante.
/// </summary>
internal sealed unsafe class RatioMap
{
    private const int F = 8;
    private float[] _gb = [], _gr = [], _br = [];
    private int _mw, _mh;
    private int _f = F;

    public static RatioMap Build(Mat bgr16, double head, double clipR, double clipG, double clipB)
    {
        int w = bgr16.Width, h = bgr16.Height;
        var f = Math.Max(2, Math.Min(F, Math.Min(w, h) / 32));
        int mw = (w + f - 1) / f, mh = (h + f - 1) / f;
        using var sGb = new Mat(mh, mw, MatType.CV_32FC1, Scalar.All(0));
        using var sGr = new Mat(mh, mw, MatType.CV_32FC1, Scalar.All(0));
        using var sBr = new Mat(mh, mw, MatType.CV_32FC1, Scalar.All(0));
        using var sW = new Mat(mh, mw, MatType.CV_32FC1, Scalar.All(0));
        var bp = (ushort*)bgr16.Data;
        var bst = bgr16.Step() / 2;
        var sc = head / 65535.0;
        float* pGb = (float*)sGb.Data, pGr = (float*)sGr.Data, pBr = (float*)sBr.Data, pW = (float*)sW.Data;
        Parallel.For(0, mh, new ParallelOptions { MaxDegreeOfParallelism = WorkerThreads.Count }, cy =>
        {
            for (var cx = 0; cx < mw; cx++)
            {
                double a = 0, b = 0, c = 0;
                var n = 0;
                for (var y = cy * f; y < Math.Min(h, cy * f + f); y += 2)
                {
                    for (var x = cx * f; x < Math.Min(w, cx * f + f); x += 2)
                    {
                        var p = bp + y * bst + x * 3;
                        double bb = p[0] * sc, g = p[1] * sc, r = p[2] * sc;
                        if (r >= clipR * 0.9 || g >= clipG * 0.9 || bb >= clipB * 0.9 || r < 0.01 || g < 0.01 || bb < 0.01)
                        {
                            continue;
                        }

                        // nur helle Pixel (Nachbarn der Sättigung, meist Himmel) — dunkle Umgebung verfälscht sonst den Farbton
                        if (Math.Max(r / clipR, Math.Max(g / clipG, bb / clipB)) < 0.5)
                        {
                            continue;
                        }

                        a += g / bb;
                        b += g / r;
                        c += bb / r;
                        n++;
                    }
                }

                if (n < 4)
                {
                    continue;
                }

                var o = cy * mw + cx;
                pGb[o] = (float)a;
                pGr[o] = (float)b;
                pBr[o] = (float)c;
                pW[o] = n;
            }
        });
        return new RatioMap { _mw = mw, _mh = mh, _f = f, _gb = PushPull(sGb, sW), _gr = PushPull(sGr, sW), _br = PushPull(sBr, sW) };
    }

    /// <summary>Gewichtete Summen → Mittelwerte, Lücken aus gröberen Ebenen aufgefüllt (ohne Daten: Verhältnis 1).</summary>
    private static float[] PushPull(Mat sum, Mat weight)
    {
        var values = new List<Mat> { sum.Clone() };
        var weights = new List<Mat> { weight.Clone() };
        try
        {
            var size = values[0].Size();
            while (size.Width > 2 && size.Height > 2)
            {
                var v = new Mat();
                var ww = new Mat();
                size = new Size((size.Width + 1) / 2, (size.Height + 1) / 2);
                Cv2.Resize(values[^1], v, size, 0, 0, InterpolationFlags.Area);
                Cv2.Resize(weights[^1], ww, v.Size(), 0, 0, InterpolationFlags.Area);
                values.Add(v);
                weights.Add(ww);
            }

            Mat? filled = null;
            for (var k = values.Count - 1; k >= 0; k--)
            {
                var v = values[k];
                var ww = weights[k];
                var f = new Mat(v.Size(), MatType.CV_32FC1);
                Mat? up = null;
                if (filled is not null)
                {
                    up = new Mat();
                    Cv2.Resize(filled, up, v.Size(), 0, 0, InterpolationFlags.Linear);
                }

                var vp = (float*)v.Data;
                var wp = (float*)ww.Data;
                var fp = (float*)f.Data;
                var upp = up is null ? null : (float*)up.Data;
                long n = (long)v.Rows * v.Cols;
                for (long i = 0; i < n; i++)
                {
                    float wv = wp[i], value = vp[i];
                    var own = wv > 1e-6f ? value / wv : 1f;
                    var alpha = Math.Clamp(wv / 4f, 0, 1); // 4 gültige Proben = volles Vertrauen
                    fp[i] = upp is null ? own : alpha * own + (1 - alpha) * upp[i];
                }

                up?.Dispose();
                filled?.Dispose();
                filled = f;
            }

            var result = new float[filled!.Rows * filled.Cols];
            Marshal.Copy(filled.Data, result, 0, result.Length);
            filled.Dispose();
            return result;
        }
        finally
        {
            values.ForEach(m => m.Dispose());
            weights.ForEach(m => m.Dispose());
        }
    }

    public void Sample(int x, int y, out double rGb, out double rGr, out double rBr)
    {
        double fx = Math.Clamp((x + 0.5) / _f - 0.5, 0, _mw - 1), fy = Math.Clamp((y + 0.5) / _f - 0.5, 0, _mh - 1);
        int x0 = (int)fx, y0 = (int)fy, x1 = Math.Min(x0 + 1, _mw - 1), y1 = Math.Min(y0 + 1, _mh - 1);
        double ax = fx - x0, ay = fy - y0;
        var mw = _mw;
        double S(float[] a) => (a[y0 * mw + x0] * (1 - ax) + a[y0 * mw + x1] * ax) * (1 - ay) + (a[y1 * mw + x0] * (1 - ax) + a[y1 * mw + x1] * ax) * ay;
        rGb = S(_gb);
        rGr = S(_gr);
        rBr = S(_br);
    }
}
