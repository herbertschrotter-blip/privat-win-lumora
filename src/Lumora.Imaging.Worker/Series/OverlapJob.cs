using OpenCvSharp;
using Lumora.Imaging.Protocol;

namespace Lumora.Imaging.Worker.Series;

/// <summary>
/// Bildprüfung der Serien-Erkennung (ADR-0078 Punkt 4, Stufe C): ORB-Merkmale auf verkleinerten Vorschaubildern, Abgleich mit
/// Verhältnistest, Ähnlichkeitsabbildung B → A per RANSAC (fester Startwert). Daraus Überlappung, Verschiebung, Maßstab und
/// Drehung. Jedes Bild wird höchstens einmal gelesen und beschrieben (Nachbarpaare teilen sich ein Bild). Liest nur die
/// übergebenen Dateien (Vorschaubild-Cache), schreibt nichts.
/// </summary>
internal static class OverlapJob
{
    /// <summary>So viele stimmige Treffer braucht ein Paar.</summary>
    public const int MinInliers = 12;

    public static OverlapResult Run(OverlapRequest request, Action<WorkerStep, int, int> progress, CancellationToken ct)
    {
        var cache = new Dictionary<string, Features?>(StringComparer.OrdinalIgnoreCase);
        var results = new List<OverlapMeasurement>(request.Pairs.Count);
        try
        {
            using var orb = ORB.Create(Math.Clamp(request.MaxFeatures, 50, 5000));
            using var matcher = new BFMatcher(NormTypes.Hamming);
            for (var i = 0; i < request.Pairs.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress(WorkerStep.Match, i, request.Pairs.Count);
                var pair = request.Pairs[i];
                var a = Get(cache, pair.PathA, orb, request.WorkEdge);
                var b = Get(cache, pair.PathB, orb, request.WorkEdge);
                if (a is null || b is null)
                {
                    results.Add(new OverlapMeasurement { Unreadable = true });
                    continue;
                }

                Cv2.SetTheRNG(unchecked((ulong)(uint)request.Seed * 7919UL + (ulong)i + 1UL));
                results.Add(Measure(a, b, matcher));
            }

            progress(WorkerStep.Match, request.Pairs.Count, request.Pairs.Count);
            return new OverlapResult { Id = request.Id, Pairs = results };
        }
        finally
        {
            foreach (var f in cache.Values)
            {
                f?.Dispose();
            }
        }
    }

    private static Features? Get(Dictionary<string, Features?> cache, string path, ORB orb, int workEdge)
    {
        if (cache.TryGetValue(path, out var known))
        {
            return known;
        }

        Features? features = null;
        try
        {
            var bytes = File.ReadAllBytes(path);
            using var decoded = Cv2.ImDecode(bytes, ImreadModes.Grayscale);
            if (!decoded.Empty())
            {
                var scale = Math.Min(1.0, workEdge / (double)Math.Max(decoded.Width, decoded.Height));
                using var work = new Mat();
                if (scale < 1.0)
                {
                    Cv2.Resize(decoded, work, new Size(Math.Max(1, (int)Math.Round(decoded.Width * scale)), Math.Max(1, (int)Math.Round(decoded.Height * scale))), 0, 0, InterpolationFlags.Area);
                }
                else
                {
                    decoded.CopyTo(work);
                }

                var descriptors = new Mat();
                orb.DetectAndCompute(work, null, out var keypoints, descriptors);
                features = new Features(work.Width, work.Height, keypoints.Select(k => k.Pt).ToArray(), descriptors);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OpenCVException or ArgumentException)
        {
            features = null;
        }

        cache[path] = features;
        return features;
    }

    /// <summary>Ähnlichkeitsabbildung B → A und die daraus folgende Lage von B in A.</summary>
    internal static OverlapMeasurement Measure(Features a, Features b, BFMatcher matcher)
    {
        var none = new OverlapMeasurement { WidthA = a.Width, HeightA = a.Height };
        if (a.Descriptors.Rows < MinInliers || b.Descriptors.Rows < MinInliers)
        {
            return none;
        }

        var knn = matcher.KnnMatch(b.Descriptors, a.Descriptors, 2);
        var good = knn.Where(m => m.Length == 2 && m[0].Distance < 0.8f * m[1].Distance).Select(m => m[0]).ToList();
        if (good.Count < MinInliers)
        {
            return none;
        }

        var from = good.Select(m => b.Points[m.QueryIdx]).ToArray();
        var to = good.Select(m => a.Points[m.TrainIdx]).ToArray();
        using var inliers = new Mat();
        using var affine = Cv2.EstimateAffinePartial2D(InputArray.Create(from), InputArray.Create(to), inliers, RobustEstimationAlgorithms.RANSAC, 3.0);
        if (affine is null || affine.Empty())
        {
            return none;
        }

        var count = Cv2.CountNonZero(inliers);
        if (count < MinInliers)
        {
            return none with { Inliers = count };
        }

        double m00 = affine.At<double>(0, 0), tx = affine.At<double>(0, 2);
        double m10 = affine.At<double>(1, 0), ty = affine.At<double>(1, 2);
        var scale = Math.Sqrt((m00 * m00) + (m10 * m10));
        var rotation = Math.Atan2(m10, m00) * 180.0 / Math.PI;

        // Ecken von B in A, Überlappung als Anteil von A (achsparallel genähert — bei Serien dreht sich das Bild kaum)
        var w = b.Width * scale;
        var h = b.Height * scale;
        var cx = tx + (m00 * b.Width / 2.0) - (m10 * b.Height / 2.0);
        var cy = ty + (m10 * b.Width / 2.0) + (m00 * b.Height / 2.0);
        double left = cx - (w / 2), right = cx + (w / 2), top = cy - (h / 2), bottom = cy + (h / 2);
        var ix = Math.Max(0, Math.Min(right, a.Width) - Math.Max(left, 0));
        var iy = Math.Max(0, Math.Min(bottom, a.Height) - Math.Max(top, 0));
        var overlap = Math.Clamp(ix * iy / (a.Width * (double)a.Height), 0, 1);
        return new OverlapMeasurement
        {
            Matched = true,
            Inliers = count,
            Overlap = overlap,
            Dx = (cx - (a.Width / 2.0)) / a.Width,
            Dy = (cy - (a.Height / 2.0)) / a.Height,
            Scale = scale,
            Rotation = rotation,
            WidthA = a.Width,
            HeightA = a.Height,
        };
    }

    internal sealed class Features(int width, int height, Point2f[] points, Mat descriptors) : IDisposable
    {
        public int Width { get; } = width;

        public int Height { get; } = height;

        public Point2f[] Points { get; } = points;

        public Mat Descriptors { get; } = descriptors;

        public void Dispose() => Descriptors.Dispose();
    }
}
