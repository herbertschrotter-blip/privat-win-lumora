using OpenCvSharp;
using Lumora.Imaging.Protocol;

namespace Lumora.Imaging.Worker.Panorama;

/// <summary>Ein ausgelagerter Ausschnitt einer Lücke (für LaMa in Lumora) samt seiner Lage im Ergebnis.</summary>
internal sealed record GapPatch(FillPatch Spec, Rect Tile, int Pole, double HalfFov, int ViewSize);

/// <summary>
/// Lücken füllen (ADR-0078 Stufe 3, ersetzt „Spalte fortsetzen, weich verwischen“ aus Stufe 1): mehrstufig über eine Bildpyramide — die
/// gedeckten Pixel werden grob nach fein in die Lücke gezogen (Push-Pull), so passt der Rand stetig an; danach feines Korn wie in der
/// Umgebung, damit die Füllung nicht wie Plastik wirkt. Gerechnet wird auf einer verkleinerten Fassung des Lückenbereichs (höchstens
/// ≈ 4 MP) und nur in die Lücken zurückgesetzt. Zenit und Nadir des 2 : 1-Bilds werden als Blick senkrecht nach oben bzw. unten gefüllt
/// (gnomonisch), sonst liefe die Füllung zum Pol hin in Streifen auseinander. Optional werden verkleinerte Ausschnitte für LaMa
/// (Lumora, „Foto verbessern“) ausgelagert und weich wieder eingesetzt. 8 oder 16 bit, in place.
/// </summary>
internal static class GapFiller
{
    /// <summary>Höchste Fläche der Arbeitsfassung (Pixel).</summary>
    internal const double WorkPixels = 4_000_000;

    /// <summary>Seitenlänge der Pol-Ansicht beim eigenen Füllen.</summary>
    internal const int PoleView = 2048;

    /// <summary>Seitenlänge der Ausschnitte für LaMa (das Modell rechnet mit 512; etwas Reserve für den Rand).</summary>
    internal const int PatchView = 1024;

    /// <summary>Höchstens so viele Rand-Ausschnitte für LaMa.</summary>
    internal const int MaxEdgePatches = 24;

    /// <summary>Lücken (255) im Bild füllen; <paramref name="wrap"/>: links und rechts laufen ineinander (360°).</summary>
    public static void Fill(Mat image, Mat holes, bool wrap, CancellationToken ct)
    {
        if (Cv2.CountNonZero(holes) == 0)
        {
            return;
        }

        var box = Cv2.BoundingRect(holes);
        var margin = Math.Max(48, Math.Max(box.Width, box.Height) / 6);
        var region = wrap
            ? new Rect(0, Math.Max(0, box.Y - margin), image.Width, Math.Min(image.Height, box.Bottom + margin) - Math.Max(0, box.Y - margin))
            : new Rect(Math.Max(0, box.X - margin), Math.Max(0, box.Y - margin), 0, 0);
        if (!wrap)
        {
            region.Width = Math.Min(image.Width, box.Right + margin) - region.X;
            region.Height = Math.Min(image.Height, box.Bottom + margin) - region.Y;
        }

        using var view = new Mat(image, region);
        using var hv = new Mat(holes, region);
        FillRegion(view, hv, wrap, ct);
    }

    /// <summary>2 : 1-Rundum-Bild: Zenit und Nadir über die Pol-Ansicht, übrige Lücken direkt.</summary>
    public static void FillEquirect(Mat image, Mat holes, CancellationToken ct)
    {
        foreach (var pole in new[] { -1, 1 })
        {
            ct.ThrowIfCancellationRequested();
            if (PoleCap(holes, pole) is not { } cap)
            {
                continue;
            }

            var n = Math.Min(PoleView, Math.Max(256, image.Width / 4));
            using var viewImage = ToView(image, pole, cap.HalfFov, n, InterpolationFlags.Linear);
            using var viewHoles = ToView(holes, pole, cap.HalfFov, n, InterpolationFlags.Nearest);
            Cv2.Threshold(viewHoles, viewHoles, 0, 255, ThresholdTypes.Binary);
            FillRegion(viewImage, viewHoles, wrap: false, ct);
            FromView(image, holes, viewImage, pole, cap.HalfFov, cap.Rows, feather: 0);
        }

        // was nach den Polen noch offen ist (selten: schmale Kerben am Horizont)
        using var rest = Remaining(holes, out var any);
        if (any)
        {
            Fill(image, rest, wrap: true, ct);
        }
    }

    // ------------------------------------------------------------------ Kern

    /// <summary>
    /// Push-Pull auf der verkleinerten Fassung, dann zurück in die Lücken (mit feinem Korn). Speicher begrenzt: verkleinert wird direkt
    /// aus dem Bild (Lücken vorher auf 0, danach durch die Deckung geteilt), zurückgeschrieben in Streifen — auch bei 450 MP nie eine
    /// Gleitkomma-Kopie in voller Größe.
    /// </summary>
    private static unsafe void FillRegion(Mat view, Mat holes, bool wrap, CancellationToken ct)
    {
        var area = (double)view.Width * view.Height;
        var f = Math.Min(1.0, Math.Sqrt(WorkPixels / Math.Max(1, area)));
        var size = new Size(Math.Max(2, (int)Math.Round(view.Width * f)), Math.Max(2, (int)Math.Round(view.Height * f)));
        var scale = Depth.Max(view);
        // Lücken auf 0 (sie werden ohnehin überschrieben) — so ist das Flächenmittel = Summe der gedeckten Werte
        view.SetTo(Scalar.All(0), holes);
        using var smallImg = new Mat();
        Cv2.Resize(view, smallImg, size, 0, 0, InterpolationFlags.Area);
        using var smallHoles = new Mat();
        Cv2.Resize(holes, smallHoles, size, 0, 0, InterpolationFlags.Area);
        using var smallValue = new Mat();
        smallImg.ConvertTo(smallValue, MatType.CV_32FC3, 1 / scale);
        using var smallWeight = new Mat();
        smallHoles.ConvertTo(smallWeight, MatType.CV_32F, -1 / 255.0, 1); // Deckung 0…1
        ct.ThrowIfCancellationRequested();
        using var filled = PushPull(smallValue, smallWeight, wrap);
        ct.ThrowIfCancellationRequested();
        var grain = GrainSigma(view, holes);

        // zurück in voller Größe, streifenweise: bikubisch vergrößert plus Korn, nur in die Lücken
        int w = view.Width, h = view.Height;
        var sixteen = Depth.Is16(view);
        const int strip = 256;
        var rng = new Random(4711);
        for (var y0 = 0; y0 < h; y0 += strip)
        {
            ct.ThrowIfCancellationRequested();
            var rows = Math.Min(strip, h - y0);
            using var holeStrip = new Mat(holes, new Rect(0, y0, w, rows));
            if (Cv2.CountNonZero(holeStrip) == 0)
            {
                continue;
            }

            using var mapX = new Mat(rows, w, MatType.CV_32FC1);
            using var mapY = new Mat(rows, w, MatType.CV_32FC1);
            var mx = (float*)mapX.Data;
            var my = (float*)mapY.Data;
            double fx = size.Width / (double)w, fy = size.Height / (double)h;
            for (var yy = 0; yy < rows; yy++)
            {
                var sy = (float)((y0 + yy + 0.5) * fy - 0.5);
                for (var x = 0; x < w; x++)
                {
                    mx[(long)yy * w + x] = (float)((x + 0.5) * fx - 0.5);
                    my[(long)yy * w + x] = sy;
                }
            }

            using var up = new Mat();
            Cv2.Remap(filled, up, mapX, mapY, InterpolationFlags.Cubic, wrap ? BorderTypes.Wrap : BorderTypes.Replicate);
            if (grain > 1e-4)
            {
                using var noise = new Mat(up.Size(), MatType.CV_32FC1);
                Cv2.SetTheRNG((ulong)rng.Next());
                Cv2.Randn(noise, new Scalar(0), new Scalar(grain));
                Cv2.GaussianBlur(noise, noise, new Size(0, 0), 0.7);
                using var noise3 = new Mat();
                Cv2.Merge([noise, noise, noise], noise3);
                Cv2.Add(up, noise3, up);
            }

            var hp = (byte*)holeStrip.Data;
            var hs = holeStrip.Step();
            var upPtr = (float*)up.Data;
            var us = up.Step() / 4;
            using var target = new Mat(view, new Rect(0, y0, w, rows));
            var vp = (byte*)target.Data;
            var vs = target.Step();
            Parallel.For(0, rows, new ParallelOptions { MaxDegreeOfParallelism = WorkerThreads.Count }, y =>
            {
                for (var x = 0; x < w; x++)
                {
                    if (hp[y * hs + x] == 0)
                    {
                        continue;
                    }

                    var src = upPtr + y * us + x * 3;
                    if (sixteen)
                    {
                        var d = (ushort*)(vp + y * vs) + x * 3;
                        d[0] = (ushort)Math.Clamp(src[0] * 65535f + 0.5f, 0f, 65535f);
                        d[1] = (ushort)Math.Clamp(src[1] * 65535f + 0.5f, 0f, 65535f);
                        d[2] = (ushort)Math.Clamp(src[2] * 65535f + 0.5f, 0f, 65535f);
                    }
                    else
                    {
                        var d = vp + y * vs + x * 3;
                        d[0] = (byte)Math.Clamp(src[0] * 255f + 0.5f, 0f, 255f);
                        d[1] = (byte)Math.Clamp(src[1] * 255f + 0.5f, 0f, 255f);
                        d[2] = (byte)Math.Clamp(src[2] * 255f + 0.5f, 0f, 255f);
                    }
                }
            });
        }
    }

    /// <summary>
    /// Mehrstufiges Füllen: gewichtete Werte und Gewichte in einer Pyramide verkleinern, dann grob nach fein auffüllen — wo Daten
    /// liegen, gelten sie (weich nach Gewicht), sonst die vergrößerte gröbere Ebene. Ergebnis CV_32FC3 (0…1).
    /// </summary>
    internal static unsafe Mat PushPull(Mat value, Mat weight, bool wrap)
    {
        var values = new List<Mat> { value.Clone() };
        var weights = new List<Mat> { weight.Clone() };
        try
        {
            var size = values[0].Size();
            while (size.Width > 4 && size.Height > 4)
            {
                var v = new Mat();
                var ww = new Mat();
                var next = new Size((size.Width + 1) / 2, (size.Height + 1) / 2);
                size = next;
                Cv2.Resize(values[^1], v, next, 0, 0, InterpolationFlags.Area);
                Cv2.Resize(weights[^1], ww, next, 0, 0, InterpolationFlags.Area);
                values.Add(v);
                weights.Add(ww);
            }

            Mat? filled = null;
            for (var k = values.Count - 1; k >= 0; k--)
            {
                var v = values[k];
                var ww = weights[k];
                var f = new Mat(v.Size(), MatType.CV_32FC3);
                Mat? up = null;
                if (filled is not null)
                {
                    up = new Mat();
                    if (wrap)
                    {
                        // 360°: über den Rand hinweg glätten, damit links und rechts gleich gefüllt werden
                        const int pad = 2;
                        using var padded = new Mat();
                        Cv2.CopyMakeBorder(filled, padded, 0, 0, pad, pad, BorderTypes.Wrap);
                        var ratio = v.Width / (double)Math.Max(1, filled.Width);
                        var off = (int)Math.Round(pad * ratio);
                        using var big = new Mat();
                        Cv2.Resize(padded, big, new Size(Math.Max(v.Width + 2 * off, (int)Math.Round((filled.Width + 2 * pad) * ratio)), v.Height), 0, 0, InterpolationFlags.Linear);
                        using var mid = new Mat(big, new Rect(Math.Min(off, big.Width - v.Width), 0, v.Width, v.Height));
                        mid.CopyTo(up);
                    }
                    else
                    {
                        Cv2.Resize(filled, up, v.Size(), 0, 0, InterpolationFlags.Linear);
                    }
                }

                var vp = (float*)v.Data;
                var wp = (float*)ww.Data;
                var fp = (float*)f.Data;
                var upp = up is null ? null : (float*)up.Data;
                long n = (long)v.Rows * v.Cols;
                for (long i = 0; i < n; i++)
                {
                    var wv = wp[i];
                    var alpha = Math.Clamp(wv * 4f, 0f, 1f); // ein Viertel gedeckt = volles Vertrauen in die eigene Ebene
                    for (var c = 0; c < 3; c++)
                    {
                        var own = wv > 1e-6f ? vp[i * 3 + c] / wv : 0f;
                        fp[i * 3 + c] = upp is null ? (wv > 1e-6f ? own : 0.5f) : alpha * own + (1 - alpha) * upp[i * 3 + c];
                    }
                }

                up?.Dispose();
                filled?.Dispose();
                filled = f;
            }

            return filled!;
        }
        finally
        {
            values.ForEach(m => m.Dispose());
            weights.ForEach(m => m.Dispose());
        }
    }

    /// <summary>
    /// Streuung des Hochpasses (Graukorn) der gedeckten Pixel in voller Auflösung, gemessen in einem Ausschnitt (≤ 2 048 px) um die
    /// Lücken; höchstens 2 % des Wertebereichs.
    /// </summary>
    private static double GrainSigma(Mat view, Mat holes)
    {
        var box = Cv2.BoundingRect(holes);
        int cw = Math.Min(view.Width, 2048), ch = Math.Min(view.Height, 2048);
        var cx = Math.Clamp(box.X + box.Width / 2 - cw / 2, 0, view.Width - cw);
        var cy = Math.Clamp(box.Y + box.Height / 2 - ch / 2, 0, view.Height - ch);
        var crop = new Rect(cx, cy, cw, ch);
        using var part = new Mat(view, crop);
        using var hole = new Mat(holes, crop);
        using var gray = new Mat();
        Cv2.CvtColor(part, gray, ColorConversionCodes.BGR2GRAY);
        using var g = new Mat();
        gray.ConvertTo(g, MatType.CV_32F, 1 / Depth.Max(view));
        using var blur = new Mat();
        Cv2.GaussianBlur(g, blur, new Size(0, 0), 1.5);
        using var hp = new Mat();
        Cv2.Subtract(g, blur, hp);
        using var valid = new Mat();
        Cv2.Threshold(hole, valid, 0, 255, ThresholdTypes.BinaryInv);
        using var eroded = new Mat();
        Cv2.Erode(valid, eroded, null, null, 3);
        if (Cv2.CountNonZero(eroded) < 100)
        {
            return 0;
        }

        Cv2.MeanStdDev(hp, out _, out var sd, eroded);
        return Math.Min(0.02, sd.Val0 * 0.8);
    }

    // ------------------------------------------------------------------ Pole

    private readonly record struct Cap(int Rows, double HalfFov);

    /// <summary>Lückenzeilen am Pol (−1 Zenit oben, +1 Nadir unten) und der nötige Blickwinkel, null ohne Lücke am Pol.</summary>
    private static unsafe Cap? PoleCap(Mat holes, int pole)
    {
        int w = holes.Width, h = holes.Height;
        var p = (byte*)holes.Data;
        var s = holes.Step();
        var rows = 0;
        for (var x = 0; x < w; x++)
        {
            var y = pole < 0 ? 0 : h - 1;
            var depth = 0;
            while (depth < h / 2 && p[y * s + x] != 0)
            {
                depth++;
                y -= pole;
            }

            rows = Math.Max(rows, depth);
        }

        if (rows == 0)
        {
            return null;
        }

        // Blickwinkel: Lücke plus 25 % Umgebung, höchstens 80° (gnomonisch wird es darüber zu groß)
        var theta = Math.Min(80.0, rows / (double)h * 180 * 1.25 + 2) * Math.PI / 180;
        return new Cap(Math.Min(h / 2, (int)Math.Ceiling(rows * 1.25) + 2), theta);
    }

    /// <summary>Basis der Pol-Ansicht: rechts, unten (in der Ansicht), Blickrichtung.</summary>
    private static ((double, double, double) R, (double, double, double) D, (double, double, double) F) Basis(int pole)
        => pole > 0 ? ((1, 0, 0), (0, 0, 1), (0, 1, 0)) : ((1, 0, 0), (0, 0, -1), (0, -1, 0));

    /// <summary>Equirektangular → Pol-Ansicht (n × n, gnomonisch, halber Bildwinkel <paramref name="halfFov"/>).</summary>
    private static unsafe Mat ToView(Mat equirect, int pole, double halfFov, int n, InterpolationFlags interpolation)
    {
        int w = equirect.Width, h = equirect.Height;
        var (r, d, fwd) = Basis(pole);
        var focal = n / 2.0 / Math.Tan(halfFov);
        using var mapX = new Mat(n, n, MatType.CV_32FC1);
        using var mapY = new Mat(n, n, MatType.CV_32FC1);
        var px = (float*)mapX.Data;
        var py = (float*)mapY.Data;
        Parallel.For(0, n, new ParallelOptions { MaxDegreeOfParallelism = WorkerThreads.Count }, v =>
        {
            for (var u = 0; u < n; u++)
            {
                double a = (u + 0.5 - n / 2.0) / focal, b = (v + 0.5 - n / 2.0) / focal;
                double dx = a * r.Item1 + b * d.Item1 + fwd.Item1, dy = a * r.Item2 + b * d.Item2 + fwd.Item2, dz = a * r.Item3 + b * d.Item3 + fwd.Item3;
                var len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                var lat = Math.Asin(Math.Clamp(dy / len, -1, 1));
                var lon = Math.Atan2(dx, dz);
                px[(long)v * n + u] = (float)((lon + Math.PI) / (2 * Math.PI) * w - 0.5);
                py[(long)v * n + u] = (float)((lat + Math.PI / 2) / Math.PI * h - 0.5);
            }
        });
        var view = new Mat();
        Cv2.Remap(equirect, view, mapX, mapY, interpolation, BorderTypes.Wrap);
        return view;
    }

    /// <summary>
    /// Pol-Ansicht → equirektangular, nur in die Lücken der <paramref name="rows"/> Polzeilen (in Streifen). <paramref name="feather"/>
    /// &gt; 0: weicher Übergang über so viele Pixel ab dem Lückenrand (Distanz in der Lücke).
    /// </summary>
    private static unsafe void FromView(Mat equirect, Mat holes, Mat view, int pole, double halfFov, int rows, int feather)
    {
        int w = equirect.Width, h = equirect.Height, n = view.Width;
        var (r, d, fwd) = Basis(pole);
        var focal = n / 2.0 / Math.Tan(halfFov);
        var y0All = pole < 0 ? 0 : h - rows;
        const int strip = 256;
        var sixteen = Depth.Is16(equirect);
        using var bandHoles = feather > 0 ? new Mat(holes, new Rect(0, y0All, w, rows)) : null;
        using var dist = bandHoles is not null ? Distance(bandHoles) : null;
        for (var s0 = y0All; s0 < y0All + rows; s0 += strip)
        {
            var count = Math.Min(strip, y0All + rows - s0);
            using var mapX = new Mat(count, w, MatType.CV_32FC1);
            using var mapY = new Mat(count, w, MatType.CV_32FC1);
            var px = (float*)mapX.Data;
            var py = (float*)mapY.Data;
            Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = WorkerThreads.Count }, yy =>
            {
                var lat = (s0 + yy + 0.5) / h * Math.PI - Math.PI / 2;
                for (var x = 0; x < w; x++)
                {
                    var lon = (x + 0.5) / w * 2 * Math.PI - Math.PI;
                    double dx = Math.Cos(lat) * Math.Sin(lon), dy = Math.Sin(lat), dz = Math.Cos(lat) * Math.Cos(lon);
                    var zf = dx * fwd.Item1 + dy * fwd.Item2 + dz * fwd.Item3;
                    var o = (long)yy * w + x;
                    if (zf <= 1e-6)
                    {
                        px[o] = -1;
                        py[o] = -1;
                        continue;
                    }

                    var a = (dx * r.Item1 + dy * r.Item2 + dz * r.Item3) / zf;
                    var b = (dx * d.Item1 + dy * d.Item2 + dz * d.Item3) / zf;
                    px[o] = (float)(a * focal + n / 2.0 - 0.5);
                    py[o] = (float)(b * focal + n / 2.0 - 0.5);
                }
            });
            using var band = new Mat();
            Cv2.Remap(view, band, mapX, mapY, InterpolationFlags.Linear, BorderTypes.Replicate);
            using var target = new Mat(equirect, new Rect(0, s0, w, count));
            using var mask = new Mat(holes, new Rect(0, s0, w, count));
            if (dist is null)
            {
                band.CopyTo(target, mask);
                continue;
            }

            using var dv = new Mat(dist, new Rect(0, s0 - y0All, w, count));
            Blend(target, band, mask, dv, feather, sixteen);
        }
    }

    /// <summary>Abstand jedes Lückenpixels zum nächsten gedeckten (CV_32F).</summary>
    private static Mat Distance(Mat holes)
    {
        var dist = new Mat();
        Cv2.DistanceTransform(holes, dist, DistanceTypes.L2, DistanceTransformMasks.Mask3);
        return dist;
    }

    /// <summary>Weich einsetzen: in der Lücke Anteil = smoothstep(Abstand / <paramref name="feather"/>).</summary>
    private static unsafe void Blend(Mat target, Mat source, Mat mask, Mat dist, int feather, bool sixteen)
    {
        int w = target.Width, h = target.Height;
        var tp = (byte*)target.Data;
        var sp = (byte*)source.Data;
        var mp = (byte*)mask.Data;
        var dp = (byte*)dist.Data;
        long ts = target.Step(), ss = source.Step(), ms = mask.Step(), ds = dist.Step();
        Parallel.For(0, h, new ParallelOptions { MaxDegreeOfParallelism = WorkerThreads.Count }, y =>
        {
            var drow = (float*)(dp + y * ds);
            for (var x = 0; x < w; x++)
            {
                if (mp[y * ms + x] == 0)
                {
                    continue;
                }

                var t = Math.Clamp(drow[x] / Math.Max(1f, feather), 0f, 1f);
                var a = t * t * (3 - 2 * t);
                if (a <= 0)
                {
                    continue;
                }

                for (var c = 0; c < 3; c++)
                {
                    if (sixteen)
                    {
                        var d = (ushort*)(tp + y * ts) + x * 3 + c;
                        var s = ((ushort*)(sp + y * ss))[x * 3 + c];
                        *d = (ushort)Math.Clamp(*d * (1 - a) + s * a + 0.5f, 0f, 65535f);
                    }
                    else
                    {
                        var d = tp + y * ts + x * 3 + c;
                        var s = sp[y * ss + x * 3 + c];
                        *d = (byte)Math.Clamp(*d * (1 - a) + s * a + 0.5f, 0f, 255f);
                    }
                }
            }
        });
    }

    /// <summary>Lücken außerhalb der Polkappen.</summary>
    private static Mat Remaining(Mat holes, out bool any)
    {
        var rest = holes.Clone();
        foreach (var pole in new[] { -1, 1 })
        {
            if (PoleCap(holes, pole) is not { } cap)
            {
                continue;
            }

            var y0 = pole < 0 ? 0 : holes.Height - cap.Rows;
            using var band = new Mat(rest, new Rect(0, y0, rest.Width, cap.Rows));
            band.SetTo(Scalar.All(0));
        }

        any = Cv2.CountNonZero(rest) > 0;
        return rest;
    }

    // ------------------------------------------------------------------ Ausschnitte für LaMa

    /// <summary>
    /// Verkleinerte Ausschnitte der Lücken in <paramref name="dir"/> (PNG, 8 bit): beim 2 : 1-Bild die Pol-Ansichten, sonst sich
    /// überlappende Kacheln über den Lücken (höchstens <see cref="MaxEdgePatches"/>).
    /// </summary>
    public static List<GapPatch> Export(Mat image, Mat holes, bool equirect, string dir)
    {
        var patches = new List<GapPatch>();
        if (Cv2.CountNonZero(holes) == 0)
        {
            return patches;
        }

        Directory.CreateDirectory(dir);
        var id = 0;
        if (equirect)
        {
            foreach (var pole in new[] { -1, 1 })
            {
                if (PoleCap(holes, pole) is not { } cap)
                {
                    continue;
                }

                using var view = ToView(image, pole, cap.HalfFov, PatchView, InterpolationFlags.Linear);
                using var mask = ToView(holes, pole, cap.HalfFov, PatchView, InterpolationFlags.Nearest);
                Cv2.Threshold(mask, mask, 0, 255, ThresholdTypes.Binary);
                patches.Add(Write(view, mask, dir, id++, pole < 0 ? "pole-top" : "pole-bottom", new Rect(0, pole < 0 ? 0 : image.Height - cap.Rows, image.Width, cap.Rows), pole, cap.HalfFov));
            }

            return patches;
        }

        var box = Cv2.BoundingRect(holes);
        var side = (int)Math.Clamp(Math.Max(Math.Min(box.Width, box.Height) * 2.0, Math.Sqrt(box.Width * (double)box.Height / MaxEdgePatches) * 1.5), 256, 8192);
        var tiles = Tiles(holes, box, side);
        while (tiles.Count > MaxEdgePatches)
        {
            // alle Lücken abdecken (sonst füllte LaMa nur einen Teil des Rands): Kacheln größer statt abschneiden
            side = (int)Math.Ceiling(side * 1.25);
            tiles = Tiles(holes, box, side);
        }

        foreach (var tile in tiles)
        {
            using var hm = new Mat(holes, tile);
            var f = Math.Min(1.0, PatchView / (double)Math.Max(tile.Width, tile.Height));
            var size = new Size(Math.Max(8, (int)Math.Round(tile.Width * f)), Math.Max(8, (int)Math.Round(tile.Height * f)));
            using var tv = new Mat(image, tile);
            using var small = new Mat();
            Cv2.Resize(tv, small, size, 0, 0, InterpolationFlags.Area);
            using var smallMask = new Mat();
            Cv2.Resize(hm, smallMask, size, 0, 0, InterpolationFlags.Area);
            Cv2.Threshold(smallMask, smallMask, 0, 255, ThresholdTypes.Binary);
            patches.Add(Write(small, smallMask, dir, id++, "edge", tile, 0, 0));
        }

        return patches;
    }

    /// <summary>Sich zur Hälfte überlappende Kacheln der Kante <paramref name="side"/> über <paramref name="box"/>, nur die mit Lücke.</summary>
    private static List<Rect> Tiles(Mat holes, Rect box, int side)
    {
        var tiles = new List<Rect>();
        var stepPx = Math.Max(1, side / 2);
        for (var y = Math.Max(0, box.Y - side / 4); y < box.Bottom; y += stepPx)
        {
            for (var x = Math.Max(0, box.X - side / 4); x < box.Right; x += stepPx)
            {
                var tile = new Rect(x, y, side, side) & new Rect(0, 0, holes.Width, holes.Height);
                if (tile.Width < 16 || tile.Height < 16)
                {
                    continue;
                }

                using var hm = new Mat(holes, tile);
                if (Cv2.CountNonZero(hm) > 0)
                {
                    tiles.Add(tile);
                }
            }
        }

        return tiles;
    }

    private static GapPatch Write(Mat image, Mat mask, string dir, int id, string kind, Rect tile, int pole, double halfFov)
    {
        using var eight = Depth.To8(image);
        var imagePath = Path.Combine(dir, $"fill-{id:00}.png");
        var maskPath = Path.Combine(dir, $"fill-{id:00}-mask.png");
        var outputPath = Path.Combine(dir, $"fill-{id:00}-out.png");
        Save(eight, imagePath);
        Save(mask, maskPath);
        return new GapPatch(new FillPatch { Id = id, ImagePath = imagePath, MaskPath = maskPath, OutputPath = outputPath, Width = image.Width, Height = image.Height, Kind = kind },
            tile, pole, halfFov, image.Width);
    }

    private static void Save(Mat image, string path)
    {
        if (!Cv2.ImEncode(".png", image, out var png))
        {
            throw new WorkerException(WorkerErrorCode.WriteFailed, "Ausschnitt nicht schreibbar.");
        }

        File.WriteAllBytes(path, png);
    }

    /// <summary>
    /// Gefüllte Ausschnitte weich einsetzen (nur in die Lücken; vom Lückenrand her über einige Pixel überblendet, Kacheln mit
    /// Kosinus-Fenster gemittelt). Fehlende oder unlesbare Ausgaben werden übergangen — dort bleibt die eigene Füllung.
    /// </summary>
    public static int Import(Mat image, Mat holes, IReadOnlyList<GapPatch> patches, IReadOnlySet<int> done)
    {
        var used = 0;
        var feather = Math.Max(8, Math.Min(image.Width, image.Height) / 200); // weich vom Lückenrand her (0,5 % der kurzen Seite)
        var edge = new List<(GapPatch Patch, Mat Filled)>();
        try
        {
            foreach (var patch in patches)
            {
                if (!done.Contains(patch.Spec.Id) || !File.Exists(patch.Spec.OutputPath))
                {
                    continue;
                }

                var loaded = Cv2.ImDecode(File.ReadAllBytes(patch.Spec.OutputPath), ImreadModes.Color);
                if (loaded.Empty() || loaded.Width != patch.Spec.Width || loaded.Height != patch.Spec.Height)
                {
                    loaded.Dispose();
                    continue;
                }

                if (Depth.Is16(image))
                {
                    loaded = Depth.To16(loaded);
                }

                used++;
                if (patch.Pole != 0)
                {
                    FromView(image, holes, loaded, patch.Pole, patch.HalfFov, patch.Tile.Height, feather);
                    loaded.Dispose();
                    continue;
                }

                edge.Add((patch, loaded));
            }

            if (edge.Count > 0)
            {
                ImportTiles(image, holes, edge, feather);
            }
        }
        finally
        {
            edge.ForEach(e => e.Filled.Dispose());
        }

        return used;
    }

    /// <summary>
    /// Kacheln mit Kosinus-Fenster überlagern (Summe der Gewichte normiert), dann weich in die Lücken — je Kachel-Fläche gerechnet (die
    /// Nachbarn, die sie überlappen, zählen mit), damit nie eine Gleitkomma-Kopie über die ganze Breite entsteht. Jeder Pixel wird nur
    /// einmal eingesetzt (von der ersten Kachel, die ihn deckt), der Abstand zum Lückenrand über den Kachelrand hinaus gemessen — bis
    /// 0.5.58 überblendete jede überlappende Kachel denselben Randpixel erneut (Anteil 1 − (1 − a)^k), Stufen entlang des Lückenrands.
    /// </summary>
    private static unsafe void ImportTiles(Mat image, Mat holes, List<(GapPatch Patch, Mat Filled)> tiles, int feather)
    {
        var scale = Depth.Max(image);
        var bounds = new Rect(0, 0, image.Width, image.Height);
        for (var index = 0; index < tiles.Count; index++)
        {
            var region = tiles[index].Patch.Tile;
            using var acc = new Mat(region.Height, region.Width, MatType.CV_32FC3, Scalar.All(0));
            using var wsum = new Mat(region.Height, region.Width, MatType.CV_32FC1, Scalar.All(0));
            foreach (var (other, filled) in tiles)
            {
                var t = other.Tile;
                var overlap = t & region;
                if (overlap.Width <= 0 || overlap.Height <= 0)
                {
                    continue;
                }

                // nur den überlappenden Teil der Nachbar-Kachel vergrößern (Remap aus dem kleinen Ausschnitt)
                using var mapX = new Mat(overlap.Height, overlap.Width, MatType.CV_32FC1);
                using var mapY = new Mat(overlap.Height, overlap.Width, MatType.CV_32FC1);
                using var window = new Mat(overlap.Height, overlap.Width, MatType.CV_32FC1);
                var px = (float*)mapX.Data;
                var py = (float*)mapY.Data;
                var wp = (float*)window.Data;
                double fx = filled.Width / (double)t.Width, fy = filled.Height / (double)t.Height;
                for (var y = 0; y < overlap.Height; y++)
                {
                    var ty = overlap.Y + y - t.Y;
                    var wy = 0.5 - 0.5 * Math.Cos(2 * Math.PI * (ty + 0.5) / t.Height);
                    for (var x = 0; x < overlap.Width; x++)
                    {
                        var tx = overlap.X + x - t.X;
                        var o = (long)y * overlap.Width + x;
                        px[o] = (float)((tx + 0.5) * fx - 0.5);
                        py[o] = (float)((ty + 0.5) * fy - 0.5);
                        var wx = 0.5 - 0.5 * Math.Cos(2 * Math.PI * (tx + 0.5) / t.Width);
                        wp[o] = (float)Math.Max(1e-3, wx * wy);
                    }
                }

                using var up = new Mat();
                Cv2.Remap(filled, up, mapX, mapY, InterpolationFlags.Cubic, BorderTypes.Replicate);
                using var upF = new Mat();
                up.ConvertTo(upF, MatType.CV_32FC3, 1 / scale);
                using var w3 = new Mat();
                Cv2.Merge([window, window, window], w3);
                using var weighted = new Mat();
                Cv2.Multiply(upF, w3, weighted);
                var local = new Rect(overlap.X - region.X, overlap.Y - region.Y, overlap.Width, overlap.Height);
                using var accView = new Mat(acc, local);
                using var wView = new Mat(wsum, local);
                Cv2.Add(accView, weighted, accView);
                Cv2.Add(wView, window, wView);
            }

            using var w3sum = new Mat();
            Cv2.Merge([wsum, wsum, wsum], w3sum);
            using var mean = new Mat();
            Cv2.Divide(acc, w3sum, mean);
            using var result = new Mat();
            mean.ConvertTo(result, image.Type(), scale);
            using var target = new Mat(image, region);
            using var mask = new Mat(holes, region).Clone();
            for (var earlier = 0; earlier < index; earlier++)
            {
                var done = tiles[earlier].Patch.Tile & region;
                if (done.Width > 0 && done.Height > 0)
                {
                    using var skip = new Mat(mask, new Rect(done.X - region.X, done.Y - region.Y, done.Width, done.Height));
                    skip.SetTo(Scalar.All(0));
                }
            }

            if (Cv2.CountNonZero(mask) == 0)
            {
                continue;
            }

            var wide = new Rect(region.X - feather - 1, region.Y - feather - 1, region.Width + 2 * feather + 2, region.Height + 2 * feather + 2) & bounds;
            using var wideMask = new Mat(holes, wide);
            using var wideDist = Distance(wideMask);
            using var dist = new Mat(wideDist, new Rect(region.X - wide.X, region.Y - wide.Y, region.Width, region.Height));
            Blend(target, result, mask, dist, feather, Depth.Is16(image));
        }
    }
}
