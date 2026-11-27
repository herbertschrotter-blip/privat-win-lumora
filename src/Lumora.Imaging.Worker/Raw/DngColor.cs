using Lumora.Imaging.Protocol.Raw;

namespace Lumora.Imaging.Worker.Raw;

/// <summary>3 × 3-Matrix (zeilenweise) für die Farbrechnung der DNG-Entwicklung.</summary>
internal readonly record struct Mat3(double A00, double A01, double A02, double A10, double A11, double A12, double A20, double A21, double A22)
{
    public static Mat3 Identity => new(1, 0, 0, 0, 1, 0, 0, 0, 1);

    public static Mat3 From(double[] m) => new(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8]);

    public static Mat3 Diag(double a, double b, double c) => new(a, 0, 0, 0, b, 0, 0, 0, c);

    public double[] ToArray() => [A00, A01, A02, A10, A11, A12, A20, A21, A22];

    public static Mat3 operator *(Mat3 a, Mat3 b) => new(
        a.A00 * b.A00 + a.A01 * b.A10 + a.A02 * b.A20, a.A00 * b.A01 + a.A01 * b.A11 + a.A02 * b.A21, a.A00 * b.A02 + a.A01 * b.A12 + a.A02 * b.A22,
        a.A10 * b.A00 + a.A11 * b.A10 + a.A12 * b.A20, a.A10 * b.A01 + a.A11 * b.A11 + a.A12 * b.A21, a.A10 * b.A02 + a.A11 * b.A12 + a.A12 * b.A22,
        a.A20 * b.A00 + a.A21 * b.A10 + a.A22 * b.A20, a.A20 * b.A01 + a.A21 * b.A11 + a.A22 * b.A21, a.A20 * b.A02 + a.A21 * b.A12 + a.A22 * b.A22);

    public static Mat3 operator *(Mat3 a, double s) => new(a.A00 * s, a.A01 * s, a.A02 * s, a.A10 * s, a.A11 * s, a.A12 * s, a.A20 * s, a.A21 * s, a.A22 * s);

    public static Mat3 operator +(Mat3 a, Mat3 b) => new(a.A00 + b.A00, a.A01 + b.A01, a.A02 + b.A02, a.A10 + b.A10, a.A11 + b.A11, a.A12 + b.A12, a.A20 + b.A20, a.A21 + b.A21, a.A22 + b.A22);

    public (double X, double Y, double Z) Apply(double x, double y, double z)
        => (A00 * x + A01 * y + A02 * z, A10 * x + A11 * y + A12 * z, A20 * x + A21 * y + A22 * z);

    public double Max => Math.Max(Math.Max(Math.Max(A00, A01), Math.Max(A02, A10)), Math.Max(Math.Max(A11, A12), Math.Max(Math.Max(A20, A21), A22)));

    public Mat3 Inverse()
    {
        var det = A00 * (A11 * A22 - A12 * A21) - A01 * (A10 * A22 - A12 * A20) + A02 * (A10 * A21 - A11 * A20);
        if (Math.Abs(det) < 1e-12)
        {
            throw new InvalidOperationException("Farbmatrix nicht umkehrbar.");
        }

        var d = 1 / det;
        return new Mat3(
            (A11 * A22 - A12 * A21) * d, (A02 * A21 - A01 * A22) * d, (A01 * A12 - A02 * A11) * d,
            (A12 * A20 - A10 * A22) * d, (A00 * A22 - A02 * A20) * d, (A02 * A10 - A00 * A12) * d,
            (A10 * A21 - A11 * A20) * d, (A01 * A20 - A00 * A21) * d, (A00 * A11 - A01 * A10) * d);
    }
}

/// <summary>
/// Farbrechnung nach der DNG-Spezifikation (Kap. 6, „Mapping Camera Color Space to CIE XYZ Space“; wie das Adobe-DNG-SDK): Weißpunkt
/// aus dem Kamera-Neutral (iterativ), Farbtemperatur nach Robertson, ColorMatrix bzw. ForwardMatrix zwischen den beiden Lichtarten
/// nach Kehrwert der Temperatur gemischt, Bradford-Anpassung an D50, dann ProPhoto-RGB (linear, D50) als Arbeitsraum für das
/// Kameraprofil und sRGB (linear, D65) für die Ausgabe. Ergebnis: eine Matrix „weißabgeglichene Kamerawerte → ProPhoto“, so dass das
/// Kamera-Neutral genau Weiß ergibt.
/// </summary>
internal static class DngColor
{
    /// <summary>D50 als xy (PCS-Weiß).</summary>
    public static readonly (double X, double Y) D50 = (0.3457, 0.3585);

    /// <summary>ProPhoto (ROMM) linear → XYZ D50.</summary>
    public static readonly Mat3 ProPhotoToXyz = new(0.7976749, 0.1351917, 0.0313534, 0.2880402, 0.7118741, 0.0000857, 0.0, 0.0, 0.8252100);

    /// <summary>XYZ D50 → sRGB linear (mit Bradford D50 → D65).</summary>
    public static readonly Mat3 XyzD50ToSrgb = new(3.1338561, -1.6168667, -0.4906146, -0.9787684, 1.9161415, 0.0334540, 0.0719453, -0.2289914, 1.4052427);

    public static readonly Mat3 XyzToProPhoto = ProPhotoToXyz.Inverse();

    public static readonly Mat3 ProPhotoToSrgb = XyzD50ToSrgb * ProPhotoToXyz;

    private static readonly Mat3 Bradford = new(0.8951, 0.2664, -0.1614, -0.7502, 1.7135, 0.0367, 0.0389, -0.0685, 1.0296);

    private static readonly Mat3 BradfordInverse = Bradford.Inverse();

    /// <summary>Ergebnis: Matrix für weißabgeglichene Kamerawerte (Neutral → 1, 1, 1) nach ProPhoto linear, Gewicht der Lichtart 1, Weißpunkt.</summary>
    public sealed record Conversion(Mat3 CameraToProPhoto, double Weight1, (double X, double Y) White, double Temperature);

    /// <summary>
    /// Matrix für ein gegebenes Kamera-Neutral (gemeinsamer Weißabgleich der Serie). <paramref name="neutral"/> sind die Rohwerte eines
    /// neutralen Objekts (R, G, B); die Entwicklung multipliziert die Rohwerte vorher mit 1/neutral.
    /// </summary>
    public static Conversion ForNeutral(DngHeader h, double[] neutral)
    {
        ArgumentNullException.ThrowIfNull(h);
        var white = NeutralToXy(h, neutral);
        var (xyzToCamera, weight) = XyzToCamera(h, white);
        var temperature = Temperature(white);
        Mat3 cameraToPcs;
        var forward = Interpolate(h.ForwardMatrix1, h.ForwardMatrix2, weight);
        if (forward is { } fm)
        {
            // CameraToPCS = FM · D · Inverse(AB · CC); D = Inverse(diag(Inverse(AB · CC) · Neutral)) (DNG 1.6, Kap. 6)
            var abcc = AnalogAndCalibration(h, weight);
            var inv = abcc.Inverse();
            var (rn, gn, bn) = inv.Apply(neutral[0], neutral[1], neutral[2]);
            var d = Mat3.Diag(1 / Math.Max(1e-9, rn), 1 / Math.Max(1e-9, gn), 1 / Math.Max(1e-9, bn));
            cameraToPcs = fm * d * inv;
        }
        else
        {
            // ohne ForwardMatrix: PCS → Kamera = XYZtoCamera · Bradford(D50 → Weiß), so skaliert, dass D50 auf höchstens 1 abbildet
            var pcsToCamera = xyzToCamera * MapWhite(D50, white);
            var (cx, cy, cz) = pcsToCamera.Apply(XyToXyz(D50).X, XyToXyz(D50).Y, XyToXyz(D50).Z);
            var scale = Math.Max(cx, Math.Max(cy, cz));
            pcsToCamera = pcsToCamera * (1 / Math.Max(1e-9, scale));
            cameraToPcs = pcsToCamera.Inverse();
        }

        // weißabgeglichene Werte (Rohwert / Neutral) → Rohwert = diag(neutral) · wb
        var toProPhoto = XyzToProPhoto * cameraToPcs * Mat3.Diag(neutral[0], neutral[1], neutral[2]);
        // genau Weiß: Neutral (1, 1, 1) → (k, k, k), auf k = 1 normiert (die Belichtung macht der Rest der Kette)
        var (wr, wg, wb) = toProPhoto.Apply(1, 1, 1);
        var norm = (wr + wg + wb) / 3;
        toProPhoto = Mat3.Diag(norm / wr, norm / wg, norm / wb) * toProPhoto * (1 / norm);
        return new Conversion(toProPhoto, weight, white, temperature);
    }

    /// <summary>Kamera-Neutral aus dem Weißpunkt xy (AsShotWhiteXY), wenn die Datei kein Neutral nennt.</summary>
    public static double[] NeutralFromXy(DngHeader h, (double X, double Y) white)
    {
        var (m, _) = XyzToCamera(h, white);
        var xyz = XyToXyz(white);
        var (r, g, b) = m.Apply(xyz.X, xyz.Y, xyz.Z);
        var max = Math.Max(r, Math.Max(g, b));
        return [r / max, g / max, b / max];
    }

    /// <summary>Gewicht der Lichtart 1 (0…1) — auch für das Mischen der Kameraprofil-Tabellen.</summary>
    public static double Weight(DngHeader h, (double X, double Y) white) => XyzToCamera(h, white).Weight;

    /// <summary>Weißpunkt zu einem Kamera-Neutral (iterativ wie das DNG-SDK).</summary>
    public static (double X, double Y) NeutralToXy(DngHeader h, double[] neutral)
    {
        var last = D50;
        for (var pass = 0; pass < 30; pass++)
        {
            var (m, _) = XyzToCamera(h, last);
            var (x, y, z) = m.Inverse().Apply(neutral[0], neutral[1], neutral[2]);
            var sum = x + y + z;
            if (sum <= 1e-9)
            {
                return D50;
            }

            var next = (x / sum, y / sum);
            if (Math.Abs(next.Item1 - last.X) + Math.Abs(next.Item2 - last.Y) < 1e-7)
            {
                return next;
            }

            // gedämpft, falls es schwingt (wie das SDK nach 29 Durchgängen)
            last = pass == 29 ? ((last.X + next.Item1) / 2, (last.Y + next.Item2) / 2) : next;
        }

        return last;
    }

    /// <summary>XYZ → Kamera für einen Weißpunkt: ColorMatrix (gemischt), Kalibrierung und Analog-Balance; dazu das Gewicht der Lichtart 1.</summary>
    private static (Mat3 Matrix, double Weight) XyzToCamera(DngHeader h, (double X, double Y) white)
    {
        var weight = WeightFor(h, Temperature(white));
        var cm = Interpolate(h.ColorMatrix1, h.ColorMatrix2, weight) ?? throw new InvalidOperationException("DNG ohne ColorMatrix.");
        return (AnalogAndCalibration(h, weight) * cm, weight);
    }

    private static Mat3 AnalogAndCalibration(DngHeader h, double weight)
    {
        var ab = h.AnalogBalance is { } a ? Mat3.Diag(a[0], a[1], a[2]) : Mat3.Identity;
        var cc = Interpolate(h.CameraCalibration1, h.CameraCalibration2, weight) ?? Mat3.Identity;
        return ab * cc;
    }

    private static Mat3? Interpolate(double[]? m1, double[]? m2, double weight1)
    {
        if (m1 is null && m2 is null)
        {
            return null;
        }

        if (m1 is null || m2 is null)
        {
            return Mat3.From((m1 ?? m2)!);
        }

        return Mat3.From(m1) * weight1 + Mat3.From(m2) * (1 - weight1);
    }

    /// <summary>Gewicht der Lichtart 1 nach Kehrwert der Farbtemperatur (wie das SDK); eine Lichtart allein = 1.</summary>
    private static double WeightFor(DngHeader h, double temperature)
    {
        if (h.ColorMatrix2 is null)
        {
            return 1;
        }

        var t1 = IlluminantTemperature(h.Illuminant1);
        var t2 = IlluminantTemperature(h.Illuminant2);
        if (t1 <= 0 || t2 <= 0 || Math.Abs(t1 - t2) < 1)
        {
            return 1;
        }

        if (t1 > t2)
        {
            return 1 - WeightBetween(temperature, t2, t1);
        }

        return WeightBetween(temperature, t1, t2);
    }

    /// <summary>1 bei ≤ <paramref name="low"/>, 0 bei ≥ <paramref name="high"/>, dazwischen linear im Kehrwert.</summary>
    private static double WeightBetween(double temperature, double low, double high)
    {
        if (temperature <= low)
        {
            return 1;
        }

        if (temperature >= high)
        {
            return 0;
        }

        return (1 / temperature - 1 / high) / (1 / low - 1 / high);
    }

    /// <summary>Farbtemperatur der EXIF-Lichtart (Kelvin), 0 = unbekannt.</summary>
    public static double IlluminantTemperature(int illuminant) => illuminant switch
    {
        1 => 5500, // Tageslicht
        2 => 3500, // Leuchtstoff
        3 => 2850, // Glühlampe
        4 => 5500, // Blitz
        9 => 5500, // schönes Wetter
        10 => 6500, // bewölkt
        11 => 7500, // Schatten
        12 => 6430, // Tageslicht-Leuchtstoff
        13 => 5000,
        14 => 4150,
        15 => 3450,
        16 => 2940,
        17 => 2856, // Normlicht A
        18 => 4874, // B
        19 => 6774, // C
        20 => 5503, // D55
        21 => 6504, // D65
        22 => 7504, // D75
        23 => 5003, // D50
        24 => 3200, // ISO-Studio-Kunstlicht
        _ => 0,
    };

    public static (double X, double Y, double Z) XyToXyz((double X, double Y) xy)
    {
        var y = Math.Max(1e-6, xy.Y);
        return (xy.X / y, 1, (1 - xy.X - xy.Y) / y);
    }

    /// <summary>Bradford-Anpassung von Weiß <paramref name="from"/> nach Weiß <paramref name="to"/> (Verhältnisse begrenzt wie im SDK).</summary>
    public static Mat3 MapWhite((double X, double Y) from, (double X, double Y) to)
    {
        var a = XyToXyz(from);
        var b = XyToXyz(to);
        var (ar, ag, ab) = Bradford.Apply(a.X, a.Y, a.Z);
        var (br, bg, bb) = Bradford.Apply(b.X, b.Y, b.Z);
        static double Ratio(double x, double y) => Math.Clamp(y / Math.Max(1e-9, x), 0.1, 10);
        return BradfordInverse * Mat3.Diag(Ratio(ar, br), Ratio(ag, bg), Ratio(ab, bb)) * Bradford;
    }

    // Robertson-Tabelle (Mired, u, v, Steigung) wie im DNG-SDK
    private static readonly double[,] Robertson =
    {
        { 0, 0.18006, 0.26352, -0.24341 }, { 10, 0.18066, 0.26589, -0.25479 }, { 20, 0.18133, 0.26846, -0.26876 },
        { 30, 0.18208, 0.27119, -0.28539 }, { 40, 0.18293, 0.27407, -0.30470 }, { 50, 0.18388, 0.27709, -0.32675 },
        { 60, 0.18494, 0.28021, -0.35156 }, { 70, 0.18611, 0.28342, -0.37915 }, { 80, 0.18740, 0.28668, -0.40955 },
        { 90, 0.18880, 0.28997, -0.44278 }, { 100, 0.19032, 0.29326, -0.47888 }, { 125, 0.19462, 0.30141, -0.58204 },
        { 150, 0.19962, 0.30921, -0.70471 }, { 175, 0.20525, 0.31647, -0.84901 }, { 200, 0.21142, 0.32312, -1.0182 },
        { 225, 0.21807, 0.32909, -1.2168 }, { 250, 0.22511, 0.33439, -1.4512 }, { 275, 0.23247, 0.33904, -1.7298 },
        { 300, 0.24010, 0.34308, -2.0637 }, { 325, 0.24702, 0.34655, -2.4681 }, { 350, 0.25591, 0.34951, -2.9641 },
        { 375, 0.26400, 0.35200, -3.5814 }, { 400, 0.27218, 0.35407, -4.3633 }, { 425, 0.28039, 0.35577, -5.3762 },
        { 450, 0.28863, 0.35714, -6.7262 }, { 475, 0.29685, 0.35823, -8.5955 }, { 500, 0.30505, 0.35907, -11.324 },
        { 525, 0.31320, 0.35968, -15.628 }, { 550, 0.32129, 0.36011, -23.325 }, { 575, 0.32931, 0.36038, -40.770 },
        { 600, 0.33724, 0.36051, -116.45 },
    };

    /// <summary>Ähnlichste Farbtemperatur (Kelvin) eines Weißpunkts nach Robertson.</summary>
    public static double Temperature((double X, double Y) xy)
    {
        var den = 1.5 - xy.X + 6 * xy.Y;
        var u = 2 * xy.X / den;
        var v = 3 * xy.Y / den;
        double lastDt = 0;
        for (var i = 1; i <= 30; i++)
        {
            double du = 1, dv = Robertson[i, 3];
            var len = Math.Sqrt(1 + dv * dv);
            du /= len;
            dv /= len;
            var uu = u - Robertson[i, 1];
            var vv = v - Robertson[i, 2];
            var dt = -uu * dv + vv * du;
            if (dt <= 0 || i == 30)
            {
                if (dt > 0)
                {
                    dt = 0;
                }

                dt = -dt;
                var f = i == 1 ? 0 : dt / (lastDt + dt);
                var mired = Robertson[i - 1, 0] * f + Robertson[i, 0] * (1 - f);
                return mired <= 0 ? 50_000 : 1e6 / mired;
            }

            lastDt = dt;
        }

        return 6500;
    }

    // ------------------------------------------------------------------ Kameraprofil (HueSatMap / LookTable)

    /// <summary>Zwei Tabellen gleicher Maße nach Gewicht mischen (wie das SDK); sonst die vorhandene.</summary>
    public static DngHueSatMap? Blend(DngHueSatMap? m1, DngHueSatMap? m2, double weight1)
    {
        if (m1 is null || m2 is null || m1.HueDivisions != m2.HueDivisions || m1.SatDivisions != m2.SatDivisions || m1.ValDivisions != m2.ValDivisions)
        {
            return m1 ?? m2;
        }

        var data = new float[m1.Data.Length];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (float)(m1.Data[i] * weight1 + m2.Data[i] * (1 - weight1));
        }

        return m1 with { Data = data };
    }

    /// <summary>
    /// Tabelle auf einen ProPhoto-Wert (linear) anwenden, in place — DNG-SDK „RefBaselineHueSatMap“: HSV, Farbton-Verschiebung,
    /// Sättigungs- und Helligkeitsfaktor trilinear (Farbton zyklisch), Sättigung auf 1 begrenzt.
    /// </summary>
    public static void ApplyMap(DngHueSatMap map, ref float r, ref float g, ref float b)
    {
        // RGB → HSV (h in 0…6)
        var max = MathF.Max(r, MathF.Max(g, b));
        var min = MathF.Min(r, MathF.Min(g, b));
        var gap = max - min;
        float h, s;
        if (gap > 0 && max > 0)
        {
            if (max == r)
            {
                h = (g - b) / gap;
                if (h < 0)
                {
                    h += 6;
                }
            }
            else if (max == g)
            {
                h = 2 + (b - r) / gap;
            }
            else
            {
                h = 4 + (r - g) / gap;
            }

            s = gap / max;
        }
        else
        {
            h = 0;
            s = 0;
        }

        var v = max;
        int hueDiv = map.HueDivisions, satDiv = map.SatDivisions, valDiv = map.ValDivisions;
        var hScaled = h * (hueDiv / 6f);
        var sScaled = s * (satDiv - 1);
        var vEncoded = map.SrgbGammaEncoding ? SrgbEncode(MathF.Min(1, v)) : MathF.Min(1, v);
        var vScaled = vEncoded * (valDiv - 1);
        var h0 = (int)hScaled;
        var s0 = Math.Min((int)sScaled, satDiv - 2);
        var v0 = valDiv > 1 ? Math.Min((int)vScaled, valDiv - 2) : 0;
        var h1 = h0 + 1;
        if (h0 >= hueDiv - 1)
        {
            h0 = hueDiv - 1;
            h1 = 0;
        }

        if (h0 < 0)
        {
            h0 = 0;
            h1 = hueDiv > 1 ? 1 : 0;
        }

        var hf = Math.Clamp(hScaled - (int)hScaled, 0f, 1f);
        var sf = Math.Clamp(sScaled - s0, 0f, 1f);
        var vf = valDiv > 1 ? Math.Clamp(vScaled - v0, 0f, 1f) : 0f;
        var data = map.Data;
        float hueShift = 0, satScale = 0, valScale = 0;
        for (var dv = 0; dv < (valDiv > 1 ? 2 : 1); dv++)
        {
            var wv = valDiv > 1 ? (dv == 0 ? 1 - vf : vf) : 1;
            for (var ds = 0; ds < 2; ds++)
            {
                var ws = ds == 0 ? 1 - sf : sf;
                for (var dh = 0; dh < 2; dh++)
                {
                    var wh = dh == 0 ? 1 - hf : hf;
                    var w = wv * ws * wh;
                    if (w == 0)
                    {
                        continue;
                    }

                    var hi = dh == 0 ? h0 : h1;
                    var at = (((v0 + dv) * hueDiv + hi) * satDiv + s0 + ds) * 3;
                    hueShift += w * data[at];
                    satScale += w * data[at + 1];
                    valScale += w * data[at + 2];
                }
            }
        }

        h += hueShift * (6f / 360f);
        s = MathF.Min(1, s * satScale);
        if (map.SrgbGammaEncoding && v <= 1)
        {
            v = SrgbDecode(MathF.Min(1, vEncoded * valScale));
        }
        else
        {
            v *= valScale;
        }

        // HSV → RGB
        if (s <= 0)
        {
            r = g = b = v;
            return;
        }

        h %= 6;
        if (h < 0)
        {
            h += 6;
        }

        var i = (int)h;
        var f = h - i;
        var p = v * (1 - s);
        var q = v * (1 - s * f);
        var t = v * (1 - s * (1 - f));
        switch (i)
        {
            case 0: r = v; g = t; b = p; break;
            case 1: r = q; g = v; b = p; break;
            case 2: r = p; g = v; b = t; break;
            case 3: r = p; g = q; b = v; break;
            case 4: r = t; g = p; b = v; break;
            default: r = v; g = p; b = q; break;
        }
    }

    public static float SrgbEncode(float l) => l <= 0.0031308f ? l * 12.92f : 1.055f * MathF.Pow(l, 1 / 2.4f) - 0.055f;

    public static float SrgbDecode(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
}
