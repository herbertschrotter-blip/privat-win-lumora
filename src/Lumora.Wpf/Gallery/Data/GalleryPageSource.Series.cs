using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Data.Sqlite;
using Lumora.Domain.Enums;
using Lumora.Imaging.Series;

namespace Lumora.Gallery.Data;

/// <summary>
/// Galerie-Filter „Serien“ (ADR-0078 Punkt 9, Teil B 0.5.53, Chip in der Zeile „Inhalt“) bzw. eine geöffnete Serie („Serie zeigen“,
/// Bedingung „Serie: …“ samt Serien-Leiste). Mit allen übrigen Filtern UND (ADR-0041).
/// </summary>
/// <param name="Kinds">Arten; null = alle, leer = keine (alle Haken im Flyout entfernt).</param>
/// <param name="State">Neu | Offen | Alle | Zusammengefügt | Verworfene.</param>
/// <param name="OneTilePerSeries">„Eine Kachel je Serie“: nur das Titelbild jeder Serie (eine Serie zählt, wenn ihr Titelbild den Filter erfüllt).</param>
/// <param name="SeriesId">Geöffnete Serie: genau deren Fotos; Arten und Zustand gelten dann nicht.</param>
/// <param name="IncludeExcluded">„Serie anpassen“: herausgenommene Fotos der geöffneten Serie mit zeigen (gedimmt).</param>
public sealed record GallerySeriesFilter(
    IReadOnlyList<SeriesKind>? Kinds = null,
    SeriesStateFilter State = SeriesStateFilter.Open,
    bool OneTilePerSeries = true,
    int? SeriesId = null,
    bool IncludeExcluded = false)
{
    public bool IsOpenSeries => SeriesId is not null;

    /// <summary>Kurzform fürs Log.</summary>
    public override string ToString()
        => SeriesId is { } id ? $"Serie={id}{(IncludeExcluded ? "+aus" : string.Empty)}"
            : $"Serien={(Kinds is { Count: > 0 } k ? string.Join(",", k.Select(x => (int)x)) : "*")}/{State}{(OneTilePerSeries ? "/Kachel" : string.Empty)}";
}

/// <summary>„Quellen einklappen“ (Abnahme Nr. 13); eigener Teil des Records.</summary>
public sealed partial record GalleryQuery
{
    /// <summary>
    /// Quellen zusammengefügter Serien ausblenden, wenn ihr Ergebnis im Bereich bzw. im gefilterten Ordner liegt (Einstellung, Standard
    /// an). Wirkt nur, wenn das Ergebnis den übrigen Filter ebenso erfüllen kann (<see cref="GalleryPageSource.CollapsesSources"/>) —
    /// nicht neben einem Serien-Filter, einer geöffneten Serie, einer Suche oder einem Filter, den das Ergebnis nicht teilt.
    /// </summary>
    public bool CollapseMergedSources { get; init; }
}

/// <summary>
/// Serien in der Galerie-SQL (ADR-0078 Punkt 9, Teil B 0.5.53) über die Bausteine aus <see cref="SeriesSql"/> — dieselben Regeln wie
/// <see cref="ISeriesService"/>:
/// <list type="bullet">
/// <item>Filter „Serien“: <c>f</c> gehört (nicht herausgenommen) zu einer angebotenen Serie der gewählten Arten im gewählten Zustand;
/// „eine Kachel je Serie“ nur über das Titelbild (<c>PhotoSeries.CoverFileId</c>).</item>
/// <item>Geöffnete Serie: <c>f.Id IN (Fotos der Serie)</c> über den Primärschlüssel (SeriesId, FileId).</item>
/// <item>Quellen einklappen: <c>f.Id NOT IN (Quellen der Ergebnisse im Bereich)</c> — nur, wenn es überhaupt Ergebnisse gibt (sonst bleibt
/// die Abfrage unverändert, gleiche Abfragepläne wie vor Stufe 2).</item>
/// </list>
/// </summary>
public sealed partial class GalleryPageSource
{
    /// <summary>Bedingung des Serien-Filters bzw. der geöffneten Serie (leer ohne).</summary>
    internal static IEnumerable<string> BuildSeriesClauses(GalleryFilterState filter)
    {
        if (filter.Series is not { } series)
        {
            yield break;
        }

        if (series.SeriesId is { } id)
        {
            var origin = series.IncludeExcluded ? string.Empty : " AND os.Origin <> 2";
            yield return string.Create(CultureInfo.InvariantCulture, $"AND f.Id IN (SELECT os.FileId FROM PhotoSeriesItems os WHERE os.SeriesId = {id}{origin})");
            yield break;
        }

        // nicht korreliert (einmal je Abfrage): die Serien-Tabellen sind klein, die Files-Tabelle groß
        var condition = SeriesCondition(series, "sx");
        yield return "AND f.Id IN (" + (series.OneTilePerSeries ? SeriesSql.CoverIds(condition) : SeriesSql.MemberIds(condition)) + ")";
    }

    /// <summary>Angeboten (bzw. verworfen), Arten und Zustand einer Serie mit Alias <paramref name="s"/>.</summary>
    internal static string SeriesCondition(GallerySeriesFilter series, string s)
    {
        var parts = new List<string>
        {
            series.State == SeriesStateFilter.Dismissed
                ? string.Create(CultureInfo.InvariantCulture, $"{s}.State = 2 AND {s}.ItemCount >= 2")
                : SeriesSql.Offered(s),
        };
        if (series.Kinds is { Count: > 0 } kinds)
        {
            parts.Add($"{s}.Kind IN ({string.Join(",", kinds.Distinct().Select(k => ((int)k).ToString(CultureInfo.InvariantCulture)))})");
        }
        else if (series.Kinds is { Count: 0 })
        {
            parts.Add("0"); // keine Art gewählt → keine Serie
        }

        switch (series.State)
        {
            case SeriesStateFilter.New:
                parts.Add($"{s}.State = 0 AND NOT {SeriesSql.Merged(s)}");
                break;
            case SeriesStateFilter.Open:
                parts.Add($"NOT {SeriesSql.Merged(s)}");
                break;
            case SeriesStateFilter.Merged:
                parts.Add(SeriesSql.Merged(s));
                break;
        }

        return string.Join(" AND ", parts);
    }

    /// <summary>
    /// Darf „Quellen einklappen“ wirken (Nachtrag 0.5.54)? Eine Quelle verschwindet nur, wenn ihr Ergebnis an ihrer Stelle erscheinen
    /// kann — also nie neben einem Filter, den das Ergebnis nicht teilen muss: Suchbegriff, Tags, Personen, Kategorien, Motive bzw.
    /// Bildinhalt, Ort und Kartenausschnitt, Doppelte, Lieblinge, Tour, Album, Ablage (im Zweifel ebenfalls nicht) — und nie neben dem
    /// Serien-Filter bzw. einer geöffneten Serie. Dateiart, Ordner, Favoriten und Mindest-Bewertung bleiben: Letztere prüft
    /// <see cref="CollapseSourcesClause"/> am Ergebnis selbst.
    /// </summary>
    internal static bool CollapsesSources(GalleryQuery query)
        => query.CollapseMergedSources
           && query.Filter.Series is null
           && !query.HasSearch && query.MotifOnlySearchTerm is null
           && !query.HasTagFilter && !query.HasPersonFilter && query.ActiveCategoryFilters.Count == 0 && !query.HasMotifFilter
           && query.Filter.Place is not { IsActive: true } && query.Filter.Geo is not { IsActive: true }
           && query.Filter.Duplicates is null && !query.Filter.LovedOnly && query.Filter.Tour is null
           && query.AlbumId is null && query.Filter.Location == GalleryLocation.Anywhere;

    /// <summary>
    /// „Quellen einklappen“ für den Ordnerteil: nur wenn <see cref="CollapsesSources"/> und es Ergebnisse mit Quellen gibt (billig über
    /// den Primärschlüssel). Ergebnis im Bereich: im gefilterten Ordner(-Teilbaum) bzw. in den Bibliotheken des Bereichs — und es erfüllt
    /// „Nur Favoriten“ bzw. die Mindest-Bewertung selbst.
    /// </summary>
    private static string CollapseSourcesClause(SqliteConnection conn, GalleryQuery query, FolderClause folder)
    {
        if (!CollapsesSources(query) || !HasMergedSources(conn))
        {
            return string.Empty;
        }

        var resultScope = folder.FolderId is null
            ? ScopeCondition(query, "rz.LibraryId")
            : folder.Path is null
                ? "rz.FolderId = $folderId"
                : $"rz.FolderId IN ({SubtreeFoldersSql(query, "cf")})";
        if (query.Filter.FavoritesOnly)
        {
            resultScope += " AND rz.IsFavorite = 1";
        }

        if (query.Filter.EffectiveMinRating > 0)
        {
            resultScope += string.Create(CultureInfo.InvariantCulture, $" AND rz.Rating >= {query.Filter.EffectiveMinRating}");
        }

        return "\n  AND f.Id NOT IN (" + SeriesSql.CollapsedSourceIds(resultScope) + ")";
    }

    private static bool HasMergedSources(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM MergedPhotoSources);";
        return System.Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }
}
