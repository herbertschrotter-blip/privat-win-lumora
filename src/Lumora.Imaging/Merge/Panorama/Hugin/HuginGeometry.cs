using System.Globalization;
using System.Text.RegularExpressions;
using Lumora.Imaging.Protocol;

namespace Lumora.Imaging.Merge.Panorama.Hugin;

/// <summary>Eine Quelle im neuen Hugin-Projekt: Datei, Maße, Bildwinkel und Startlage (Grad).</summary>
internal sealed record HuginImage(string FileName, int Width, int Height, double HfovDeg, double Yaw, double Pitch, double Roll);

/// <summary>Leinwand nach <c>pano_modify</c>: Projektion, Bildwinkel, Größe bei voller Auflösung und Ausschnitt der gedeckten Fläche.</summary>
internal sealed record HuginCanvas(int Projection, double HfovDeg, int Width, int Height, int CropLeft, int CropTop, int CropWidth, int CropHeight, bool Wraps)
{
    public long CropPixels => CropWidth * (long)CropHeight;
}

/// <summary>
/// Abbildung der Lumora-Aufnahmearten auf Hugin-Projektionen und die Rechnungen dazu (Stufe 3 Teil C): Projekt anlegen, Bildwinkel aus
/// der Brennweite KB, Startlage aus den DJI-Gimbal-Winkeln, Vorschlag der Aufnahmeart aus der optimierten Lage, Ausdehnung eines
/// Einzelbilds auf der Leinwand (Prüfung „Zuschnitthöhe“), Auswertung von <c>checkpto</c>.
/// </summary>
internal static partial class HuginGeometry
{
    /// <summary>Panotools-Projektionen: 0 geradlinig, 1 Zylinder, 2 equirektangular, 6 transversal-Mercator.</summary>
    public const int Rectilinear = 0, Cylindrical = 1, Equirectangular = 2, TransverseMercator = 6;

    /// <summary>Brennweite KB ohne Angabe im Kopf oder Katalog (Weitwinkel wie Handy und Drohne); Hinweis „focal-estimated“.</summary>
    public const double DefaultFocal35 = 28;

    /// <summary>Höchster Bildwinkel für „Perspektive“ (darüber wird die Ebene unendlich groß).</summary>
    public const double MaxRectilinearHfov = 160;

    /// <summary>Hugin-Projektion einer Lumora-Aufnahmeart; null = gibt es mit Hugin nicht („Nur verschieben“).</summary>
    public static int? ProjectionOf(WireProjection projection) => projection switch
    {
        WireProjection.Spherical360 => Equirectangular,
        WireProjection.Cylindrical => Cylindrical,
        WireProjection.Perspective => Rectilinear,
        WireProjection.Vertical => TransverseMercator,
        _ => null,
    };

    /// <summary>Waagrechter Bildwinkel (Grad) aus der Brennweite KB über die Bilddiagonale (wie die eigene Kette).</summary>
    public static double HfovFromFocal35(double focal35, int width, int height)
    {
        var diagonal = Math.Sqrt(width * (double)width + height * (double)height);
        var halfWidthMm = width / diagonal * 43.2666 / 2;
        return 2 * Math.Atan(halfWidthMm / Math.Max(1, focal35)) * 180 / Math.PI;
    }

    /// <summary>Senkrechter Bildwinkel (Grad) eines Bildes aus dem waagrechten.</summary>
    public static double VfovOf(double hfovDeg, int width, int height)
        => 2 * Math.Atan(Math.Tan(hfovDeg * Math.PI / 360) * height / Math.Max(1.0, width)) * 180 / Math.PI;

    /// <summary>
    /// Neues Projekt: equirektangulare Arbeits-Leinwand, je Bild Maße, Bildwinkel, Startlage, Belichtung 0; Bilder gleicher Maße und gleichen
    /// Bildwinkels teilen eine Optik (Bildwinkel, Verzeichnung, Mittenversatz, Antwortkurve und Vignettierung verknüpft).
    /// </summary>
    public static PtoProject CreateProject(IReadOnlyList<HuginImage> images)
    {
        var lines = new List<PtoLine>
        {
            PtoLine.Parse("# Hugin-Projekt von Lumora (Zusammenfügen, Stufe 3 Teil C)"),
            PtoLine.Parse("p f2 w3000 h1500 v360 E0 R0 n\"TIFF_m c:LZW r:CROP\""),
            PtoLine.Parse("m i0"),
        };
        var anchors = new Dictionary<(int, int, long), int>();
        for (var k = 0; k < images.Count; k++)
        {
            var img = images[k];
            var lensKey = (img.Width, img.Height, (long)Math.Round(img.HfovDeg * 1000));
            var line = PtoLine.Create('i', ("w", F(img.Width)), ("h", F(img.Height)), ("f", "0"));
            if (anchors.TryGetValue(lensKey, out var anchor))
            {
                var link = "=" + anchor.ToString(CultureInfo.InvariantCulture);
                foreach (var key in PtoProject.LensKeys)
                {
                    line.Set(key, link);
                }
            }
            else
            {
                anchors[lensKey] = k;
                line.Set("v", img.HfovDeg);
                foreach (var key in new[] { "Ra", "Rb", "Rc", "Rd", "Re", "a", "b", "c", "d", "e", "g", "t", "Vb", "Vc", "Vd", "Vx", "Vy" })
                {
                    line.Set(key, "0");
                }

                line.Set("Va", "1");
            }

            line.Set("Eev", "0");
            line.Set("Er", "1");
            line.Set("Eb", "1");
            line.Set("r", img.Roll);
            line.Set("p", img.Pitch);
            line.Set("y", img.Yaw);
            line.Set("TrX", "0");
            line.Set("TrY", "0");
            line.Set("TrZ", "0");
            line.Set("Tpy", "0");
            line.Set("Tpp", "0");
            line.Set("j", "0");
            line.Set("Vm", "5");
            line.SetText("n", img.FileName);
            lines.Add(line);
        }

        return PtoProject.Create(lines);
    }

    /// <summary>Gier relativ zum ersten Bild auf −180…180 gebracht.</summary>
    public static double RelativeYaw(double yaw, double reference)
    {
        var d = (yaw - reference) % 360;
        return d > 180 ? d - 360 : d < -180 ? d + 360 : d;
    }

    /// <summary>
    /// Zusammenhängende Bilder: Gruppe mit den meisten Bildern (bei Gleichstand die mit Bild 0) aus den Kontrollpunkten zwischen verschiedenen
    /// Bildern; Bilder ohne Verbindung fallen weg.
    /// </summary>
    public static IReadOnlyList<int> LargestConnectedGroup(PtoProject project)
    {
        var n = project.Images.Count;
        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        foreach (var cp in project.ControlPoints)
        {
            if (cp.Number("n") is { } a && cp.Number("N") is { } b && (int)a != (int)b && a >= 0 && b >= 0 && a < n && b < n && (cp.Number("t") ?? 0) == 0)
            {
                parent[Find((int)a)] = Find((int)b);
            }
        }

        return Enumerable.Range(0, n).GroupBy(Find)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Min())
            .First().OrderBy(i => i).ToList();
    }

    /// <summary>Kontrollpunkte zwischen verschiedenen Bildern.</summary>
    public static int CountControlPoints(PtoProject project)
        => project.ControlPoints.Count(c => c.Number("n") != c.Number("N") && (c.Number("t") ?? 0) == 0);

    /// <summary>Restfehler der Kontrollpunkte aus der Ausgabe von <c>checkpto</c> (Pixel der Projekt-Bilder).</summary>
    public static (double Mean, double Std, double Max)? ParseCheckpto(string output)
    {
        double? Read(string label)
        {
            var m = Regex.Match(output, label + @"\s*:\s*([-+0-9.eE]+)", RegexOptions.CultureInvariant);
            return m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
        }

        return Read("Mean error") is { } mean ? (mean, Read("Standard deviation") ?? 0, Read("Maximum") ?? mean) : null;
    }

    /// <summary>Leinwand aus der <c>p</c>-Zeile eines von <c>pano_modify</c> geschriebenen Projekts.</summary>
    public static HuginCanvas ReadCanvas(PtoProject project)
    {
        var p = project.Panorama;
        var w = (int)(p.Number("w") ?? 0);
        var h = (int)(p.Number("h") ?? 0);
        var f = (int)(p.Number("f") ?? Equirectangular);
        var v = p.Number("v") ?? 360;
        int left = 0, top = 0, right = w, bottom = h;
        if (p.Get("S") is { } s && s.Split(',') is { Length: 4 } parts
            && parts.Select(x => int.TryParse(x, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : -1).ToArray() is [>= 0 and var l, >= 0 and var r, >= 0 and var t, >= 0 and var b]
            && r > l && b > t)
        {
            (left, right, top, bottom) = (l, Math.Min(r, w), t, Math.Min(b, h));
        }

        var wraps = f is Equirectangular or Cylindrical && v >= 359.9;
        return new HuginCanvas(f, v, w, h, left, top, right - left, bottom - top, wraps);
    }

    /// <summary>Pixel je Radiant in der Bildmitte der Leinwand (für Ausdehnung und Begrenzungen).</summary>
    public static double PixelsPerRadian(HuginCanvas canvas, int canvasWidth)
        => canvas.Projection == Rectilinear
            ? canvasWidth / 2.0 / Math.Tan(Math.Min(179, canvas.HfovDeg) * Math.PI / 360)
            : canvasWidth / (canvas.HfovDeg * Math.PI / 180);

    /// <summary>
    /// Mittlere Ausdehnung eines Einzelbilds quer zum Schwenk auf der Leinwand (Pixel bei <paramref name="canvasWidth"/>): Höhe, beim
    /// senkrechten Schwenk Breite.
    /// </summary>
    public static double ImageExtent(PtoProject project, HuginCanvas canvas, int canvasWidth)
    {
        var r = PixelsPerRadian(canvas, canvasWidth);
        var images = project.Images;
        var extents = new List<double>();
        for (var k = 0; k < images.Count; k++)
        {
            var hfov = project.Resolved(k, "v") ?? 50;
            var w = (int)(images[k].Number("w") ?? 1);
            var h = (int)(images[k].Number("h") ?? 1);
            var across = canvas.Projection == TransverseMercator ? hfov : VfovOf(hfov, w, h);
            var half = across * Math.PI / 360;
            extents.Add(canvas.Projection switch
            {
                Cylindrical or Rectilinear => 2 * r * Math.Tan(Math.Min(half, 1.45)),
                _ => 2 * r * half,
            });
        }

        extents.Sort();
        return extents.Count == 0 ? 1 : extents[extents.Count / 2];
    }

    /// <summary>
    /// Vorschlag der Aufnahmeart aus der optimierten Lage (wie <c>PanoComposer.Suggest</c> der eigenen Kette): mit Gimbal aus den Winkeln der
    /// Drohne, sonst aus Gier- und Neigungsspanne der Bildmitten plus Bildwinkel; Begründung als Code für „Warum dieser Vorschlag“.
    /// </summary>
    public static WireProjection Suggest(PtoProject project, IReadOnlyList<(double Yaw, double Pitch)>? gimbal, out string reason, out bool is360)
    {
        var images = project.Images;
        var yaws = images.Select(i => i.Number("y") ?? 0).ToList();
        var pitches = images.Select(i => i.Number("p") ?? 0).ToList();
        var hfovs = Enumerable.Range(0, images.Count).Select(k => project.Resolved(k, "v") ?? 50).OrderBy(v => v).ToList();
        var vfovs = Enumerable.Range(0, images.Count).Select(k => VfovOf(project.Resolved(k, "v") ?? 50, (int)(images[k].Number("w") ?? 1), (int)(images[k].Number("h") ?? 1))).OrderBy(v => v).ToList();
        var hFov = hfovs[hfovs.Count / 2];
        var vFov = vfovs[vfovs.Count / 2];
        var yawSpan = CircularSpan(yaws);
        is360 = yawSpan + hFov >= 359;
        if (gimbal is { Count: > 0 } g && g.Count == images.Count)
        {
            reason = "gimbal";
            var gy = CircularSpan(g.Select(x => x.Yaw).ToList());
            var gp = g.Select(x => x.Pitch).ToList();
            if (gy >= 300 && gp.Min() <= -70)
            {
                return WireProjection.Spherical360;
            }

            if (gy is >= 120 and < 300)
            {
                return WireProjection.Cylindrical;
            }

            if (gy < 15 && gp.Max() - gp.Min() >= 30)
            {
                return WireProjection.Vertical;
            }

            return gy >= 300 ? WireProjection.Cylindrical : WireProjection.Perspective;
        }

        var hSpan = Math.Min(360, yawSpan + hFov);
        var vSpan = pitches.Max() - pitches.Min() + vFov;
        var top = pitches.Max() + vFov / 2;
        var bottom = pitches.Min() - vFov / 2;
        if (is360)
        {
            var rows = CountRows(pitches, vFov);
            if (rows <= 1 && top <= 45 && bottom >= -45)
            {
                reason = "full-turn-flat";
                return WireProjection.Cylindrical;
            }

            reason = "full-turn:" + rows.ToString(CultureInfo.InvariantCulture);
            return WireProjection.Spherical360;
        }

        if (vSpan > 1.3 * hSpan && hSpan < 80)
        {
            reason = "vertical";
            return WireProjection.Vertical;
        }

        if (hSpan > 100 || vSpan > 100)
        {
            reason = "wide:" + Math.Round(Math.Max(hSpan, vSpan)).ToString(CultureInfo.InvariantCulture);
            return WireProjection.Cylindrical;
        }

        reason = "narrow";
        return WireProjection.Perspective;
    }

    /// <summary>Reihen: Neigungen, die weiter als ein halber Bildwinkel auseinanderliegen.</summary>
    internal static int CountRows(IReadOnlyList<double> pitches, double vFov)
    {
        var sorted = pitches.OrderBy(p => p).ToList();
        var rows = sorted.Count == 0 ? 0 : 1;
        for (var i = 1; i < sorted.Count; i++)
        {
            if (sorted[i] - sorted[i - 1] > vFov / 2)
            {
                rows++;
            }
        }

        return rows;
    }

    /// <summary>Kleinster Bogen, der alle Winkel enthält (Grad).</summary>
    internal static double CircularSpan(IReadOnlyList<double> angles)
    {
        if (angles.Count == 0)
        {
            return 0;
        }

        var a = angles.Select(v => ((v % 360) + 360) % 360).OrderBy(v => v).ToList();
        var maxGap = 360 - a[^1] + a[0];
        for (var i = 1; i < a.Count; i++)
        {
            maxGap = Math.Max(maxGap, a[i] - a[i - 1]);
        }

        return 360 - maxGap;
    }

    private static string F(double v) => PtoLine.Format(v);
}
