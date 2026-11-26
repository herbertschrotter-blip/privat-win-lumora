using System.Globalization;
using Lumora.Domain.Enums;
using Lumora.Imaging.Protocol;
using Lumora.Services.Metadata;

namespace Lumora.Imaging.Series;

/// <summary>
/// Arten und Vorschläge (ADR-0078 Punkt 4, <c>SeriesClassifier</c>): bewertet einen Lauf aus Stufe A mit den Aufnahmeangaben aus
/// Stufe B und — bei Handserien ohne Gimbal — der Bildprüfung aus Stufe C. Rein (keine Datei, kein Katalog); Gründe als Codes.
/// Sicherheit: DJI + Gimbal (≥ 80 % des Laufs) 0,95, DJI nach Bildzahl 0,8 (unbekannte Zahl bzw. Gimbal nur für einen Teil 0,6,
/// „Automatisch“), Panorama aus der Hand 0,6–0,8,
/// Belichtungsreihe 0,8–0,9, Serienbild 0,8 (ohne Bildprüfung 0,6), Fokusreihe 0,75, Intervall 0,8; Fotos nur in OneDrive bzw.
/// auf nicht erreichbaren Laufwerken senken sie um 0,1. Unter <see cref="SeriesLimits.StoreThreshold"/> wird nichts gespeichert —
/// außer DJI-Ordnern, die immer Kandidat sind.
/// </summary>
public static class SeriesClassifier
{
    /// <summary>Gleiche Gimbal-Stellung (Grad) für die Panorama-Belichtungsreihe.</summary>
    private const double SamePositionDegrees = 2.0;

    public static DetectedSeries? Classify(SeriesRun run, IReadOnlyList<OverlapMeasurement?>? pairs, SeriesSettings settings)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(settings);
        if (run.Photos.Count < 2)
        {
            return null;
        }

        var result = run.Kind switch
        {
            SeriesRunKind.DjiFolder => Dji(run, settings),
            SeriesRunKind.Interval => Interval(run, settings),
            _ => Hand(run, pairs, settings),
        };
        if (result is null)
        {
            return null;
        }

        var floor = run.Kind == SeriesRunKind.DjiFolder ? SeriesLimits.StoreThreshold : 0;
        var confidence = Math.Round(Math.Clamp(result.Confidence, floor, 1), 2);
        return confidence < SeriesLimits.StoreThreshold || !settings.Detects(result.Kind) ? null : result with { Confidence = confidence };
    }

    // ------------------------------------------------------------------ DJI-Ordner

    private static DetectedSeries? Dji(SeriesRun run, SeriesSettings settings)
    {
        // Kopien derselben Aufnahme (gleiche Sekunde, gleiche Gimbal-Stellung und Belichtung, z. B. umbenannt kopiert) nur einmal
        var photos = WithoutCopies(run.Photos, out var copies);
        var n = photos.Count;
        var reasons = Common(run with { Photos = photos });
        reasons.Insert(0, SeriesReasons.DjiFolder);
        if (copies > 0)
        {
            reasons.Add(SeriesReasons.With(SeriesReasons.Copies, copies));
        }

        var withGimbal = photos.Where(p => p.Details is { HasGimbal: true }).ToList();
        var gimbals = withGimbal.Select(p => Gimbal(p.Details!.Value)).ToList();
        double confidence;
        PanoramaProjection projection;
        var kind = SeriesKind.Panorama;
        var method = MergeMethod.Panorama;
        IReadOnlyList<DetectedSeriesItem> items;

        // Aufnahmeart aus dem Gimbal nur, wenn er für ≥ 80 % der Fotos DES LAUFS bekannt ist (Nachtrag 0.5.54; vorher: der lokalen) —
        // 20 gelesene von 26 sagen über die fehlenden Reihen nichts
        if (gimbals.Count >= 2 && gimbals.Count >= 0.8 * n)
        {
            var bracket = settings.Detects(SeriesKind.PanoramaBracket) ? BracketCycle(withGimbal) : null;
            var tops = PanoramaLayoutGuesser.RowTops(gimbals.Select(g => g.Pitch));
            reasons.Add(SeriesReasons.Gimbal);
            if (bracket is { } cycle)
            {
                // je Stellung ein Vertreter für die Aufnahmeart
                var positions = withGimbal.Chunk(cycle.Size).Select(c => Gimbal(c[0].Details!.Value)).ToList();
                projection = PanoramaLayoutGuesser.FromGimbal(positions);
                kind = SeriesKind.PanoramaBracket;
                method = MergeMethod.HdrPanorama;
                confidence = 0.9;
                reasons.Add(SeriesReasons.With(SeriesReasons.Brackets, $"{cycle.Positions}x{cycle.Size}"));
                AddGimbalReasons(reasons, positions);
            }
            else
            {
                projection = PanoramaLayoutGuesser.FromGimbal(gimbals);
                confidence = 0.95;
                AddGimbalReasons(reasons, gimbals);
            }

            items = photos.Select(p => new DetectedSeriesItem(p.FileId, p.Time,
                p.Details is { HasGimbal: true } d ? PanoramaLayoutGuesser.Role(Gimbal(d), tops) : null)).ToList();
        }
        else
        {
            // Gimbal nur für einen Teil bekannt: „Automatisch“ (weder die Winkel des Teils noch die Bildzahl sind sicher); ganz ohne
            // Gimbal (alles nur online bzw. ohne XMP) wie bisher nach Bildzahl
            projection = gimbals.Count > 0 ? PanoramaProjection.Auto : PanoramaLayoutGuesser.ByDjiCount(n);
            confidence = projection == PanoramaProjection.Auto ? 0.6 : 0.8;
            items = photos.Select(p => new DetectedSeriesItem(p.FileId, p.Time)).ToList();
        }

        if (projection == PanoramaProjection.Auto)
        {
            reasons.Add(SeriesReasons.NoSuggestion);
        }

        confidence -= Penalty(photos, reasons);
        return new DetectedSeries(kind, method, projection, confidence, reasons, items, run.Camera);
    }

    /// <summary>Kopien einer Gimbal-Aufnahme (gleiche Sekunde, Stellung und Belichtungszeit) weglassen; die kleinste FileId bleibt.</summary>
    internal static List<SeriesPhoto> WithoutCopies(IReadOnlyList<SeriesPhoto> photos, out int copies)
    {
        var kept = new List<SeriesPhoto>(photos.Count);
        var seen = new HashSet<(DateTime?, double, double, double?)>();
        copies = 0;
        foreach (var p in photos.OrderBy(p => p.FileId))
        {
            if (p.Details is { HasGimbal: true } d && p.CapturedAt is not null
                && !seen.Add((p.CapturedAt, Math.Round(d.GimbalYaw!.Value, 2), Math.Round(d.GimbalPitch!.Value, 2), d.ExposureTime)))
            {
                copies++;
                continue;
            }

            kept.Add(p);
        }

        return copies == 0 ? photos.ToList() : SeriesDetector.Order(kept);
    }

    private static void AddGimbalReasons(List<string> reasons, IReadOnlyCollection<DjiGimbal> gimbals)
    {
        var rows = PanoramaLayoutGuesser.Rows(gimbals.Select(g => g.Pitch));
        reasons.Add(SeriesReasons.With(SeriesReasons.GimbalRows, string.Join("-", rows)));
        reasons.Add(SeriesReasons.With(SeriesReasons.YawSpan, Math.Round(PanoramaLayoutGuesser.CircularSpan(gimbals.Select(g => g.Yaw)))));
        reasons.Add(SeriesReasons.With(SeriesReasons.PitchMin, Math.Round(gimbals.Min(g => g.Pitch))));
    }

    /// <summary>
    /// Wiederkehrende Gimbal-Stellungen mit 3, 5 oder 7 Belichtungen je Stellung (Panorama-Belichtungsreihe), sonst null.
    /// </summary>
    internal static (int Size, int Positions)? BracketCycle(IReadOnlyList<SeriesPhoto> withGimbal)
    {
        if (withGimbal.Count < 6)
        {
            return null;
        }

        var sizes = new List<int>();
        var last = Gimbal(withGimbal[0].Details!.Value);
        var size = 1;
        for (var i = 1; i < withGimbal.Count; i++)
        {
            var g = Gimbal(withGimbal[i].Details!.Value);
            if (SamePosition(last, g))
            {
                size++;
            }
            else
            {
                sizes.Add(size);
                size = 1;
            }

            last = g;
        }

        sizes.Add(size);
        var cycle = sizes.GroupBy(s => s).OrderByDescending(g => g.Count()).First().Key;
        return cycle is 3 or 5 or 7 && sizes.Count >= 2 && sizes.Count(s => s == cycle) >= 0.8 * sizes.Count && withGimbal.Count % cycle == 0
            ? (cycle, withGimbal.Count / cycle)
            : null;
    }

    private static bool SamePosition(DjiGimbal a, DjiGimbal b)
    {
        var dyaw = Math.Abs(((a.Yaw - b.Yaw + 540) % 360) - 180);
        return dyaw <= SamePositionDegrees && Math.Abs(a.Pitch - b.Pitch) <= SamePositionDegrees;
    }

    private static DjiGimbal Gimbal(CaptureDetails d) => new(d.GimbalYaw!.Value, d.GimbalPitch!.Value, d.GimbalRoll, d.FlightYaw);

    // ------------------------------------------------------------------ Intervall

    private static DetectedSeries? Interval(SeriesRun run, SeriesSettings settings)
    {
        if (!settings.Detects(SeriesKind.Interval))
        {
            return null;
        }

        var reasons = Common(run);
        var gaps = Gaps(run.Photos);
        reasons.Add(SeriesReasons.With(SeriesReasons.Interval, Math.Round(SeriesDetector.Median(gaps), 1)));
        var confidence = 0.8 - Penalty(run.Photos, reasons);
        return new DetectedSeries(SeriesKind.Interval, MergeMethod.Timelapse, null, confidence, reasons, Items(run.Photos), run.Camera);
    }

    // ------------------------------------------------------------------ Aus der Hand

    private static DetectedSeries? Hand(SeriesRun run, IReadOnlyList<OverlapMeasurement?>? pairs, SeriesSettings settings)
    {
        var photos = run.Photos;
        var n = photos.Count;
        var reasons = Common(run);
        var gaps = Gaps(photos);
        var maxGap = gaps.Count > 0 ? gaps.Max() : 0;
        // Sekunden-Genauigkeit des Katalogs: ohne Bruchteil der Sekunde (SubSec) bis knapp eine Sekunde Spielraum
        var burstGap = settings.BurstGapSeconds + (photos.All(p => p.Details?.SubSecMs is not null) ? 0 : 0.999);
        var details = photos.Where(p => p.Details is not null).Select(p => p.Details!.Value).ToList();
        var penalty = Penalty(photos, reasons);

        // Belichtungsreihe: automatische Reihe oder Stufen ≥ 0,7 EV bei gleicher Brennweite, Lücke ≤ Serienbild-Abstand
        if (settings.Detects(SeriesKind.ExposureBracket) && n <= SeriesLimits.BracketMaxPhotos && details.Count >= 0.8 * n && maxGap <= burstGap
            && SameFocal(details) && Bracket(photos) is { } bracket)
        {
            reasons.AddRange(bracket.Reasons);
            return new DetectedSeries(SeriesKind.ExposureBracket, MergeMethod.ExposureFusion, null, bracket.Confidence - penalty, reasons,
                photos.Select(p => new DetectedSeriesItem(p.FileId, p.Time, bracket.Roles.GetValueOrDefault(p.FileId))).ToList(), run.Camera);
        }

        // Fokusreihe: wandernder Fokusabstand bei gleicher Belichtung (nur wo die Kamera ihn liefert)
        if (settings.Detects(SeriesKind.FocusBracket) && details.Count >= 0.8 * n && FocusWalk(photos))
        {
            reasons.Add(SeriesReasons.FocusWalk);
            return new DetectedSeries(SeriesKind.FocusBracket, MergeMethod.FocusStack, null, 0.75 - penalty, reasons, Items(photos), run.Camera);
        }

        var sameSettings = SameExposure(details) && SameFocal(details);
        var expected = Math.Max(1, n - 1);
        var measured = pairs?.Where(p => p is { Unreadable: false }).Select(p => p!).ToList() ?? []; // unlesbare Vorschaubilder zählen als nicht geprüft
        if (measured.Count >= 0.6 * expected)
        {
            var matched = measured.Where(m => m.Matched).ToList();
            if (matched.Count >= 0.6 * expected)
            {
                var overlap = Median(matched.Select(m => m.Overlap));
                var shift = Median(matched.Select(m => Math.Max(Math.Abs(m.Dx), Math.Abs(m.Dy))));
                var zoom = Median(matched.Select(m => Math.Abs(m.Scale - 1)));
                reasons.Add(SeriesReasons.With(SeriesReasons.Overlap, Math.Round(overlap * 100)));
                if (zoom >= 0.1)
                {
                    reasons.Add(SeriesReasons.With(SeriesReasons.Motion, "zoom"));
                    return null; // Zoomfahrt: keine der Arten
                }

                if (overlap >= SeriesLimits.StandMinOverlap && shift <= 0.08)
                {
                    reasons.Add(SeriesReasons.With(SeriesReasons.Motion, "stand"));
                    return settings.Detects(SeriesKind.Burst) && maxGap <= burstGap && sameSettings
                        ? Burst(run, reasons, 0.8 - penalty)
                        : null;
                }

                var pan = matched.Where(m => m.Overlap is >= 0.10 and <= 0.85 && Math.Max(Math.Abs(m.Dx), Math.Abs(m.Dy)) >= 0.1).ToList();
                if (settings.Detects(SeriesKind.Panorama) && overlap is >= SeriesLimits.PanoramaMinOverlap and <= SeriesLimits.PanoramaMaxOverlap
                    && pan.Count >= 0.7 * matched.Count)
                {
                    var sumDx = matched.Sum(m => Math.Abs(m.Dx));
                    var sumDy = matched.Sum(m => Math.Abs(m.Dy));
                    var vertical = sumDy > 1.5 * sumDx;
                    var axisShare = pan.Count(m => vertical ? Math.Abs(m.Dy) >= Math.Abs(m.Dx) : Math.Abs(m.Dx) >= Math.Abs(m.Dy)) / (double)pan.Count;
                    var aspect = matched[0].HeightA > 0 ? matched[0].WidthA / (double)matched[0].HeightA : 1.5;
                    var focal = Median(details.Where(d => d.FocalLength35 is not null).Select(d => d.FocalLength35!.Value));
                    var (projection, sweep) = PanoramaLayoutGuesser.FromHandSweep(focal > 0 ? focal : null, aspect, sumDx, sumDy, run.Camera is not null);
                    reasons.Add(SeriesReasons.With(SeriesReasons.Motion, vertical ? "tilt" : "pan"));
                    if (projection == PanoramaProjection.Auto)
                    {
                        reasons.Add(SeriesReasons.NoSuggestion);
                    }
                    else if (sweep > 0)
                    {
                        reasons.Add(SeriesReasons.With("sweep", Math.Round(sweep)));
                    }

                    var confidence = 0.6 + (0.2 * Math.Clamp((axisShare - 0.6) / 0.4, 0, 1)) - penalty;
                    return new DetectedSeries(SeriesKind.Panorama, MergeMethod.Panorama, projection, confidence, reasons, Items(photos), run.Camera);
                }

                return null;
            }

            return null; // geprüft, aber die Fotos überlappen nicht: keine Serie
        }

        // ohne Bildprüfung: nur das sichere Serienbild (Lücke ≤ 2 s, gleiche Einstellungen), unter der Marken-Schwelle
        if (settings.Detects(SeriesKind.Burst) && maxGap <= burstGap && sameSettings)
        {
            reasons.Add(SeriesReasons.NoImageCheck);
            return Burst(run, reasons, 0.6 - penalty);
        }

        return null;
    }

    private static DetectedSeries Burst(SeriesRun run, List<string> reasons, double confidence)
    {
        var photos = run.Photos;
        var iso = Median(photos.Where(p => p.Details?.Iso is not null).Select(p => (double)p.Details!.Value.Iso!.Value));
        var duration = run.Duration?.TotalSeconds ?? 0;
        MergeMethod method;
        if (photos.All(p => p.Faces >= SeriesLimits.GroupShotMinFaces))
        {
            method = MergeMethod.GroupShot;
            reasons.Add(SeriesReasons.With(SeriesReasons.Faces, photos.Min(p => p.Faces)));
        }
        else if (iso >= SeriesLimits.DenoiseMinIso)
        {
            method = MergeMethod.Denoise;
            reasons.Add(SeriesReasons.With(SeriesReasons.Iso, Math.Round(iso)));
        }
        else if (photos.Count >= SeriesLimits.RemovePeopleMinPhotos && duration >= SeriesLimits.RemovePeopleMinSeconds)
        {
            method = MergeMethod.RemovePeople;
        }
        else
        {
            method = MergeMethod.Denoise;
        }

        return new DetectedSeries(SeriesKind.Burst, method, null, confidence, reasons, Items(photos), run.Camera);
    }

    private sealed record BracketInfo(double Confidence, List<string> Reasons, Dictionary<int, string> Roles);

    /// <summary>Belichtungsreihe: <c>ExposureMode</c> = 2 bei allen gelesenen oder ≥ 2 Stufen mit Abständen ≥ 0,7 EV.</summary>
    private static BracketInfo? Bracket(IReadOnlyList<SeriesPhoto> photos)
    {
        var levels = photos.Select(p => (p.FileId, Ev: p.Details is { } d ? Brightness(d) : null)).ToList();
        var known = levels.Where(l => l.Ev is not null).Select(l => (l.FileId, Ev: l.Ev!.Value)).ToList();
        var auto = photos.Where(p => p.Details is not null).All(p => p.Details!.Value.ExposureMode == 2);
        if (known.Count < 2 && !auto)
        {
            return null;
        }

        var distinct = new List<double>();
        foreach (var ev in known.Select(k => k.Ev).Order())
        {
            if (distinct.Count == 0 || ev - distinct[^1] >= 0.3)
            {
                distinct.Add(ev);
            }
        }

        var steps = distinct.Zip(distinct.Skip(1), (a, b) => b - a).ToList();
        var stepped = distinct.Count >= 2 && steps.All(s => s >= SeriesLimits.BracketMinStepEv);
        if (!auto && !stepped)
        {
            return null;
        }

        var reasons = new List<string>();
        if (auto)
        {
            reasons.Add(SeriesReasons.AutoBracket);
        }

        if (distinct.Count >= 2)
        {
            reasons.Add(SeriesReasons.With(SeriesReasons.EvSteps, distinct.Count));
            reasons.Add(SeriesReasons.With(SeriesReasons.EvRange, Math.Round(distinct[^1] - distinct[0], 1).ToString("0.0", CultureInfo.InvariantCulture)));
        }

        var median = known.Count > 0 ? Median(known.Select(k => k.Ev)) : 0;
        var roles = known.ToDictionary(k => k.FileId, k => string.Create(CultureInfo.InvariantCulture, $"ev:{k.Ev - median:+0.0;-0.0;0.0}"));
        return new BracketInfo(auto ? 0.9 : 0.8, reasons, roles);
    }

    /// <summary>Helligkeit der Belichtung in EV (größer = heller): log2(Zeit) + log2(ISO/100) − 2·log2(Blende); sonst die Korrektur.</summary>
    internal static double? Brightness(CaptureDetails d)
    {
        if (d.ExposureTime is > 0 && d.FNumber is > 0)
        {
            var iso = d.Iso is > 0 ? d.Iso.Value : 100;
            return Math.Log2(d.ExposureTime.Value) + Math.Log2(iso / 100.0) - (2 * Math.Log2(d.FNumber.Value));
        }

        return d.ExposureBias;
    }

    private static bool SameExposure(IReadOnlyList<CaptureDetails> details)
    {
        var evs = details.Select(Brightness).Where(e => e is not null).Select(e => e!.Value).ToList();
        return evs.Count < 2 || evs.Max() - evs.Min() < 0.5;
    }

    private static bool SameFocal(IReadOnlyList<CaptureDetails> details)
    {
        var focals = details.Where(d => d.FocalLength35 is not null).Select(d => d.FocalLength35!.Value).ToList();
        return focals.Count < 2 || focals.Max() <= focals.Min() * 1.05;
    }

    /// <summary>Fokusabstand wandert gleichsinnig um ≥ 20 % bei gleicher Belichtung.</summary>
    private static bool FocusWalk(IReadOnlyList<SeriesPhoto> photos)
    {
        var distances = photos.Select(p => p.Details?.FocusDistance).ToList();
        if (distances.Count(d => d is not null) < Math.Max(3, 0.8 * photos.Count))
        {
            return false;
        }

        var known = distances.Where(d => d is not null).Select(d => d!.Value).ToList();
        var details = photos.Where(p => p.Details is not null).Select(p => p.Details!.Value).ToList();
        if (!SameExposure(details) || known.Max() < known.Min() * 1.2)
        {
            return false;
        }

        var diffs = known.Zip(known.Skip(1), (a, b) => b - a).Where(d => Math.Abs(d) > 1e-6).ToList();
        return diffs.Count >= 2 && (diffs.All(d => d > 0) || diffs.All(d => d < 0));
    }

    // ------------------------------------------------------------------ Gemeinsam

    private static List<string> Common(SeriesRun run)
    {
        var reasons = new List<string> { SeriesReasons.With(SeriesReasons.Count, run.Photos.Count) };
        if (run.Duration is { } duration)
        {
            reasons.Add(SeriesReasons.With(SeriesReasons.Duration, Math.Round(duration.TotalSeconds)));
        }

        if (run.Camera is not null)
        {
            reasons.Add(SeriesReasons.SameCamera);
        }

        return reasons;
    }

    /// <summary>Fotos nur in OneDrive bzw. nicht erreichbar: Grund und 0,1 weniger Sicherheit.</summary>
    private static double Penalty(IReadOnlyList<SeriesPhoto> photos, List<string> reasons)
    {
        var online = photos.Count(p => p.Access == SeriesPhotoAccess.OnlineOnly);
        var unreachable = photos.Count(p => p.Access == SeriesPhotoAccess.Unreachable);
        if (online > 0)
        {
            reasons.Add(SeriesReasons.With(SeriesReasons.OnlineOnly, online));
        }

        if (unreachable > 0)
        {
            reasons.Add(SeriesReasons.With(SeriesReasons.Unreachable, unreachable));
        }

        return online + unreachable > 0 ? 0.1 : 0;
    }

    private static List<DetectedSeriesItem> Items(IReadOnlyList<SeriesPhoto> photos) => photos.Select(p => new DetectedSeriesItem(p.FileId, p.Time)).ToList();

    private static List<double> Gaps(IReadOnlyList<SeriesPhoto> photos)
    {
        var gaps = new List<double>();
        for (var i = 1; i < photos.Count; i++)
        {
            if (photos[i].Time is { } b && photos[i - 1].Time is { } a)
            {
                gaps.Add((b - a).TotalSeconds);
            }
        }

        return gaps;
    }

    private static double Median(IEnumerable<double> values) => SeriesDetector.Median(values.ToList());
}
