using OpenCvSharp;

namespace Lumora.Imaging.Worker.Panorama;

/// <summary>
/// 8 oder 16 bit in der Kette (ADR-0078 Stufe 3): DNG-Quellen rendern mit 16 bit bis zur Ausgabe, alles andere wie bisher mit 8 bit.
/// Bausteine, die Schwellen in 8-bit-Stufen kennen (Nahtsuche, Schärfekarte, Entgeisterung, Tonwert-Statistik), rechnen auf einer
/// 8-bit-Fassung bzw. mit diesem Maßstab; was Pixel verändert (Belichtung, Überblenden, Füllen, Tonwert, Farbe), rechnet in 16 bit.
/// </summary>
internal static class Depth
{
    public static bool Is16(Mat m) => m.Depth() == MatType.CV_16U;

    /// <summary>Faktor auf 8-bit-Stufen (16 bit: 1/257).</summary>
    public static double To8Scale(Mat m) => Is16(m) ? 1 / 257.0 : 1;

    /// <summary>Höchster Wert eines Kanals (255 bzw. 65 535).</summary>
    public static double Max(Mat m) => Is16(m) ? 65535 : 255;

    /// <summary>8-bit-Fassung (neue Matrix; bei 8 bit eine Kopie).</summary>
    public static Mat To8(Mat m)
    {
        var r = new Mat();
        if (Is16(m))
        {
            m.ConvertTo(r, MatType.CV_8UC(m.Channels()), 1 / 257.0);
        }
        else
        {
            m.CopyTo(r);
        }

        return r;
    }

    /// <summary>16-bit-Fassung eines 8-bit-Bildes (× 257), in place ersetzt.</summary>
    public static Mat To16(Mat m)
    {
        if (Is16(m))
        {
            return m;
        }

        var r = new Mat();
        m.ConvertTo(r, MatType.CV_16UC(m.Channels()), 257);
        m.Dispose();
        return r;
    }
}

/// <summary>sRGB ↔ linear für 16 bit (Tabellen).</summary>
internal static class Srgb16
{
    /// <summary>16-bit-sRGB → linear 0…1.</summary>
    public static readonly float[] ToLinear = Enumerable.Range(0, 65536).Select(v =>
    {
        var c = v / 65535.0;
        return (float)(c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4));
    }).ToArray();

    private const int Steps = 1 << 18;

    /// <summary>Linear (2^18 Stufen) → 16-bit-sRGB.</summary>
    private static readonly ushort[] FromLinearLut = Enumerable.Range(0, Steps + 1).Select(i =>
    {
        var l = i / (double)Steps;
        var c = l <= 0.0031308 ? l * 12.92 : 1.055 * Math.Pow(l, 1 / 2.4) - 0.055;
        return (ushort)Math.Clamp(Math.Round(c * 65535), 0, 65535);
    }).ToArray();

    public static ushort FromLinear(double linear) => FromLinearLut[(int)(Math.Clamp(linear, 0, 1) * Steps + 0.5)];

    public static ushort FromLinear(float linear) => FromLinearLut[(int)(Math.Clamp(linear, 0f, 1f) * Steps + 0.5f)];
}
