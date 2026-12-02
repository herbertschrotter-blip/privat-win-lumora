using Microsoft.Win32.SafeHandles;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Protocol.Raw;

namespace Lumora.Imaging.Worker.Raw;

/// <summary>
/// Gemeinsame Entwicklung einer DNG-Serie (ADR-0078 Stufe 3): Weißabgleich = Median der Kamera-Neutrale aller DNG (sonst bekäme jedes
/// Bild seine eigene Farbe), Belichtung je Bild nach EXIF gegenüber dem Median (falls die Kamera unterschiedlich belichtet hat) und eine
/// gemeinsame Belichtung der Serie aus einer Stichprobe der Rohwerte (jede 16. Zeile und Spalte): Median des größten Kanals nach
/// Weißabgleich und Farbmatrix auf 0,10 linear (≈ 89/255 nach Gamma), begrenzt auf 0,7…3 — die Lichter fängt die Schulter (Spike 20).
/// </summary>
internal static class RawSeries
{
    /// <summary>Zielwert des Medians des größten Kanals (linear).</summary>
    internal const double TargetMedian = 0.10;

    /// <param name="sources">(Stelle in der Auswahl, Kopf, Pfad) aller DNG, die selbst entwickelt werden.</param>
    public static RawDevelopSpec Plan(IReadOnlyList<(int Index, DngHeader Header, string Path)> sources, CancellationToken ct)
    {
        if (sources.Count == 0)
        {
            throw new ArgumentException("Keine DNG-Quellen.", nameof(sources));
        }

        var neutrals = sources.Select(s => NeutralOf(s.Header)).ToList();
        double Median(IEnumerable<double> values)
        {
            var v = values.OrderBy(x => x).ToArray();
            return v[v.Length / 2];
        }

        var neutral = new[] { Median(neutrals.Select(n => n[0] / n[1])), 1.0, Median(neutrals.Select(n => n[2] / n[1])) };
        // verschiedene Kameramodelle (Drohne und Handy): Neutrale sind nicht vergleichbar — Median des Weißpunkts (xy), je Bild zurückgerechnet
        double[]? whiteXy = null;
        if (sources.Select(s => (s.Header.Make ?? string.Empty, s.Header.Model ?? string.Empty)).Distinct().Count() > 1)
        {
            var xy = sources.Select((s, i) => DngColor.NeutralToXy(s.Header, neutrals[i])).ToList();
            whiteXy = [Median(xy.Select(p => p.X)), Median(xy.Select(p => p.Y))];
        }

        // EXIF-Belichtung je Bild relativ zum Median (Zeit · ISO / Blende²)
        var ev = sources.Select(s => s.Header.ExposureTime is { } t && s.Header.FNumber is { } f && f > 0 ? t * (s.Header.Iso ?? 100) / (f * f) : double.NaN).ToArray();
        var known = ev.Where(double.IsFinite).OrderBy(x => x).ToArray();
        var median = known.Length > 0 ? known[known.Length / 2] : double.NaN;
        var perSource = sources.Select((s, i) => new RawSourceExposure(s.Index, double.IsFinite(ev[i]) && double.IsFinite(median) && ev[i] > 0 ? Math.Clamp(median / ev[i], 0.125, 8) : 1)).ToList();

        // gemeinsame Belichtung aus einer Stichprobe der Rohwerte
        var samples = new List<float>();
        var locker = new Lock();
        Parallel.For(0, sources.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, WorkerThreads.Count), CancellationToken = ct }, i =>
        {
            var s = sources[i];
            var local = Sample(s.Header, s.Path, NeutralFor(s.Header, neutral, whiteXy), perSource[i].Factor * Math.Pow(2, s.Header.BaselineExposure), ct);
            lock (locker)
            {
                samples.AddRange(local);
            }
        });
        samples.Sort();
        var exposure = 1.0;
        if (samples.Count > 100)
        {
            var p50 = samples[samples.Count / 2];
            exposure = p50 > 1e-6 ? Math.Clamp(TargetMedian / p50, 0.7, 3) : 1;
        }

        return new RawDevelopSpec { Neutral = neutral, WhiteXy = whiteXy, Exposure = exposure, PerSource = perSource };
    }

    /// <summary>Neutral für ein Bild: aus dem gemeinsamen Weißpunkt (mehrere Kameramodelle), sonst das gemeinsame Neutral.</summary>
    internal static double[] NeutralFor(DngHeader h, double[] neutral, double[]? whiteXy)
    {
        if (whiteXy is not { Length: 2 })
        {
            return neutral;
        }

        var n = DngColor.NeutralFromXy(h, (whiteXy[0], whiteXy[1]));
        return n.Length == 3 && n.All(v => v > 0) ? [n[0] / n[1], 1, n[2] / n[1]] : neutral;
    }

    /// <summary>Kamera-Neutral der Datei (aus AsShotNeutral bzw. aus dem Weißpunkt xy), Grün = 1.</summary>
    internal static double[] NeutralOf(DngHeader h)
    {
        double[] n;
        if (h.AsShotNeutral is { Length: 3 } a && a.All(v => v > 0))
        {
            n = a;
        }
        else if (h.AsShotWhiteXy is { Length: 2 } xy)
        {
            n = DngColor.NeutralFromXy(h, (xy[0], xy[1]));
        }
        else
        {
            n = [1, 1, 1];
        }

        return [n[0] / n[1], 1, n[2] / n[1]];
    }

    /// <summary>Größter sRGB-Kanal (linear, vor Belichtung) je 2 × 2-Feld in jeder 16. Zeile/Spalte.</summary>
    private static List<float> Sample(DngHeader h, string path, double[] neutral, double factor, CancellationToken ct)
    {
        var result = new List<float>(4096);
        var conversion = DngColor.ForNeutral(h, neutral);
        var toSrgb = DngColor.ProPhotoToSrgb * conversion.CameraToProPhoto;
        double[] mul = [1 / neutral[0], 1, 1 / neutral[2]];
        int top = h.ActiveArea.Length == 4 ? h.ActiveArea[0] : 0;
        int left = h.ActiveArea.Length == 4 ? h.ActiveArea[1] : 0;
        int w = h.ActiveWidth, hh = h.ActiveHeight;
        var bps = h.BitsPerSample / 8;
        var white = h.WhiteLevel.Length > 0 ? h.WhiteLevel[0] : (1 << h.BitsPerSample) - 1;
        var black = h.BlackLevel.Length > 0 ? h.BlackLevel.Average() : 0;
        var lin = h.Linearization;
        using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
        var length = RandomAccess.GetLength(handle);
        var rows = new byte[2][];
        rows[0] = new byte[(long)w * bps];
        rows[1] = new byte[(long)w * bps];
        for (var y = 0; y + 1 < hh; y += 16)
        {
            ct.ThrowIfCancellationRequested();
            for (var d = 0; d < 2; d++)
            {
                if (!ReadActiveRow(h, handle, length, y + d + top, left, bps, rows[d]))
                {
                    return result;
                }
            }

            for (var x = 0; x + 1 < w; x += 16)
            {
                double r = 0, g = 0, b = 0;
                for (var dy = 0; dy < 2; dy++)
                {
                    for (var dx = 0; dx < 2; dx++)
                    {
                        var raw = Value(rows[dy], x + dx, bps, h.LittleEndian);
                        if (lin is { Length: > 1 })
                        {
                            raw = lin[Math.Min(raw, lin.Length - 1)];
                        }

                        var v = Math.Max(0, (raw - black) / Math.Max(1, white - black));
                        switch (h.CfaPattern[((y + dy) & 1) * 2 + ((x + dx) & 1)])
                        {
                            case 0: r = v; break;
                            case 1: g += v / 2; break;
                            default: b = v; break;
                        }
                    }
                }

                var (sr, sg, sb) = toSrgb.Apply(r * mul[0], g, b * mul[2]);
                result.Add((float)(Math.Max(sr, Math.Max(sg, sb)) * factor));
            }
        }

        return result;
    }

    private static bool ReadActiveRow(DngHeader h, SafeFileHandle handle, long length, int rawRow, int left, int bps, byte[] buffer)
    {
        long offset;
        if (h.TileWidth > 0 && h.TileLength > 0)
        {
            // gekachelt: Stichprobe aus den Kacheln dieser Zeile zusammensetzen
            int tw = h.TileWidth, tl = h.TileLength, across = (h.RawWidth + tw - 1) / tw;
            var ty = rawRow / tl;
            var pos = 0;
            for (var x = left; x < left + buffer.Length / bps;)
            {
                var tx = x / tw;
                var index = ty * across + tx;
                if (index >= h.TileOffsets.Length)
                {
                    return false;
                }

                var count = Math.Min((tx + 1) * tw, left + buffer.Length / bps) - x;
                offset = h.TileOffsets[index] + ((long)(rawRow - ty * tl) * tw + (x - tx * tw)) * bps;
                if (offset + count * bps > length)
                {
                    return false;
                }

                RandomAccess.Read(handle, buffer.AsSpan(pos, count * bps), offset);
                pos += count * bps;
                x += count;
            }

            return true;
        }

        var rps = Math.Max(1, h.RowsPerStrip);
        var strip = rawRow / rps;
        if (strip >= h.StripOffsets.Length)
        {
            return false;
        }

        offset = h.StripOffsets[strip] + (rawRow - strip * rps) * (long)h.RawWidth * bps + (long)left * bps;
        if (offset + buffer.Length > length)
        {
            return false;
        }

        RandomAccess.Read(handle, buffer, offset);
        return true;
    }

    private static int Value(byte[] row, int x, int bps, bool little)
        => bps == 1 ? row[x] : little ? row[2 * x] | row[2 * x + 1] << 8 : row[2 * x] << 8 | row[2 * x + 1];
}
