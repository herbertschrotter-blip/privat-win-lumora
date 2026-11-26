using Lumora.Imaging.Series;
using Lumora.Services.Metadata;

namespace Lumora.Imaging.Tests.Series;

/// <summary>
/// Erfundene Katalogzeilen für die Erkennung (ADR-0078 Punkt 18): DJI-Muster 26/21/9/3 mit Neigung +13/−17/−47/−75° und Gier in
/// 45°-Schritten bzw. wie die 180°-Reihe (7 × 3), Handserien, Reihen. Keine echten Dateinamen.
/// </summary>
internal static class SeriesTestData
{
    public static readonly DateTime T0 = new(2025, 6, 14, 8, 0, 0, DateTimeKind.Utc);

    public const string Drone = "Hasselblad L1D-20c";

    /// <summary>Gimbal-Stellungen eines DJI-Musters (Aufnahmereihenfolge).</summary>
    public static List<DjiGimbal> DjiPattern(int count) => count switch
    {
        // 360°: 8 Richtungen × 3 Reihen + 2 steil nach unten
        26 => [.. Enumerable.Range(0, 8).SelectMany(d => new[] { 13.0, -17.0, -47.0 }.Select(p => new DjiGimbal(d * 45.0 - 180, p, 0, null))),
            new DjiGimbal(0, -75, 0, null), new DjiGimbal(180, -75, 0, null)],
        // 180°: 7 Richtungen × 3 Reihen
        21 => [.. Enumerable.Range(0, 7).SelectMany(d => new[] { 0.0, 18.0, -18.0 }.Select(p => new DjiGimbal(30 + d * 28.6, p, 0, null)))],
        // Weitwinkel 3 × 3
        9 => [.. Enumerable.Range(0, 3).SelectMany(d => new[] { 0.0, -20.0, -40.0 }.Select(p => new DjiGimbal(100 + d * 30.0, p, 0, null)))],
        // Vertikal
        3 => [new DjiGimbal(57, 0, 0, null), new DjiGimbal(57.1, -30, 0, null), new DjiGimbal(57, -60, 0, null)],
        _ => throw new ArgumentOutOfRangeException(nameof(count)),
    };

    /// <summary>Fotos eines DJI-Ordners: alle 2 s ein Foto, mit oder ohne Gimbal.</summary>
    public static List<SeriesPhoto> DjiPhotos(int count, bool gimbal, int firstId = 1, SeriesPhotoAccess access = SeriesPhotoAccess.Local)
    {
        var pattern = count is 26 or 21 or 9 or 3 ? DjiPattern(count) : Enumerable.Range(0, count).Select(i => new DjiGimbal(i * 20.0, -10 * (i % 3), 0, null)).ToList();
        return pattern.Select((g, i) => new SeriesPhoto(
            firstId + i,
            $"DJI_{i + 1:0000}.DNG",
            ".dng",
            T0.AddSeconds(2 * i),
            Drone,
            960,
            640,
            access,
            access != SeriesPhotoAccess.Local ? null : gimbal ? CaptureDetails.Empty.WithGimbal(g) : CaptureDetails.Empty)).ToList();
    }

    /// <summary>Handfotos mit festen Abständen (Sekunden) ab <see cref="T0"/>.</summary>
    public static List<SeriesPhoto> HandPhotos(IReadOnlyList<double> offsets, string camera = "TestPhone X1", int firstId = 100, CaptureDetails? details = null, int width = 4000, int height = 3000)
        => offsets.Select((s, i) => new SeriesPhoto(firstId + i, $"IMG_{i:0000}.jpg", ".jpg", T0.AddSeconds(s), camera, width, height, SeriesPhotoAccess.Local, details)).ToList();

    public static List<double> Every(double seconds, int count, double start = 0) => Enumerable.Range(0, count).Select(i => start + i * seconds).ToList();
}
