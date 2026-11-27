using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using OpenCvSharp;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Protocol.Raw;
using Lumora.Imaging.Worker.Raw;

namespace Lumora.Imaging.Worker.Decoding;

/// <summary>
/// Leseweg je Quelle (ADR-0078 Stufe 3): DNG über die eigene 16-bit-Entwicklung (unterstützte Varianten, mit der gemeinsamen Entwicklung
/// der Serie), andere Rohformate und nicht unterstützte DNG über die Raw-Bilderweiterung (8 bit, Hinweis), alles übrige über WIC wie in
/// Stufe 1. Kein Pfad gelangt in Meldungen.
/// </summary>
internal static partial class SourceReader
{
    /// <summary>
    /// Liest eine Quelle. <paramref name="sixteen"/>: DNG in 16 bit liefern (Rendern); sonst 8 bit (Vorschau, Ausrichtung).
    /// <paramref name="development"/> ist für eigene DNG-Entwicklung nötig; fehlt sie, gilt die Entwicklung dieser Datei allein.
    /// </summary>
    public static SourceImage Read(SourceSpec spec, int maxEdge, RawDevelopSpec? development, bool sixteen, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var hints = new SourceMeta { Focal35 = spec.Focal35, GimbalYaw = spec.GimbalYaw, GimbalPitch = spec.GimbalPitch, GimbalRoll = spec.GimbalRoll };
        if (!RawFormats.IsRaw(spec.Path))
        {
            return WicSourceDecoder.Read(spec.Index, spec.Path, maxEdge, hints);
        }

        if (!File.Exists(spec.Path))
        {
            throw new SourceDecodeException(spec.Index, "Quelle fehlt.");
        }

        DngHeader? header = null;
        if (RawFormats.IsDng(spec.Path))
        {
            header = DngHeader.Read(spec.Path);
            if (header.IsSupported && !ForceCodec)
            {
                return ReadDng(spec, header, maxEdge, development, sixteen, hints, ct);
            }
        }

        return ReadWithCodec(spec, header, maxEdge, hints);
    }

    /// <summary>
    /// Nur Tests und Messungen (mit <see cref="WorkerLimits.TestHooksVariable"/>): <c>LUMORA_IMAGING_RAW=codec</c> liest auch unterstützte
    /// DNG über die Raw-Bilderweiterung (Vergleich eigene Entwicklung gegen 8 bit).
    /// </summary>
    private static readonly bool ForceCodec = Environment.GetEnvironmentVariable(WorkerLimits.TestHooksVariable) == "1"
                                              && Environment.GetEnvironmentVariable("LUMORA_IMAGING_RAW") == "codec";

    /// <summary>Wie eine DNG-Quelle gelesen wird, ohne die Pixel zu lesen (für die Planung der Entwicklung).</summary>
    public static bool IsOwnDng(string path, out DngHeader? header)
    {
        header = null;
        if (!RawFormats.IsDng(path) || !File.Exists(path))
        {
            return false;
        }

        header = DngHeader.Read(path);
        return header.IsSupported && !ForceCodec;
    }

    private static SourceImage ReadDng(SourceSpec spec, DngHeader header, int maxEdge, RawDevelopSpec? development, bool sixteen, SourceMeta hints, CancellationToken ct)
    {
        development ??= new RawDevelopSpec { Neutral = RawSeries.NeutralOf(header) };
        var factor = development.PerSource.FirstOrDefault(p => p.Index == spec.Index)?.Factor ?? 1.0;
        Mat image;
        try
        {
            image = DngDeveloper.Develop(header, spec.Path, development, factor, maxEdge, sixteen, ct);
        }
        catch (Exception ex) when (IsSourceFault(ex))
        {
            throw new SourceDecodeException(spec.Index, "DNG nicht lesbar: " + ex.GetType().Name, ex);
        }

        var gimbal = GimbalFromXmp(header.Xmp) ?? WicSourceDecoder.ReadDjiGimbal(spec.Path);
        var (fw, fh) = header.OutputSize;
        return new SourceImage
        {
            Index = spec.Index,
            Image = image,
            FullSize = new OpenCvSharp.Size(fw, fh),
            Meta = new SourceMeta
            {
                Focal35 = hints.Focal35 ?? header.Focal35,
                GimbalYaw = hints.GimbalYaw ?? gimbal?.Yaw,
                GimbalPitch = hints.GimbalPitch ?? gimbal?.Pitch,
                GimbalRoll = hints.GimbalRoll ?? gimbal?.Roll,
                HasCamera = header.HasCamera,
            },
            Decoder = WireDecoder.Dng,
            RenderBits = 16,
        };
    }

    /// <summary>
    /// Fehler, die nur diese eine Quelle betreffen (beschädigte Datei, HRESULT des Decoders, OpenCV): die Quelle fällt mit Grund heraus,
    /// statt das ganze Zusammenfügen abzubrechen. Abbruch und Speichermangel gehen weiter nach oben.
    /// </summary>
    private static bool IsSourceFault(Exception ex) => ex is not (OperationCanceledException or OutOfMemoryException or InsufficientExecutionStackException or WorkerException);

    /// <summary>Raw-Bilderweiterung (8 bit); fehlt sie, ist die Quelle nicht lesbar (mit Grund).</summary>
    private static SourceImage ReadWithCodec(SourceSpec spec, DngHeader? header, int maxEdge, SourceMeta hints)
    {
        if (!WicRawDecoder.IsAvailable)
        {
            throw new SourceDecodeException(spec.Index, "Rohformat ohne Raw-Bilderweiterung nicht lesbar" + (header?.Unsupported is { } why ? " (" + why + ")." : "."));
        }

        Mat full;
        try
        {
            full = WicRawDecoder.Decode(spec.Path);
        }
        catch (Exception ex) when (IsSourceFault(ex))
        {
            throw new SourceDecodeException(spec.Index, "Raw-Bilderweiterung konnte die Datei nicht lesen: " + ex.GetType().Name, ex);
        }

        var orientation = header?.Orientation ?? WicSourceDecoder.ReadOrientationOf(spec.Path);
        full = DngDeveloper.Orient(full, orientation);
        var fullSize = new OpenCvSharp.Size(full.Width, full.Height);
        var longEdge = Math.Max(full.Width, full.Height);
        if (maxEdge > 0 && longEdge > maxEdge)
        {
            var f = maxEdge / (double)longEdge;
            var small = new Mat();
            Cv2.Resize(full, small, new OpenCvSharp.Size(Math.Max(1, (int)Math.Round(full.Width * f)), Math.Max(1, (int)Math.Round(full.Height * f))), 0, 0, InterpolationFlags.Area);
            full.Dispose();
            full = small;
        }

        var gimbal = GimbalFromXmp(header?.Xmp) ?? WicSourceDecoder.ReadDjiGimbal(spec.Path);
        return new SourceImage
        {
            Index = spec.Index,
            Image = full,
            FullSize = fullSize,
            Meta = new SourceMeta
            {
                Focal35 = hints.Focal35 ?? header?.Focal35,
                GimbalYaw = hints.GimbalYaw ?? gimbal?.Yaw,
                GimbalPitch = hints.GimbalPitch ?? gimbal?.Pitch,
                GimbalRoll = hints.GimbalRoll ?? gimbal?.Roll,
                HasCamera = header?.HasCamera ?? true,
            },
            Decoder = WireDecoder.RawCodec,
            RenderBits = 8,
            Fallback = header?.Unsupported ?? "raw-format",
        };
    }

    [GeneratedRegex("drone-dji:(GimbalYawDegree|GimbalPitchDegree|GimbalRollDegree)\\s*=\\s*\"([-+0-9.eE]+)\"|<drone-dji:(GimbalYawDegree|GimbalPitchDegree|GimbalRollDegree)>([-+0-9.eE]+)<", RegexOptions.CultureInvariant)]
    private static partial Regex DjiGimbal();

    /// <summary>DJI-Gimbal-Winkel aus dem XMP-Paket (Attribut- oder Element-Schreibweise), sonst null.</summary>
    internal static (double Yaw, double Pitch, double Roll)? GimbalFromXmp(byte[]? xmp)
    {
        if (xmp is not { Length: > 0 })
        {
            return null;
        }

        var text = Encoding.UTF8.GetString(xmp);
        if (!text.Contains("drone-dji:", StringComparison.Ordinal))
        {
            return null;
        }

        double? yaw = null, pitch = null, roll = null;
        foreach (Match m in DjiGimbal().Matches(text))
        {
            var name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[3].Value;
            var value = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[4].Value;
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            {
                continue;
            }

            switch (name)
            {
                case "GimbalYawDegree":
                    yaw ??= v;
                    break;
                case "GimbalPitchDegree":
                    pitch ??= v;
                    break;
                default:
                    roll ??= v;
                    break;
            }
        }

        return yaw is { } y && pitch is { } p ? (y, p, roll ?? 0) : null;
    }
}
