using Lumora.Domain.Enums;

namespace Lumora.Imaging.Series;

/// <summary>Eine gespeicherte Serie eines Ordners vor dem Abgleich.</summary>
public sealed record StoredSeries(int Id, SeriesState State, IReadOnlyList<StoredSeriesItem> Items, string Signature, SeriesKind Kind);

/// <summary>Ein gespeichertes Foto einer Serie.</summary>
public sealed record StoredSeriesItem(int FileId, SeriesItemOrigin Origin, int Position, string? Role);

/// <summary>Geplante Zeile einer Serie nach dem Abgleich (<see cref="ExistingId"/> null = neu anlegen).</summary>
public sealed record PlannedSeries(int? ExistingId, SeriesState State, DetectedSeries? Detected, IReadOnlyList<PlannedSeriesItem> Items);

/// <summary>Geplantes Foto: Stelle, Rolle, Herkunft.</summary>
public sealed record PlannedSeriesItem(int FileId, int Position, string? Role, SeriesItemOrigin Origin);

/// <summary>Ergebnis des Abgleichs eines Ordners.</summary>
/// <param name="Keep">Anzulegende bzw. zu aktualisierende Serien.</param>
/// <param name="Delete">Zu löschende Serien (nicht mehr erkannt, ohne Benutzerzustand bzw. ohne Fotos).</param>
public sealed record SeriesPlan(IReadOnlyList<PlannedSeries> Keep, IReadOnlyList<int> Delete);

/// <summary>
/// Abgleich (ADR-0078 Punkt 4, <c>SeriesReconciler</c>): eine erkannte und eine gespeicherte Serie sind dieselbe, wenn sie
/// mindestens 50 % der Fotos teilen (bezogen auf die kleinere). Der Benutzerzustand bleibt: gesehen, verworfen, von Hand
/// hinzugefügte (Origin 1) und herausgenommene Fotos (Origin 2) — Letztere bleiben draußen, auch wenn die Erkennung sie wieder
/// findet; von Hand hinzugefügte gehören ihrer Serie, bevor erkannte Serien Fotos zugeteilt bekommen (Nachtrag 0.5.54). Nicht mehr
/// erkannte Serien verschwinden, außer sie sind verworfen oder von Hand angepasst (dann bleiben sie mit ihren noch
/// im Ordner liegenden Fotos — ohne die, die jetzt eine erkannte Serie trägt). Eine Serie bleibt in einem Ordner: Fotos, die ihn
/// verlassen haben, fallen heraus; „fehlt“-markierte zählen als im Ordner (ihre Handarbeit bleibt, bis sie zurückkehren). Rein.
/// </summary>
public static class SeriesReconciler
{
    /// <param name="inFolder">FileIds der Bilder, die jetzt im Ordner liegen — auch „fehlt“-markierte (Katalogzeile im Ordner).</param>
    public static SeriesPlan Plan(IReadOnlyList<StoredSeries> stored, IReadOnlyList<DetectedSeries> detected, IReadOnlySet<int> inFolder)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(detected);
        ArgumentNullException.ThrowIfNull(inFolder);
        var keep = new List<PlannedSeries>();
        var delete = new List<int>();
        var matched = new HashSet<int>();
        var claimed = new HashSet<int>(); // Fotos, die schon eine erkannte Serie trägt

        // „hinzugefügt“ geht vor „erkannt“ (Nachtrag 0.5.54): von Hand in eine Serie gelegte Fotos sind beansprucht, bevor erkannte
        // Serien zugeteilt werden — die nächste Erkennung verwirft die Handarbeit nicht still (bei Altbeständen gewinnt die ältere Serie)
        var addedTo = new Dictionary<int, int>();
        foreach (var s in stored.OrderBy(s => s.Id))
        {
            foreach (var item in s.Items.Where(i => i.Origin == SeriesItemOrigin.Added && inFolder.Contains(i.FileId)))
            {
                addedTo.TryAdd(item.FileId, s.Id);
            }
        }

        // größte zuerst: eine große erkannte Serie gewinnt gegen kleine Reste
        foreach (var d in detected.OrderByDescending(x => x.Items.Count))
        {
            var ids = d.Items.Select(i => i.FileId).Where(inFolder.Contains).ToHashSet();
            if (ids.Count == 0)
            {
                continue;
            }

            StoredSeries? best = null;
            var bestShared = 0;
            foreach (var s in stored)
            {
                if (matched.Contains(s.Id))
                {
                    continue;
                }

                var all = s.Items.Where(i => inFolder.Contains(i.FileId)).Select(i => i.FileId).ToHashSet();
                var shared = all.Count(ids.Contains);
                if (shared > 0 && shared >= SeriesLimits.MatchShare * Math.Min(all.Count, ids.Count) && shared > bestShared)
                {
                    best = s;
                    bestShared = shared;
                }
            }

            var roles = d.Items.ToDictionary(i => i.FileId, i => i);
            var items = new List<(int FileId, DateTime? Time, string? Role, SeriesItemOrigin Origin)>();
            if (best is not null)
            {
                matched.Add(best.Id);
                var owner = best.Id;
                var excluded = best.Items.Where(i => i.Origin == SeriesItemOrigin.Excluded && inFolder.Contains(i.FileId)).Select(i => i.FileId).ToHashSet();
                var added = best.Items.Where(i => i.Origin == SeriesItemOrigin.Added && inFolder.Contains(i.FileId) && !OwnedElsewhere(i.FileId, owner)).Select(i => i.FileId).ToHashSet();
                foreach (var id in ids.Where(i => !excluded.Contains(i) && !added.Contains(i) && !claimed.Contains(i) && !OwnedElsewhere(i, owner)))
                {
                    items.Add((id, roles[id].Time, roles[id].Role, SeriesItemOrigin.Detected));
                }

                foreach (var id in added.Where(i => !claimed.Contains(i)))
                {
                    items.Add((id, roles.GetValueOrDefault(id)?.Time, roles.GetValueOrDefault(id)?.Role, SeriesItemOrigin.Added));
                }

                foreach (var id in excluded)
                {
                    items.Add((id, roles.GetValueOrDefault(id)?.Time, roles.GetValueOrDefault(id)?.Role, SeriesItemOrigin.Excluded));
                }
            }
            else
            {
                foreach (var id in ids.Where(i => !claimed.Contains(i) && !addedTo.ContainsKey(i)))
                {
                    items.Add((id, roles[id].Time, roles[id].Role, SeriesItemOrigin.Detected));
                }
            }

            if (items.Count(i => i.Origin != SeriesItemOrigin.Excluded) == 0)
            {
                if (best is not null)
                {
                    keep.Add(new PlannedSeries(best.Id, best.State, d, Ordered(items, d)));
                }

                continue;
            }

            foreach (var i in items.Where(i => i.Origin != SeriesItemOrigin.Excluded))
            {
                claimed.Add(i.FileId);
            }

            keep.Add(new PlannedSeries(best?.Id, best?.State ?? SeriesState.New, d, Ordered(items, d)));
        }

        foreach (var s in stored.Where(s => !matched.Contains(s.Id)))
        {
            // erkannte Fotos, die jetzt eine erkannte Serie trägt, gehören nur noch dorthin (ein Foto in höchstens einer Serie); von
            // Hand anderswohin gelegte ebenso
            var remaining = s.Items.Where(i => inFolder.Contains(i.FileId)
                                               && !(i.Origin == SeriesItemOrigin.Detected && claimed.Contains(i.FileId))
                                               && !(i.Origin != SeriesItemOrigin.Excluded && OwnedElsewhere(i.FileId, s.Id))).ToList();
            var userState = s.State == SeriesState.Dismissed || remaining.Any(i => i.Origin is SeriesItemOrigin.Added or SeriesItemOrigin.Excluded);
            if (!userState || remaining.All(i => i.Origin == SeriesItemOrigin.Excluded))
            {
                delete.Add(s.Id);
                continue;
            }

            // bleibt (verworfen bzw. von Hand ergänzt) — ohne Fotos, die den Ordner verlassen haben, Stellen neu
            var planned = remaining.OrderBy(i => i.Position).ThenBy(i => i.FileId)
                .Select((i, n) => new PlannedSeriesItem(i.FileId, n, i.Role, i.Origin)).ToList();
            keep.Add(new PlannedSeries(s.Id, s.State, null, planned));
        }

        return new SeriesPlan(keep, delete);

        // von Hand in eine ANDERE Serie gelegt
        bool OwnedElsewhere(int fileId, int seriesId) => addedTo.TryGetValue(fileId, out var owner) && owner != seriesId;
    }

    private static List<PlannedSeriesItem> Ordered(List<(int FileId, DateTime? Time, string? Role, SeriesItemOrigin Origin)> items, DetectedSeries d)
    {
        var order = d.Items.Select((i, n) => (i.FileId, n)).ToDictionary(x => x.FileId, x => x.n);
        return items
            .OrderBy(i => order.TryGetValue(i.FileId, out var n) ? n : int.MaxValue)
            .ThenBy(i => i.Time ?? DateTime.MaxValue)
            .ThenBy(i => i.FileId)
            .Select((i, n) => new PlannedSeriesItem(i.FileId, n, i.Role, i.Origin))
            .ToList();
    }

    /// <summary>Kurzer Fingerabdruck der Fotos (sortierte FileIds, FNV-1a, 12 Hex-Zeichen) — ändert sich, sobald sich die Fotos ändern.</summary>
    public static string Signature(IEnumerable<int> fileIds)
    {
        ulong hash = 14695981039346656037UL;
        foreach (var id in fileIds.Order())
        {
            foreach (var b in BitConverter.GetBytes(id))
            {
                hash ^= b;
                hash *= 1099511628211UL;
            }
        }

        return hash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture)[..12];
    }
}
