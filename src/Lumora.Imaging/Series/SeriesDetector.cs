namespace Lumora.Imaging.Series;

/// <summary>
/// Stufe A der Serien-Erkennung (ADR-0078 Punkt 4): aus den Katalogzeilen EINES Ordners die Kandidaten — rein, ohne Dateizugriff,
/// deshalb auch für OneDrive-Platzhalter. DJI-Panorama-Ordner sind immer Kandidat und werden vor der Kamera-Gruppierung geprüft
/// (Drohnen-Fotos und Fotos ohne Kamera ein Lauf, Nachtrag 0.5.54); danach je Kamera (EXIF, nie XMP) nach Aufnahmezeit Intervalle
/// (≥ 20 Fotos in gleichmäßigem Abstand), dann enge Läufe (Lücke ≤ max(3 s; 2,5 × Median) und ≤ Panorama-Abstand, höchstens 10 min, mindestens <see cref="SeriesSettings.MinPhotos"/>). RAW-Geschwister eines JPEG zählen nicht doppelt; breite
/// Dateien (Seitenverhältnis ≥ 2 : 1 bzw. ≥ 1,5 × die Pixel der übrigen) sind keine Quelle, sondern womöglich ein schon
/// vorhandenes Ergebnis (<see cref="SeriesStageA.Wide"/>).
/// </summary>
public static class SeriesDetector
{
    public static SeriesStageA FindRuns(string? folderName, IReadOnlyList<SeriesPhoto> photos, SeriesSettings settings)
    {
        ArgumentNullException.ThrowIfNull(photos);
        ArgumentNullException.ThrowIfNull(settings);
        var runs = new List<SeriesRun>();
        var wide = new List<SeriesPhoto>();
        var deduped = WithoutRawSiblings(photos);

        // DJI-Ordner VOR der Kamera-Gruppierung (Nachtrag 0.5.54): Fotos ohne Kamera (OneDrive-Platzhalter, noch nicht gelesen) gehören
        // mit der Drohnen-Gruppe zu EINEM Lauf — sonst zerfällt ein teils nur online liegender Ordner in zwei Panoramen
        // (alle Drohnen-Kameras eines Ordners zusammen: die Drohne legt je Panorama einen eigenen Ordner an)
        if (DjiPanoramaFolderRule.IsDjiFolderName(folderName) && DjiPanoramaFolderRule.SelectRun(deduped) is { } dji)
        {
            var (djiSources, djiWide) = SplitWide(dji);
            var ordered = Order(djiSources);
            if (ordered.Count >= 2)
            {
                runs.Add(new SeriesRun(SeriesRunKind.DjiFolder, ordered));
                wide.AddRange(djiWide);
                var taken = dji.Select(p => p.FileId).ToHashSet();
                deduped = deduped.Where(p => !taken.Contains(p.FileId)).ToList();
            }

            // sonst (weniger als zwei Quellen) bleiben die Fotos in der normalen Erkennung
        }

        var groups = deduped.GroupBy(p => p.Camera?.Trim(), StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var group in groups)
        {
            var (sources, outliers) = SplitWide(group.ToList());
            wide.AddRange(outliers);
            var ordered = Order(sources);
            if (group.Key is null)
            {
                // ohne Kamera im EXIF (Bildschirmfotos, Messenger, Exporte, Scans): „gleiche Kamera“ ist nicht prüfbar — keine Zeitläufe
                // (gemessen: sonst Dutzende Kopien mit derselben Sekunde als „Serienbild“); über die freie Auswahl geht es weiterhin
                continue;
            }

            var timed = ordered.Where(p => p.Time is not null).ToList();
            var rest = new List<SeriesPhoto>(timed.Count);
            foreach (var part in Intervals(timed))
            {
                if (part.IsInterval)
                {
                    runs.Add(new SeriesRun(SeriesRunKind.Interval, part.Photos));
                }
                else
                {
                    rest.AddRange(part.Photos);
                }
            }

            runs.AddRange(TightRuns(rest, settings));
        }

        return new SeriesStageA(runs, wide);
    }

    /// <summary>Nach Aufnahmezeit (ohne Zeit hinten), dann Name.</summary>
    public static List<SeriesPhoto> Order(IEnumerable<SeriesPhoto> photos)
        => photos.OrderBy(p => p.Time is null ? 1 : 0).ThenBy(p => p.Time).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.FileId).ToList();

    /// <summary>RAW mit JPEG/HEIC-Geschwister gleichen Namens: nur das Geschwister zählt (Stufe 1 rechnet ohnehin mit ihm).</summary>
    internal static List<SeriesPhoto> WithoutRawSiblings(IReadOnlyList<SeriesPhoto> photos)
    {
        var nonRawStems = new HashSet<string>(photos.Where(p => !p.IsRaw).Select(p => p.Stem), StringComparer.OrdinalIgnoreCase);
        return photos.Where(p => !p.IsRaw || !nonRawStems.Contains(p.Stem)).ToList();
    }

    /// <summary>
    /// Breite Dateien einer Kamera-Gruppe: Seitenverhältnis ≥ 2 : 1, solange die übrigen schmaler sind, oder ≥ 1,5 × die
    /// Median-Pixel der übrigen (nur gegen Nicht-RAW: der Katalog kennt bei DNG nur die eingebettete Vorschau).
    /// </summary>
    internal static (List<SeriesPhoto> Sources, List<SeriesPhoto> Wide) SplitWide(List<SeriesPhoto> group)
    {
        if (group.Count < 3)
        {
            return (group, []);
        }

        var aspects = group.Select(p => p.Aspect).Where(a => a is not null).Select(a => a!.Value).Order().ToList();
        var medianAspect = aspects.Count > 0 ? aspects[aspects.Count / 2] : 1.0;
        var pixels = group.Where(p => !p.IsRaw).Select(p => p.Pixels).Where(x => x is not null).Select(x => x!.Value).Order().ToList();
        var medianPixels = pixels.Count >= 3 ? pixels[pixels.Count / 2] : (long?)null;
        var sources = new List<SeriesPhoto>(group.Count);
        var wide = new List<SeriesPhoto>();
        foreach (var p in group)
        {
            var isWide = (p.Aspect is { } a && a >= SeriesLimits.WideAspect && medianAspect < SeriesLimits.WideAspect * 0.95)
                         || (!p.IsRaw && medianPixels is { } m && p.Pixels is { } px && px >= SeriesLimits.WidePixelFactor * m);
            (isWide ? wide : sources).Add(p);
        }

        return (sources, wide);
    }

    /// <summary>Zerlegt nach Zeit geordnete Fotos in Intervalle und die übrigen Abschnitte (Reihenfolge bleibt).</summary>
    internal static IEnumerable<(bool IsInterval, List<SeriesPhoto> Photos)> Intervals(List<SeriesPhoto> timed)
    {
        var pending = new List<SeriesPhoto>();
        var i = 0;
        while (i < timed.Count)
        {
            var end = IntervalEnd(timed, i);
            if (end - i + 1 >= SeriesLimits.IntervalMinPhotos)
            {
                if (pending.Count > 0)
                {
                    yield return (false, pending);
                    pending = [];
                }

                yield return (true, timed.GetRange(i, end - i + 1));
                i = end + 1;
                continue;
            }

            pending.Add(timed[i]);
            i++;
        }

        if (pending.Count > 0)
        {
            yield return (false, pending);
        }
    }

    /// <summary>Letzter Index eines gleichmäßigen Abschnitts ab <paramref name="start"/> (sonst <paramref name="start"/>).</summary>
    private static int IntervalEnd(List<SeriesPhoto> timed, int start)
    {
        if (start + 1 >= timed.Count)
        {
            return start;
        }

        var gaps = new List<double>();
        var end = start;
        for (var j = start + 1; j < timed.Count; j++)
        {
            var gap = (timed[j].Time!.Value - timed[j - 1].Time!.Value).TotalSeconds;
            if (gap < SeriesLimits.IntervalMinSeconds || gap > SeriesLimits.IntervalMaxSeconds)
            {
                break;
            }

            if (gaps.Count > 0)
            {
                var median = Median(gaps);
                var tolerance = Math.Max(SeriesLimits.IntervalSpread * median, 1.0);
                if (Math.Abs(gap - median) > tolerance)
                {
                    break;
                }
            }

            gaps.Add(gap);
            end = j;
        }

        // Gleichmäßig heißt auch: keine Drift. Jede Aufnahme liegt höchstens ±max(10 %, 1 s) neben der Geraden über den Abschnitt —
        // ein echtes Intervall bleibt trotz Sekunden-Genauigkeit darin, eine Handserie mit wechselnden Lücken läuft davon
        while (end - start + 1 >= SeriesLimits.IntervalMinPhotos && !WithoutDrift(timed, start, end))
        {
            end--;
        }

        return end;
    }

    private static bool WithoutDrift(List<SeriesPhoto> timed, int start, int end)
    {
        var t0 = timed[start].Time!.Value;
        var step = (timed[end].Time!.Value - t0).TotalSeconds / (end - start);
        var tolerance = Math.Max(SeriesLimits.IntervalSpread * step, 1.0);
        for (var k = start + 1; k < end; k++)
        {
            if (Math.Abs((timed[k].Time!.Value - t0).TotalSeconds - ((k - start) * step)) > tolerance)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Enge Läufe (Stufe A) in nach Zeit geordneten Fotos.</summary>
    internal static IEnumerable<SeriesRun> TightRuns(List<SeriesPhoto> timed, SeriesSettings settings)
    {
        var minPhotos = Math.Max(2, settings.MinPhotos);
        var maxGap = Math.Max(SeriesLimits.TightMinGapSeconds, settings.PanoramaGapSeconds);
        var current = new List<SeriesPhoto>();
        var gaps = new List<double>();
        foreach (var photo in timed)
        {
            if (current.Count == 0)
            {
                current.Add(photo);
                continue;
            }

            var gap = (photo.Time!.Value - current[^1].Time!.Value).TotalSeconds;
            var threshold = Math.Min(maxGap, Math.Max(SeriesLimits.TightMinGapSeconds, gaps.Count > 0 ? SeriesLimits.TightMedianFactor * Median(gaps) : 0));
            var duration = photo.Time!.Value - current[0].Time!.Value;
            if (gap <= threshold && duration <= SeriesLimits.TightMaxDuration)
            {
                current.Add(photo);
                gaps.Add(gap);
                continue;
            }

            if (current.Count >= minPhotos)
            {
                yield return new SeriesRun(SeriesRunKind.Tight, current);
            }

            current = [photo];
            gaps = [];
        }

        if (current.Count >= minPhotos)
        {
            yield return new SeriesRun(SeriesRunKind.Tight, current);
        }
    }

    internal static double Median(IReadOnlyCollection<double> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.Order().ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }
}
