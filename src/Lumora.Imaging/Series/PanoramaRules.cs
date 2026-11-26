using System.Globalization;
using System.Text.RegularExpressions;
using Lumora.Domain.Enums;
using Lumora.Services.Metadata;

namespace Lumora.Imaging.Series;

/// <summary>
/// DJI-Panorama-Ordner (ADR-0078 Punkt 4, Stufe A): Ordnername <c>^\d{3}_\d{4}$</c> (die Drohne legt jedes Panorama in einen
/// eigenen Ordner wie „100_0001“) und eine Drohnen-Kamera. Die Kamera kommt aus dem EXIF des Katalogs: „DJI …“ bzw. die
/// Hasselblad-Kameras der DJI-Drohnen („Hasselblad L1D-20c“, L2D …); ist sie unbekannt (Platzhalter, noch nicht gelesen), zählt der
/// Name allein. Ein gelesener DJI-Gimbal (XMP) belegt die Drohne ebenfalls. Seit 0.5.54 vor der Kamera-Gruppierung: Fotos ohne
/// Kamera gehören zum Lauf der Drohne (<see cref="SelectRun"/>).
/// </summary>
public static partial class DjiPanoramaFolderRule
{
    [GeneratedRegex(@"^\d{3}_\d{4}$", RegexOptions.CultureInvariant)]
    private static partial Regex FolderPattern();

    [GeneratedRegex(@"^(DJI\b|DJI$|Hasselblad\s+L\d)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex DroneCameraPattern();

    /// <summary>Ordnername (letzter Teil des Pfads) passt zum Muster der DJI-Panorama-Ordner.</summary>
    public static bool IsDjiFolderName(string? folderName) => folderName is not null && FolderPattern().IsMatch(folderName);

    /// <summary>Kamera einer DJI-Drohne (EXIF „Hersteller Modell“).</summary>
    public static bool IsDroneCamera(string? camera) => camera is not null && DroneCameraPattern().IsMatch(camera.Trim());

    /// <summary>
    /// Fotos des DJI-Laufs eines Ordners mit DJI-Namen (Nachtrag 0.5.54, vor der Kamera-Gruppierung; ersetzt die Prüfung je
    /// Kamera-Gruppe): alle Fotos einer Drohnen-Kamera (bzw. einer Kamera mit DJI-Gimbal) samt allen Fotos ohne Kamera — ein Ordner,
    /// der teils nur in OneDrive liegt, bleibt so EIN Panorama. Ohne Drohnen-Foto zählt der Name allein für die Fotos ohne Kamera,
    /// solange keine andere Kamera bekannt ist. Fotos anderer Kameras bleiben draußen (sie laufen über die normale Erkennung).
    /// Null = kein DJI-Lauf.
    /// </summary>
    public static List<SeriesPhoto>? SelectRun(IReadOnlyList<SeriesPhoto> photos)
    {
        ArgumentNullException.ThrowIfNull(photos);
        var droneCameras = photos.Where(p => !string.IsNullOrWhiteSpace(p.Camera))
            .GroupBy(p => p.Camera!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => IsDroneCamera(g.Key) || g.Any(p => p.Details is { HasGimbal: true }))
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = photos.Where(p => string.IsNullOrWhiteSpace(p.Camera)).ToList();
        if (droneCameras.Count > 0)
        {
            return [.. photos.Where(p => !string.IsNullOrWhiteSpace(p.Camera) && droneCameras.Contains(p.Camera!.Trim())), .. unknown];
        }

        var otherKnown = photos.Any(p => !string.IsNullOrWhiteSpace(p.Camera));
        return unknown.Count > 0 && !otherKnown ? unknown : null;
    }
}

/// <summary>
/// Vorschlag der Aufnahmeart (ADR-0078 Punkt 6): mit Gimbal aus Gier- und Neigungsspanne, DJI-Ordner ohne Gimbal nach Bildzahl,
/// aus der Hand aus Bildwinkel (Brennweite KB) und Schwenk der Bildprüfung. Rein.
/// </summary>
public static class PanoramaLayoutGuesser
{
    /// <summary>Gier-Spanne für eine volle Drehung.</summary>
    public const double FullTurnDegrees = 300;

    /// <summary>Ab dieser Gier-Spanne Zylinder.</summary>
    public const double CylinderDegrees = 120;

    /// <summary>Neigung, ab der Zenit bzw. Nadir als gedeckt gelten (Kugel).</summary>
    public const double NadirPitch = -70;

    /// <summary>Gier „fest“ für Vertikal.</summary>
    public const double FixedYawDegrees = 15;

    /// <summary>Neigungs-Spanne für Vertikal.</summary>
    public const double VerticalPitchSpan = 30;

    /// <summary>Neue Reihe ab dieser Lücke der Neigung.</summary>
    public const double RowGapDegrees = 10;

    /// <summary>
    /// Mit Gimbal: Gier-Spanne ≥ 300° und Neigung bis ≤ −70° → Kugel 360°; Gier-Spanne ≥ 300° ohne Nadir ebenfalls Kugel (volle
    /// Drehung, wie im Fenster seit 0.5.50); 120–300° → Zylinder; Gier fest (&lt; 15°) und Neigungs-Spanne ≥ 30° → Vertikal; sonst
    /// Perspektive.
    /// </summary>
    public static PanoramaProjection FromGimbal(IReadOnlyCollection<DjiGimbal> gimbals)
    {
        if (gimbals.Count < 2)
        {
            return PanoramaProjection.Auto;
        }

        var yawSpan = CircularSpan(gimbals.Select(g => g.Yaw));
        var pitchMin = gimbals.Min(g => g.Pitch);
        var pitchMax = gimbals.Max(g => g.Pitch);
        if (yawSpan >= FullTurnDegrees)
        {
            return PanoramaProjection.Spherical360;
        }

        if (yawSpan >= CylinderDegrees)
        {
            return PanoramaProjection.Cylindrical;
        }

        if (yawSpan < FixedYawDegrees && pitchMax - pitchMin >= VerticalPitchSpan)
        {
            return PanoramaProjection.Vertical;
        }

        return PanoramaProjection.Perspective;
    }

    /// <summary>DJI-Ordner ohne Gimbal nach Bildzahl: 26 → Kugel, 21 → Zylinder, 9 → Perspektive, 3 → Vertikal, sonst Automatisch.</summary>
    public static PanoramaProjection ByDjiCount(int count) => count switch
    {
        26 => PanoramaProjection.Spherical360,
        21 => PanoramaProjection.Cylindrical,
        9 => PanoramaProjection.Perspective,
        3 => PanoramaProjection.Vertical,
        _ => PanoramaProjection.Auto,
    };

    /// <summary>Kleinster Kreisbogen (Grad), der alle Winkel enthält.</summary>
    public static double CircularSpan(IEnumerable<double> degrees)
    {
        var sorted = degrees.Select(d => ((d % 360) + 360) % 360).Order().ToList();
        if (sorted.Count < 2)
        {
            return 0;
        }

        var maxGap = 360 - sorted[^1] + sorted[0];
        for (var i = 1; i < sorted.Count; i++)
        {
            maxGap = Math.Max(maxGap, sorted[i] - sorted[i - 1]);
        }

        return 360 - maxGap;
    }

    /// <summary>Reihen nach Neigung (von oben nach unten) mit der Zahl der Fotos je Reihe, z. B. [8, 8, 8, 2].</summary>
    public static IReadOnlyList<int> Rows(IEnumerable<double> pitches)
    {
        var sorted = pitches.OrderByDescending(p => p).ToList();
        var rows = new List<int>();
        double? last = null;
        foreach (var p in sorted)
        {
            if (last is null || last.Value - p > RowGapDegrees)
            {
                rows.Add(0);
            }

            rows[^1]++;
            last = p;
        }

        return rows;
    }

    /// <summary>
    /// Aus der Hand (ohne Gimbal): Bildwinkel aus der Brennweite KB (Diagonale 43,27 mm, Seitenverhältnis der Vorschaubilder) und
    /// Schwenk als Summe der Verschiebungen der Nachbarpaare. Senkrecht vorherrschend und ≥ 30° → Vertikal; waagrecht ≥ 300° → Kugel,
    /// ≥ 120° → Zylinder, sonst Perspektive. Ohne Kamera im EXIF (Scans) → Nur verschieben; ohne Brennweite → Automatisch.
    /// </summary>
    public static (PanoramaProjection Projection, double SweepDegrees) FromHandSweep(
        double? focal35, double aspect, double sumAbsDx, double sumAbsDy, bool hasCamera)
    {
        if (!hasCamera)
        {
            return (PanoramaProjection.ShiftOnly, 0);
        }

        if (focal35 is not > 1 || aspect <= 0)
        {
            return (PanoramaProjection.Auto, 0);
        }

        const double diagonal = 43.27;
        var widthMm = diagonal * aspect / Math.Sqrt(1 + (aspect * aspect));
        var heightMm = diagonal / Math.Sqrt(1 + (aspect * aspect));
        var fovW = 2 * Math.Atan(widthMm / (2 * focal35.Value)) * 180 / Math.PI;
        var fovH = 2 * Math.Atan(heightMm / (2 * focal35.Value)) * 180 / Math.PI;
        var sweepH = fovW * (1 + sumAbsDx);
        var sweepV = fovH * (1 + sumAbsDy);
        if (sumAbsDy > 1.5 * sumAbsDx && sweepV >= VerticalPitchSpan)
        {
            return (PanoramaProjection.Vertical, sweepV);
        }

        var projection = sweepH >= FullTurnDegrees ? PanoramaProjection.Spherical360
            : sweepH >= CylinderDegrees ? PanoramaProjection.Cylindrical
            : PanoramaProjection.Perspective;
        return (projection, sweepH);
    }

    /// <summary>Rolle eines Gimbal-Fotos „row:2/yaw:45“ (Reihe 1 = oben).</summary>
    public static string Role(DjiGimbal gimbal, IReadOnlyList<double> rowTops)
    {
        var row = 1;
        for (var i = 0; i < rowTops.Count; i++)
        {
            if (gimbal.Pitch <= rowTops[i] + 0.01)
            {
                row = i + 1;
            }
        }

        var yaw = ((Math.Round(gimbal.Yaw) % 360) + 360) % 360;
        return string.Create(CultureInfo.InvariantCulture, $"row:{row}/yaw:{yaw:0}");
    }

    /// <summary>Oberste Neigung jeder Reihe (von oben nach unten).</summary>
    public static IReadOnlyList<double> RowTops(IEnumerable<double> pitches)
    {
        var sorted = pitches.OrderByDescending(p => p).ToList();
        var tops = new List<double>();
        double? last = null;
        foreach (var p in sorted)
        {
            if (last is null || last.Value - p > RowGapDegrees)
            {
                tops.Add(p);
            }

            last = p;
        }

        return tops;
    }
}
