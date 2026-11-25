namespace Lumora.Imaging.Worker.Panorama;

/// <summary>Treffer-Stichprobe eines abgeglichenen Paars: Quellen (Stelle in der Quellenliste), Zahl der Inlier, Punkte x1, y1, x2, y2 … in Pixeln voller Auflösung.</summary>
internal sealed record PairSample(int A, int B, int Inliers, float[] Points);

/// <summary>Transferfehler eines Paars mit den Kameras einer Ausrichtung.</summary>
internal sealed record PairError(int A, int B, int Inliers, double MedianPx, double Fraction);

/// <summary>
/// Prüfung der Ausrichtung je Paar (0.5.50): Punkt in Bild A → Sehstrahl → Bild B, Abstand zum Treffer in B; je Paar der Median,
/// gemessen an der Bilddiagonale. Ein einzelnes falsch platziertes Bild fällt so auf, auch wenn der Mittelwert über alle Paare
/// klein bleibt (Handy-Schwenk mit zwei Reihen: Median 3 px, schlechtestes Paar 326 px). Rein, ohne OpenCV-Aufruf.
/// </summary>
internal static class AlignmentCheck
{
    /// <summary>
    /// Ab diesem Median-Transferfehler (Anteil der Diagonale) gilt ein Paar als widersprüchlich (≈ 185 px bei 12 MP). Falsch
    /// platzierte Bilder lagen bei 5–7 %, Nachbarpaare mit Parallaxe im Nahbereich (Boden, Felsen in 1–3 m) bei bis zu 3 % —
    /// dazwischen die Grenze.
    /// </summary>
    public const double MisplacedFraction = 0.04;

    /// <summary>Nur Paare mit mindestens so vielen Inliern zählen als Beleg einer Fehlplatzierung.</summary>
    public const int StrongInliers = 20;

    public static List<PairError> Evaluate(IReadOnlyList<PanoCamera> cams, IReadOnlyList<PairSample>? samples)
    {
        var result = new List<PairError>();
        if (samples is null)
        {
            return result;
        }

        var bySource = new Dictionary<int, PanoCamera>();
        foreach (var c in cams)
        {
            bySource[c.Source] = c;
        }

        foreach (var s in samples)
        {
            if (!bySource.TryGetValue(s.A, out var ca) || !bySource.TryGetValue(s.B, out var cb))
            {
                continue;
            }

            var count = s.Points.Length / 4;
            if (count == 0)
            {
                continue;
            }

            var diag = 0.5 * (Diagonal(ca) + Diagonal(cb));
            var errors = new double[count];
            for (var k = 0; k < count; k++)
            {
                var p = s.Points.AsSpan(4 * k, 4);
                var ray = ca.Ray(p[0], p[1]);
                if (!cb.Project(ray, out var qx, out var qy))
                {
                    errors[k] = diag; // hinter der Kamera bzw. weit außerhalb: so falsch wie es geht
                    continue;
                }

                double dx = qx - p[2], dy = qy - p[3];
                errors[k] = Math.Sqrt(dx * dx + dy * dy);
            }

            Array.Sort(errors);
            var median = errors[count / 2];
            result.Add(new PairError(s.A, s.B, s.Inliers, median, median / diag));
        }

        return result;
    }

    /// <summary>Widersprüchliches Paar: großer Fehler bei einem Paar mit genug Treffern (kein Zufallstreffer im Himmel).</summary>
    public static bool IsMisplaced(PairError e) => e.Fraction > MisplacedFraction && e.Inliers >= StrongInliers;

    /// <summary>Stimmiges Paar: Fehler bis <see cref="MisplacedFraction"/> (auch mit Parallaxe im Nahbereich, gemessen bis 3 %).</summary>
    public static bool IsConsistent(PairError e) => e.Fraction <= MisplacedFraction;

    /// <summary>
    /// Je Bild: widersprüchliche Paare, stimmige Paare und deren Treffer. Paare mit großem Fehler, aber wenigen Treffern
    /// (Zufallstreffer im Himmel) zählen weder als Beleg noch als Stütze.
    /// </summary>
    public static Dictionary<int, (int Bad, int Good, int GoodInliers)> CountByImage(IReadOnlyList<PairError> errors, Func<PairError, bool>? supports = null)
    {
        var counts = new Dictionary<int, (int Bad, int Good, int GoodInliers)>();
        void Add(int image, bool bad, int inliers)
        {
            var c = counts.GetValueOrDefault(image);
            counts[image] = bad ? (c.Bad + 1, c.Good, c.GoodInliers) : (c.Bad, c.Good + 1, c.GoodInliers + inliers);
        }

        foreach (var e in errors)
        {
            if (IsMisplaced(e))
            {
                Add(e.A, true, 0);
                Add(e.B, true, 0);
            }
            else if (IsConsistent(e) && (supports is null || supports(e)))
            {
                Add(e.A, false, e.Inliers);
                Add(e.B, false, e.Inliers);
            }
        }

        return counts;
    }

    /// <summary>
    /// Bilder, die laut ihren Paaren an falscher Stelle sitzen: mindestens zwei widersprüchliche Paare und nicht mehr stimmige als
    /// widersprüchliche. Ein einzelnes Fehlpaar zwischen zwei sonst stimmigen Bildern (Zufallstreffer, den der Bündelausgleich
    /// verworfen hat) zählt nicht. Dieselbe Regel lässt die Ausrichtung solche Bilder auslassen (<see cref="IsMisplacedImage"/>).
    /// </summary>
    public static List<int> MisplacedImages(IReadOnlyList<PairError> errors)
        => CountByImage(errors).Where(kv => IsMisplacedImage(kv.Value.Bad, kv.Value.Good)).Select(kv => kv.Key).OrderBy(k => k).ToList();

    /// <summary>Regel „Bild sitzt falsch“ aus den Zählungen eines Bildes.</summary>
    public static bool IsMisplacedImage(int bad, int good) => bad >= 2 && bad >= good;

    /// <summary>
    /// Fehler des schlechtesten belastbaren Paars (Anteil der Diagonale) ohne vereinzelte Fehlpaare zwischen stimmigen Bildern,
    /// NaN ohne solche Paare.
    /// </summary>
    public static double WorstFraction(IReadOnlyList<PairError> errors)
    {
        var misplaced = MisplacedImages(errors).ToHashSet();
        var strong = errors.Where(e => e.Inliers >= StrongInliers && (!IsMisplaced(e) || misplaced.Contains(e.A) || misplaced.Contains(e.B)))
            .Select(e => e.Fraction).ToList();
        return strong.Count == 0 ? double.NaN : strong.Max();
    }

    private static double Diagonal(PanoCamera c) => Math.Sqrt((double)c.Size.Width * c.Size.Width + (double)c.Size.Height * c.Size.Height);
}
