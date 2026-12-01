using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Data.Sqlite;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Services.Database;
using Lumora.Services.Messaging;

namespace Lumora.Imaging.Series;

/// <summary>Zustand für Flyout und Serien-Leiste (ADR-0078 Punkt 9): Neu | Offen | Alle | Zusammengefügt | Verworfene.</summary>
public enum SeriesStateFilter
{
    /// <summary>Neu und noch nicht zusammengefügt.</summary>
    New = 0,

    /// <summary>Nicht verworfen und noch nicht zusammengefügt.</summary>
    Open = 1,

    /// <summary>Alle nicht verworfenen.</summary>
    All = 2,

    /// <summary>Zusammengefügt (abgeleitet), nicht verworfen.</summary>
    Merged = 3,

    /// <summary>„Keine Serie“.</summary>
    Dismissed = 4,
}

/// <summary>Bereich einer Abfrage: Bibliothek, wahlweise ein Ordner (mit Unterordnern).</summary>
public sealed record SeriesScope(int LibraryId, int? FolderId = null, bool IncludeSubfolders = true);

/// <summary>Abfrage der Serien-Leiste bzw. des Stapels.</summary>
/// <param name="Kinds">null = alle Arten.</param>
/// <param name="MinConfidence">Standard: angebotene Serien (ab 0,7); 0,5 = auch die nur im Fenster vorgeschlagenen.</param>
public sealed record SeriesQuery(
    SeriesScope Scope,
    IReadOnlySet<SeriesKind>? Kinds = null,
    SeriesStateFilter State = SeriesStateFilter.Open,
    double MinConfidence = SeriesLimits.OfferThreshold,
    int Limit = 5000);

/// <summary>
/// Serien-Zugehörigkeit einer Datei für Galerie, Liste und Ordner-Zeilen (Abnahme Nr. 20: farbiger Rahmen je Art; Tooltip
/// „Panorama · 26 Fotos“). <see cref="IsOffered"/>: Rahmen, Filter und Ein-Klick (Sicherheit ≥ 0,7, nicht verworfen).
/// </summary>
/// <param name="OnlineOnly">Fotos der Serie nur in OneDrive (Grund „online-only:n“; Tooltip und Platzhalter-Hinweis, Teil B 0.5.53).</param>
/// <param name="IsResult">Die Datei ist das Ergebnis der Serie, kein Foto von ihr (Stufe 3 Teil B: Titelkachel nach dem Zusammenfügen) —
/// Rahmen nur als Titelkachel bei „eine Kachel je Serie“, sonst trägt sie nur ihre Ergebnis-Marke.</param>
public sealed record SeriesMark(
    int FileId,
    int SeriesId,
    SeriesKind Kind,
    PanoramaProjection? Projection,
    int ItemCount,
    bool IsCover,
    SeriesState State,
    bool IsMerged,
    double Confidence,
    int OnlineOnly = 0,
    bool IsResult = false)
{
    public bool IsOffered => Confidence >= SeriesLimits.OfferThreshold && State != SeriesState.Dismissed;
}

/// <summary>Eine Serie für Serien-Leiste, Kachel „eine Kachel je Serie“ und Stapel.</summary>
/// <param name="Reasons">Codes (<see cref="SeriesReasons"/>) — Texte macht die Oberfläche.</param>
/// <param name="ResultFileIds">Ergebnisse (eigene und zusammengefügte), neueste zuerst.</param>
public sealed record SeriesSummary(
    int Id,
    int LibraryId,
    int FolderId,
    SeriesKind Kind,
    MergeMethod SuggestedMethod,
    PanoramaProjection? SuggestedProjection,
    double Confidence,
    int ItemCount,
    DateTime? FirstCapturedAt,
    DateTime? LastCapturedAt,
    string? Camera,
    IReadOnlyList<string> Reasons,
    int? CoverFileId,
    string Signature,
    SeriesState State,
    bool IsMerged,
    IReadOnlyList<int> ResultFileIds)
{
    public bool IsOffered => Confidence >= SeriesLimits.OfferThreshold && State != SeriesState.Dismissed;

    /// <summary>Fotos nur in OneDrive (Grund „online-only:n“).</summary>
    public int OnlineOnlyCount => int.TryParse(SeriesReasons.ValueOf(Reasons, SeriesReasons.OnlineOnly), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    public TimeSpan? Duration => FirstCapturedAt is { } a && LastCapturedAt is { } b ? b - a : null;

    /// <summary>Ein-Klick möglich: angeboten und das Verfahren ist gebaut (Stufe 2: Panorama mit sicherer Aufnahmeart).</summary>
    public bool CanQuickMerge => IsOffered && SeriesService.IsBuilt(SuggestedMethod) && SuggestedProjection is not PanoramaProjection.Auto;
}

/// <summary>Ein Foto einer Serie (Serien-Leiste „Serie anpassen“).</summary>
public sealed record SeriesItemInfo(int FileId, int Position, string? Role, SeriesItemOrigin Origin);

/// <summary>Zahlen für das Flyout „Serien“ (ADR-0078 Punkt 9, Mockup 28 Ansicht 2).</summary>
/// <param name="ByKind">Angebotene, nicht verworfene Serien je Art.</param>
/// <param name="PanoramaByProjection">Panoramen je vorgeschlagener Aufnahmeart (48 Kugel, 43 Zylinder … „andere“ = Automatisch).</param>
/// <param name="FoldersNotLocal">Ordner, deren Kandidaten beim letzten Lauf teils nur in OneDrive bzw. nicht erreichbar lagen.</param>
public sealed record SeriesOverview(
    IReadOnlyDictionary<SeriesKind, int> ByKind,
    IReadOnlyDictionary<PanoramaProjection, int> PanoramaByProjection,
    int New,
    int Open,
    int Merged,
    int Dismissed,
    int FoldersNotLocal,
    SeriesIndexStatus Detection);

/// <summary>
/// Serien für die Oberfläche (ADR-0078 Punkt 4/9, <c>ISeriesService</c>; Teil B baut darauf Rahmen, Chip, Serien-Leiste, Ein-Klick,
/// Menüs). Alle Abfragen gebündelt je Seite; „zusammengefügt“ ist abgeleitet (ein Ergebnis mit dieser Serie oder mindestens die
/// Hälfte ihrer Fotos als Quellen eines Ergebnisses — ausgelassene Fotos eines Panoramas zählen so nicht dagegen).
/// </summary>
public interface ISeriesService
{
    /// <summary>Rahmen je Kachel: Serie jeder Datei (ohne herausgenommene; bei mehreren die angebotene mit höchster Sicherheit).</summary>
    Task<IReadOnlyDictionary<int, SeriesMark>> GetMarksAsync(IReadOnlyCollection<int> fileIds, CancellationToken ct = default);

    /// <summary>Serien eines Bereichs (Serien-Leiste, eine Kachel je Serie, Stapel), nach erster Aufnahme absteigend.</summary>
    Task<IReadOnlyList<SeriesSummary>> ListAsync(SeriesQuery query, CancellationToken ct = default);

    Task<SeriesSummary?> GetAsync(int seriesId, CancellationToken ct = default);

    /// <summary>Fotos einer Serie in Stellen-Reihenfolge; herausgenommene nur auf Wunsch („Serie anpassen“).</summary>
    Task<IReadOnlyList<SeriesItemInfo>> GetItemsAsync(int seriesId, bool includeExcluded = false, CancellationToken ct = default);

    /// <summary>„Suchen ▸ Gleiche Serie“: Fotos der Serie(n) dieser Datei (ohne herausgenommene), erste zuerst.</summary>
    Task<IReadOnlyList<int>> GetSameSeriesAsync(int fileId, CancellationToken ct = default);

    /// <summary>Flyout: Zahlen je Art und Zustand, Stand der Erkennung.</summary>
    Task<SeriesOverview> GetOverviewAsync(SeriesScope scope, CancellationToken ct = default);

    /// <summary>Chip „Serien · 12 neu“.</summary>
    Task<int> CountNewAsync(int libraryId, CancellationToken ct = default);

    /// <summary>
    /// „Quellen einklappen“: welche der Dateien Quelle eines Ergebnisses sind, das selbst im Bereich liegt (Regel wie „beste Fassung
    /// zeigen“, Abnahme Nr. 13). Für die Galerie-Abfrage gibt es dieselbe Bedingung als SQL (<see cref="SeriesSql.CollapsedSource"/>).
    /// </summary>
    Task<IReadOnlySet<int>> GetCollapsedSourcesAsync(IReadOnlyCollection<int> fileIds, SeriesScope resultScope, CancellationToken ct = default);

    /// <summary>Beim Öffnen der Serien-Leiste: „gesehen“ (Zähler am Chip sinkt). Verworfene bleiben verworfen.</summary>
    Task MarkSeenAsync(int seriesId, CancellationToken ct = default);

    /// <summary>„Keine Serie“ — bleibt über jede neue Erkennung.</summary>
    Task DismissAsync(int seriesId, CancellationToken ct = default);

    /// <summary>„Wieder als Serie zeigen“ (Zustand „gesehen“).</summary>
    Task RestoreAsync(int seriesId, CancellationToken ct = default);

    /// <summary>„Serie anpassen“: Fotos herausnehmen (Origin 2); liefert die Zahl der geänderten.</summary>
    Task<int> ExcludeItemsAsync(int seriesId, IReadOnlyCollection<int> fileIds, CancellationToken ct = default);

    /// <summary>
    /// „Zur Serie hinzufügen ▸“ (Origin 1) — nur vorhandene Bilder aus dem Ordner der Serie (eine Serie bleibt in einem Ordner), keine
    /// Ergebnisse und keine Fassungen; in derselben Transaktion aus jeder anderen Serie herausgenommen (ein Foto, eine Serie — 0.5.54).
    /// </summary>
    Task<int> AddItemsAsync(int seriesId, IReadOnlyCollection<int> fileIds, CancellationToken ct = default);

    /// <summary>
    /// Falsch zugeordnete eigene Ergebnis-Datei lösen (Nachtrag 0.5.53 Nr. 11, gebaut in Stufe 3 Teil B): nur für ein Ergebnis, das die
    /// Erkennung zugeordnet hat (<c>Tools</c> „extern“). Die Zeile bleibt als „extern-abgelehnt“ ohne Serie und ohne Quellen stehen — so ordnet
    /// die nächste Erkennung die Datei nicht wieder zu, und die Serie ist sofort wieder offen. Liefert false, wenn es nichts zu lösen gab.
    /// </summary>
    Task<bool> DetachExternalResultAsync(int resultFileId, CancellationToken ct = default) => Task.FromResult(false);

    /// <summary>
    /// Ein-Klick: Auftrag für <see cref="IMergeService.OpenPreviewSession"/> mit Verfahren und Aufnahmeart aus dem Vorschlag und
    /// der Serie; null, wenn das Verfahren noch nicht gebaut ist (Stufe 2: nur Panorama) oder weniger als zwei Fotos übrig sind.
    /// </summary>
    Task<MergeRequest?> CreateMergeRequestAsync(int seriesId, bool background = false, CancellationToken ct = default);

    Task<SeriesSettings> LoadSettingsAsync(CancellationToken ct = default);

    /// <summary>Speichert Einstellungen › Serien; eine Änderung der Erkennungs-Regeln erkennt alle Ordner neu (Benutzerzustand bleibt).</summary>
    Task SaveSettingsAsync(SeriesSettings settings, CancellationToken ct = default);

    /// <summary>„Serien neu erkennen“ (Einstellungen).</summary>
    Task RedetectAsync(int? libraryId = null, CancellationToken ct = default);
}

/// <summary>
/// SQL-Bausteine für die Galerie-Abfragen von Teil B (<c>GalleryPageSource.Series.cs</c>): dieselben Regeln wie
/// <see cref="ISeriesService"/>, damit Filter, „eine Kachel je Serie“ und „Quellen einklappen“ in der Seitenabfrage selbst laufen.
/// </summary>
public static class SeriesSql
{
    /// <summary>Abgeleiteter Zustand „zusammengefügt“ einer Serie mit Alias <paramref name="s"/>.</summary>
    public static string Merged(string s) => $"""
        (EXISTS (SELECT 1 FROM MergedPhotos mz WHERE mz.SeriesId = {s}.Id)
         OR EXISTS (SELECT 1 FROM MergedPhotoSources msz JOIN PhotoSeriesItems iz ON iz.FileId = msz.SourceFileId
                    WHERE iz.SeriesId = {s}.Id AND iz.Origin <> 2
                    GROUP BY msz.ResultFileId HAVING 2 * COUNT(*) >= {s}.ItemCount))
        """;

    /// <summary>Angeboten (Rahmen, Filter, Ein-Klick) — Serie mit Alias <paramref name="s"/>.</summary>
    public static string Offered(string s)
        => string.Create(CultureInfo.InvariantCulture, $"({s}.Confidence >= {SeriesLimits.OfferThreshold} AND {s}.State <> 2 AND {s}.ItemCount >= 2)");

    /// <summary>Die Datei <paramref name="f"/> gehört (nicht herausgenommen) zu einer Serie, die <paramref name="seriesCondition"/> erfüllt (Alias <c>sx</c>).</summary>
    public static string MemberOf(string f, string seriesCondition) => $"""
        EXISTS (SELECT 1 FROM PhotoSeriesItems ix JOIN PhotoSeries sx ON sx.Id = ix.SeriesId
                WHERE ix.FileId = {f}.Id AND ix.Origin <> 2 AND ({seriesCondition}))
        """;

    /// <summary>
    /// „Quellen einklappen“: die Datei <paramref name="f"/> ist Quelle eines Ergebnisses (Alias <c>rz</c> für dessen Files-Zeile), das
    /// <paramref name="resultScopeCondition"/> erfüllt (z. B. <c>rz.FolderId = $folder</c>) und nicht fehlt.
    /// </summary>
    public static string CollapsedSource(string f, string resultScopeCondition) => $"""
        EXISTS (SELECT 1 FROM MergedPhotoSources mc JOIN Files rz ON rz.Id = mc.ResultFileId
                WHERE mc.SourceFileId = {f}.Id AND rz.Missing = 0 AND ({resultScopeCondition}))
        """;

    /// <summary>
    /// Dieselbe Regel wie <see cref="CollapsedSource"/> als nicht korrelierte Unterabfrage (Teil B 0.5.53): die Quellen aller
    /// Ergebnisse, die <paramref name="resultScopeCondition"/> erfüllen und nicht fehlen — für <c>f.Id NOT IN (…)</c> in der
    /// Seiten- und Zählabfrage der Galerie. SQLite rechnet sie einmal je Abfrage (kleine Menge) statt einmal je Datei.
    /// </summary>
    public static string CollapsedSourceIds(string resultScopeCondition) => $"""
        SELECT mc.SourceFileId FROM MergedPhotoSources mc JOIN Files rz ON rz.Id = mc.ResultFileId
        WHERE rz.Missing = 0 AND ({resultScopeCondition})
        """;

    /// <summary>
    /// <see cref="MemberOf"/> als nicht korrelierte Unterabfrage (Teil B 0.5.53, Alias <c>sx</c>): alle nicht herausgenommenen Fotos der
    /// Serien, die <paramref name="seriesCondition"/> erfüllen — für <c>f.Id IN (…)</c>, einmal je Abfrage statt einmal je Datei.
    /// </summary>
    public static string MemberIds(string seriesCondition) => $"""
        SELECT ix.FileId FROM PhotoSeriesItems ix JOIN PhotoSeries sx ON sx.Id = ix.SeriesId
        WHERE ix.Origin <> 2 AND ({seriesCondition})
        """;

    /// <summary>
    /// <see cref="IsCover"/> als nicht korrelierte Unterabfrage (Teil B 0.5.53, Alias <c>sx</c>): die Titelbilder der Serien — nach dem
    /// Zusammenfügen das jüngste Ergebnis der Serie (Stufe 3 Teil B, <see cref="ResultCover"/>), sonst das erste Foto.
    /// </summary>
    public static string CoverIds(string seriesCondition) => $"""
        SELECT COALESCE({ResultCover("sx")}, sx.CoverFileId) FROM PhotoSeries sx
        WHERE (sx.CoverFileId IS NOT NULL OR {ResultCover("sx")} IS NOT NULL) AND ({seriesCondition})
        """;

    /// <summary>
    /// Titelkachel nach dem Zusammenfügen (Stufe 3 Teil B, offener Punkt aus Nachtrag 0.5.53 Nr. 19): das jüngste vorhandene Ergebnis der
    /// Serie <paramref name="s"/> (über <c>MergedPhotos.SeriesId</c>, nicht fehlend, nicht „extern-abgelehnt“), das im Ordner der Serie liegt —
    /// ein Ergebnis in einem anderen Ordner (Unterordner, „eine Ebene höher“) fiele aus der Seite eines Ordners heraus und mit ihm die
    /// Serie; dann bleibt das erste Foto das Titelbild. NULL ohne solches Ergebnis.
    /// </summary>
    public static string ResultCover(string s) => $"""
        (SELECT mr.FileId FROM MergedPhotos mr JOIN Files fr ON fr.Id = mr.FileId
         WHERE mr.SeriesId = {s}.Id AND fr.FolderId = {s}.FolderId AND fr.Missing = 0 AND mr.Tools <> '{Lumora.Services.Merge.MergedPhotoInfo.RejectedExternalTools}'
         ORDER BY mr.CreatedAtUtc DESC, mr.FileId DESC LIMIT 1)
        """;

    /// <summary>„Eine Kachel je Serie“: Titelbild — die Datei <paramref name="f"/> ist das erste Foto ihrer Serie (Alias <c>sc</c>).</summary>
    public static string IsCover(string f, string seriesCondition) => $"""
        EXISTS (SELECT 1 FROM PhotoSeries sc WHERE sc.CoverFileId = {f}.Id AND ({seriesCondition.Replace("sx.", "sc.", StringComparison.Ordinal)}))
        """;

    /// <summary>LIKE-Präfix für Unterordner (Escape-Zeichen „\“).</summary>
    public static string SubfolderPrefix(string folderPath)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(folderPath);
        return trimmed.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "\\\\%";
    }
}

/// <inheritdoc cref="ISeriesService"/>
public sealed class SeriesService(
    ILibraryContextFactory factory,
    ISeriesSettingsStore settings,
    ISeriesIndexService? index = null,
    IMessenger? messenger = null) : ISeriesService
{
    private readonly IMessenger _messenger = messenger ?? WeakReferenceMessenger.Default;

    /// <summary>In dieser Stufe gebaute Verfahren (Stufe 1: Panorama).</summary>
    public static bool IsBuilt(MergeMethod method) => method == MergeMethod.Panorama;

    public Task<IReadOnlyDictionary<int, SeriesMark>> GetMarksAsync(IReadOnlyCollection<int> fileIds, CancellationToken ct = default)
        => Task.Run<IReadOnlyDictionary<int, SeriesMark>>(() =>
        {
            var result = new Dictionary<int, SeriesMark>();
            if (fileIds.Count == 0)
            {
                return result;
            }

            using var connection = factory.OpenSqliteConnection();
            foreach (var chunk in fileIds.Distinct().Chunk(400))
            {
                ct.ThrowIfCancellationRequested();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = $"""
                    SELECT i.FileId, s.Id, s.Kind, s.SuggestedProjection, s.ItemCount, s.CoverFileId, s.State, s.Confidence, {SeriesSql.Merged("s")}, s.ReasonsJson
                    FROM PhotoSeriesItems i JOIN PhotoSeries s ON s.Id = i.SeriesId
                    WHERE i.FileId IN ({string.Join(',', chunk)}) AND i.Origin <> 2 AND s.ItemCount >= 2;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var reasons = r.GetString(9);
                    var mark = new SeriesMark(
                        r.GetInt32(0),
                        r.GetInt32(1),
                        (SeriesKind)r.GetInt32(2),
                        r.IsDBNull(3) ? null : (PanoramaProjection)r.GetInt32(3),
                        r.GetInt32(4),
                        !r.IsDBNull(5) && r.GetInt32(5) == r.GetInt32(0),
                        (SeriesState)r.GetInt32(6),
                        r.GetInt64(8) != 0,
                        r.GetDouble(7),
                        reasons.Contains(SeriesReasons.OnlineOnly, StringComparison.Ordinal) ? OnlineOnlyOf(reasons) : 0);
                    if (!result.TryGetValue(mark.FileId, out var known) || Rank(mark) > Rank(known))
                    {
                        result[mark.FileId] = mark;
                    }
                }
            }

            // Ergebnisse der Serien (Stufe 3 Teil B): die Titelkachel einer zusammengefügten Serie ist ihr Ergebnis — Marke ohne Mitgliedschaft
            foreach (var chunk in fileIds.Distinct().Where(id => !result.ContainsKey(id)).Chunk(400))
            {
                ct.ThrowIfCancellationRequested();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = $"""
                    SELECT mr.FileId, s.Id, s.Kind, s.SuggestedProjection, s.ItemCount, {SeriesSql.ResultCover("s")} = mr.FileId, s.State, s.Confidence, s.ReasonsJson
                    FROM MergedPhotos mr JOIN PhotoSeries s ON s.Id = mr.SeriesId
                    WHERE mr.FileId IN ({string.Join(',', chunk)}) AND mr.Tools <> '{Lumora.Services.Merge.MergedPhotoInfo.RejectedExternalTools}' AND s.ItemCount >= 2;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var reasons = r.GetString(8);
                    var mark = new SeriesMark(
                        r.GetInt32(0),
                        r.GetInt32(1),
                        (SeriesKind)r.GetInt32(2),
                        r.IsDBNull(3) ? null : (PanoramaProjection)r.GetInt32(3),
                        r.GetInt32(4),
                        !r.IsDBNull(5) && r.GetInt64(5) != 0,
                        (SeriesState)r.GetInt32(6),
                        IsMerged: true,
                        r.GetDouble(7),
                        reasons.Contains(SeriesReasons.OnlineOnly, StringComparison.Ordinal) ? OnlineOnlyOf(reasons) : 0,
                        IsResult: true);
                    if (!result.TryGetValue(mark.FileId, out var known) || (mark.IsCover && !known.IsCover))
                    {
                        result[mark.FileId] = mark;
                    }
                }
            }

            return result;
        }, ct);

    private static double Rank(SeriesMark m) => (m.IsOffered ? 10 : 0) + m.Confidence;

    /// <summary>Zahl aus dem Grund „online-only:n“ (0 ohne).</summary>
    private static int OnlineOnlyOf(string reasonsJson)
        => int.TryParse(SeriesReasons.ValueOf(ParseReasons(reasonsJson), SeriesReasons.OnlineOnly), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    public Task<IReadOnlyList<SeriesSummary>> ListAsync(SeriesQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Task.Run<IReadOnlyList<SeriesSummary>>(() =>
        {
            using var connection = factory.OpenSqliteConnection();
            var (where, parameters) = Filter(connection, query.Scope, query.Kinds, query.State, query.MinConfidence);
            return Load(connection, where + " ORDER BY COALESCE(s.FirstCapturedAt, 0) DESC, s.Id DESC LIMIT $limit", [.. parameters, ("$limit", query.Limit)], ct);
        }, ct);
    }

    public Task<SeriesSummary?> GetAsync(int seriesId, CancellationToken ct = default)
        => Task.Run(() =>
        {
            using var connection = factory.OpenSqliteConnection();
            return Load(connection, "WHERE s.Id = $id", [("$id", seriesId)], ct).FirstOrDefault();
        }, ct);

    public Task<IReadOnlyList<SeriesItemInfo>> GetItemsAsync(int seriesId, bool includeExcluded = false, CancellationToken ct = default)
        => Task.Run<IReadOnlyList<SeriesItemInfo>>(() =>
        {
            using var connection = factory.OpenSqliteConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT FileId, Position, Role, Origin FROM PhotoSeriesItems WHERE SeriesId = $id" + (includeExcluded ? string.Empty : " AND Origin <> 2") + " ORDER BY Position, FileId;";
            cmd.Parameters.AddWithValue("$id", seriesId);
            var list = new List<SeriesItemInfo>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new SeriesItemInfo(r.GetInt32(0), r.GetInt32(1), r.IsDBNull(2) ? null : r.GetString(2), (SeriesItemOrigin)r.GetInt32(3)));
            }

            return list;
        }, ct);

    public Task<IReadOnlyList<int>> GetSameSeriesAsync(int fileId, CancellationToken ct = default)
        => Task.Run<IReadOnlyList<int>>(() =>
        {
            using var connection = factory.OpenSqliteConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT j.FileId FROM PhotoSeriesItems i JOIN PhotoSeriesItems j ON j.SeriesId = i.SeriesId
                WHERE i.FileId = $id AND i.Origin <> 2 AND j.Origin <> 2
                ORDER BY j.SeriesId, j.Position, j.FileId;
                """;
            cmd.Parameters.AddWithValue("$id", fileId);
            var list = new List<int>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var id = r.GetInt32(0);
                if (!list.Contains(id))
                {
                    list.Add(id);
                }
            }

            return list;
        }, ct);

    public Task<SeriesOverview> GetOverviewAsync(SeriesScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return Task.Run(() =>
        {
            using var connection = factory.OpenSqliteConnection();
            var (where, parameters) = Filter(connection, scope, null, null, SeriesLimits.StoreThreshold);
            var byKind = new Dictionary<SeriesKind, int>();
            var byProjection = new Dictionary<PanoramaProjection, int>();
            int fresh = 0, open = 0, merged = 0, dismissed = 0;
            using (var cmd = connection.CreateCommand())
            {
                // alle gespeicherten (auch verworfene) mit Zustand; „angeboten“ zählt für Arten und Zahlen
                cmd.CommandText = $"SELECT s.Kind, s.SuggestedProjection, s.State, s.Confidence, {SeriesSql.Merged("s")} FROM PhotoSeries s JOIN Folders d ON d.Id = s.FolderId "
                                  + where + ";";
                foreach (var (name, value) in parameters)
                {
                    cmd.Parameters.AddWithValue(name, value);
                }

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var kind = (SeriesKind)r.GetInt32(0);
                    var state = (SeriesState)r.GetInt32(2);
                    var confidence = r.GetDouble(3);
                    var isMerged = r.GetInt64(4) != 0;
                    if (state == SeriesState.Dismissed)
                    {
                        dismissed++;
                        continue;
                    }

                    if (confidence < SeriesLimits.OfferThreshold)
                    {
                        continue;
                    }

                    byKind[kind] = byKind.GetValueOrDefault(kind) + 1;
                    if (kind == SeriesKind.Panorama)
                    {
                        var projection = r.IsDBNull(1) ? PanoramaProjection.Auto : (PanoramaProjection)r.GetInt32(1);
                        byProjection[projection] = byProjection.GetValueOrDefault(projection) + 1;
                    }

                    if (isMerged)
                    {
                        merged++;
                    }
                    else
                    {
                        open++;
                        if (state == SeriesState.New)
                        {
                            fresh++;
                        }
                    }
                }
            }

            int notLocal;
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM SeriesFolderScans sf JOIN Folders d ON d.Id = sf.FolderId WHERE d.LibraryId = $lib AND sf.Signature LIKE '%|o%'"
                                  + (scope.FolderId is null ? string.Empty : " AND (d.Id = $folder OR (" + (parameters.Any(x => x.Name == "$prefix") ? "d.Path LIKE $prefix ESCAPE '\\'" : "0") + "))") + ";";
                foreach (var (name, value) in parameters.Where(p => p.Name is "$lib" or "$folder" or "$prefix"))
                {
                    cmd.Parameters.AddWithValue(name, value);
                }

                notLocal = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            return new SeriesOverview(byKind, byProjection, fresh, open, merged, dismissed, notLocal, index?.Status ?? SeriesIndexStatus.Idle);
        }, ct);
    }

    public Task<int> CountNewAsync(int libraryId, CancellationToken ct = default)
        => Task.Run(() =>
        {
            using var connection = factory.OpenSqliteConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM PhotoSeries s WHERE s.LibraryId = $lib AND s.State = 0 AND {SeriesSql.Offered("s")} AND NOT {SeriesSql.Merged("s")};";
            cmd.Parameters.AddWithValue("$lib", libraryId);
            return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }, ct);

    public Task<IReadOnlySet<int>> GetCollapsedSourcesAsync(IReadOnlyCollection<int> fileIds, SeriesScope resultScope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(resultScope);
        return Task.Run<IReadOnlySet<int>>(() =>
        {
            var result = new HashSet<int>();
            if (fileIds.Count == 0)
            {
                return result;
            }

            using var connection = factory.OpenSqliteConnection();
            var (condition, parameters) = ResultScope(connection, resultScope);
            foreach (var chunk in fileIds.Distinct().Chunk(400))
            {
                ct.ThrowIfCancellationRequested();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = $"SELECT f.Id FROM Files f WHERE f.Id IN ({string.Join(',', chunk)}) AND {SeriesSql.CollapsedSource("f", condition)};";
                foreach (var (name, value) in parameters)
                {
                    cmd.Parameters.AddWithValue(name, value);
                }

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    result.Add(r.GetInt32(0));
                }
            }

            return result;
        }, ct);
    }

    public Task MarkSeenAsync(int seriesId, CancellationToken ct = default)
        => SetStateAsync(seriesId, "UPDATE PhotoSeries SET State = 1, ChangedAtUtc = $now WHERE Id = $id AND State = 0;", ct);

    public Task DismissAsync(int seriesId, CancellationToken ct = default)
        => SetStateAsync(seriesId, "UPDATE PhotoSeries SET State = 2, ChangedAtUtc = $now WHERE Id = $id AND State <> 2;", ct);

    public Task RestoreAsync(int seriesId, CancellationToken ct = default)
        => SetStateAsync(seriesId, "UPDATE PhotoSeries SET State = 1, ChangedAtUtc = $now WHERE Id = $id AND State = 2;", ct);

    private async Task SetStateAsync(int seriesId, string sql, CancellationToken ct)
    {
        var library = await WriteAsync((c, tx) =>
        {
            var changed = SeriesCatalog.Execute(c, tx, sql, ("$id", seriesId), ("$now", SeriesCatalog.ToUnix(DateTime.UtcNow)));
            return changed > 0 ? LibraryOf(c, tx, seriesId) : null;
        }, ct).ConfigureAwait(false);
        if (library is { } lib)
        {
            _messenger.Send(new SeriesChangedMessage(lib, SeriesChangeKind.State, [seriesId]));
        }
    }

    public async Task<int> ExcludeItemsAsync(int seriesId, IReadOnlyCollection<int> fileIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fileIds);
        var (count, library) = await WriteAsync((c, tx) =>
        {
            var n = 0;
            foreach (var id in fileIds.Distinct())
            {
                n += SeriesCatalog.Execute(c, tx, "UPDATE PhotoSeriesItems SET Origin = 2 WHERE SeriesId = $s AND FileId = $f AND Origin <> 2;", ("$s", seriesId), ("$f", id));
            }

            if (n > 0)
            {
                RefreshCounts(c, tx, seriesId);
            }

            return (n, n > 0 ? LibraryOf(c, tx, seriesId) : null);
        }, ct).ConfigureAwait(false);
        if (library is { } lib)
        {
            _messenger.Send(new SeriesChangedMessage(lib, SeriesChangeKind.Items, [seriesId]));
        }

        return count;
    }

    public async Task<int> AddItemsAsync(int seriesId, IReadOnlyCollection<int> fileIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fileIds);
        var (count, library, touched) = await WriteAsync((c, tx) =>
        {
            var n = 0;
            var others = new SortedSet<int>();
            foreach (var id in fileIds.Distinct())
            {
                // nur vorhandene Bilder aus dem Ordner der Serie, keine Ergebnisse und keine Fassungen (Nachtrag 0.5.54); ein
                // herausgenommenes kommt als „hinzugefügt“ zurück
                var added = SeriesCatalog.Execute(c, tx, """
                    INSERT INTO PhotoSeriesItems (SeriesId, FileId, Position, Role, Origin)
                    SELECT s.Id, f.Id, COALESCE((SELECT MAX(x.Position) + 1 FROM PhotoSeriesItems x WHERE x.SeriesId = s.Id), 0), NULL, 1
                    FROM PhotoSeries s JOIN Files f ON f.FolderId = s.FolderId AND f.LibraryId = s.LibraryId
                    WHERE s.Id = $s AND f.Id = $f AND f.MediaType = 0 AND f.Missing = 0
                      AND NOT EXISTS (SELECT 1 FROM MergedPhotos m WHERE m.FileId = f.Id AND m.Tools <> 'extern-abgelehnt')
                      AND NOT EXISTS (SELECT 1 FROM PhotoVariants v WHERE v.FileId = f.Id)
                    ON CONFLICT(SeriesId, FileId) DO UPDATE SET Origin = 1 WHERE Origin = 2;
                    """, ("$s", seriesId), ("$f", id));
                if (added == 0)
                {
                    continue;
                }

                n += added;

                // ein Foto gehört höchstens einer Serie: aus jeder anderen herausnehmen (bleibt dort gemerkt, Nachtrag 0.5.54)
                foreach (var other in SeriesWith(c, tx, id, seriesId))
                {
                    SeriesCatalog.Execute(c, tx, "UPDATE PhotoSeriesItems SET Origin = 2 WHERE SeriesId = $o AND FileId = $f AND Origin <> 2;", ("$o", other), ("$f", id));
                    others.Add(other);
                }
            }

            if (n > 0)
            {
                RefreshCounts(c, tx, seriesId);
                foreach (var other in others)
                {
                    RefreshCounts(c, tx, other);
                }
            }

            return (n, n > 0 ? LibraryOf(c, tx, seriesId) : null, others);
        }, ct).ConfigureAwait(false);
        if (library is { } lib)
        {
            _messenger.Send(new SeriesChangedMessage(lib, SeriesChangeKind.Items, [seriesId, .. touched]));
        }

        return count;
    }

    /// <summary>Andere Serien, in denen die Datei (nicht herausgenommen) steht.</summary>
    private static List<int> SeriesWith(SqliteConnection c, SqliteTransaction tx, int fileId, int exceptSeriesId)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT SeriesId FROM PhotoSeriesItems WHERE FileId = $f AND SeriesId <> $s AND Origin <> 2;";
        cmd.Parameters.AddWithValue("$f", fileId);
        cmd.Parameters.AddWithValue("$s", exceptSeriesId);
        var list = new List<int>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(r.GetInt32(0));
        }

        return list;
    }

    public async Task<MergeRequest?> CreateMergeRequestAsync(int seriesId, bool background = false, CancellationToken ct = default)
    {
        var series = await GetAsync(seriesId, ct).ConfigureAwait(false);
        if (series is null || !IsBuilt(series.SuggestedMethod))
        {
            return null;
        }

        var items = await GetItemsAsync(seriesId, includeExcluded: false, ct).ConfigureAwait(false);
        if (items.Count < MergeLimits.MinSources)
        {
            return null;
        }

        var projection = series.SuggestedProjection ?? PanoramaProjection.Auto;
        return new MergeRequest(items.Select(i => i.FileId).ToList(), series.SuggestedMethod, new MergeOptions(Projection: projection), seriesId,
            Quiet: background, Background: background);
    }

    public Task<SeriesSettings> LoadSettingsAsync(CancellationToken ct = default) => settings.LoadAsync(ct);

    public async Task SaveSettingsAsync(SeriesSettings value, CancellationToken ct = default)
    {
        await settings.SaveAsync(value, ct).ConfigureAwait(false);
        index?.RequestPass(); // Regeln geändert: die Ordner-Signatur enthält sie — alle Ordner werden neu erkannt
    }

    public Task RedetectAsync(int? libraryId = null, CancellationToken ct = default)
        => index?.RedetectAsync(libraryId, ct) ?? Task.CompletedTask;

    public async Task<bool> DetachExternalResultAsync(int resultFileId, CancellationToken ct = default)
    {
        var (seriesId, library) = await WriteAsync<(int? SeriesId, int? Library)>((c, tx) =>
        {
            int? series = null, lib = null;
            using (var read = c.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = "SELECT m.SeriesId, f.LibraryId FROM MergedPhotos m JOIN Files f ON f.Id = m.FileId WHERE m.FileId = $id AND m.Tools = $tools;";
                read.Parameters.AddWithValue("$id", resultFileId);
                read.Parameters.AddWithValue("$tools", Lumora.Services.Merge.MergedPhotoInfo.ExternalTools);
                using var r = read.ExecuteReader();
                if (!r.Read())
                {
                    return (null, null);
                }

                series = r.IsDBNull(0) ? null : r.GetInt32(0);
                lib = r.GetInt32(1);
            }

            // Grabstein statt Löschen: die Suche nach vorhandenen Ergebnissen überspringt jede Datei mit MergedPhotos-Zeile — die Datei wird
            // nie wieder zugeordnet; als Foto einer Serie zählt sie wieder (Stufe A und „Zur Serie hinzufügen“ lassen nur echte Ergebnisse aus)
            SeriesCatalog.Execute(c, tx, "DELETE FROM MergedPhotoSources WHERE ResultFileId = $id;", ("$id", resultFileId));
            SeriesCatalog.Execute(c, tx, "UPDATE MergedPhotos SET Tools = $rejected, SeriesId = NULL, SourceCount = 0 WHERE FileId = $id;",
                ("$id", resultFileId), ("$rejected", Lumora.Services.Merge.MergedPhotoInfo.RejectedExternalTools));
            return (series, lib);
        }, ct).ConfigureAwait(false);
        if (library is not { } libraryId)
        {
            return false;
        }

        _messenger.Send(new SeriesChangedMessage(libraryId, SeriesChangeKind.State, seriesId is { } id ? [id] : []));
        return true;
    }

    // ------------------------------------------------------------------ intern

    private async Task<T> WriteAsync<T>(Func<SqliteConnection, SqliteTransaction, T> work, CancellationToken ct)
        => await Task.Run(async () =>
        {
            using var connection = factory.OpenSqliteConnection();
            using var tx = await factory.BusyRetry.BeginTransactionAsync(connection, ct).ConfigureAwait(false);
            var result = work(connection, tx);
            tx.Commit();
            return result;
        }, ct).ConfigureAwait(false);

    private static int? LibraryOf(SqliteConnection c, SqliteTransaction tx, int seriesId)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT LibraryId FROM PhotoSeries WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", seriesId);
        return cmd.ExecuteScalar() is long id ? (int)id : null;
    }

    /// <summary>Zahl, Titelbild und Zeitspanne nach „herausnehmen“ bzw. „hinzufügen“ (Zeitspanne seit Nachtrag 0.5.54).</summary>
    private static void RefreshCounts(SqliteConnection c, SqliteTransaction tx, int seriesId)
        => SeriesCatalog.Execute(c, tx, $"""
            UPDATE PhotoSeries SET
                ItemCount = (SELECT COUNT(*) FROM PhotoSeriesItems i WHERE i.SeriesId = PhotoSeries.Id AND i.Origin <> 2),
                CoverFileId = {SeriesCatalog.CoverSubquery},
                FirstCapturedAt = (SELECT MIN(f.CapturedAt) FROM PhotoSeriesItems i JOIN Files f ON f.Id = i.FileId WHERE i.SeriesId = PhotoSeries.Id AND i.Origin <> 2),
                LastCapturedAt = (SELECT MAX(f.CapturedAt) FROM PhotoSeriesItems i JOIN Files f ON f.Id = i.FileId WHERE i.SeriesId = PhotoSeries.Id AND i.Origin <> 2),
                ChangedAtUtc = $now
            WHERE Id = $id;
            """, ("$id", seriesId), ("$now", SeriesCatalog.ToUnix(DateTime.UtcNow)));

    /// <summary>WHERE-Teil für Serien (Alias s, Ordner d) und die Parameter.</summary>
    private static (string Where, List<(string Name, object Value)> Parameters) Filter(SqliteConnection connection, SeriesScope scope, IReadOnlySet<SeriesKind>? kinds,
        SeriesStateFilter? state, double minConfidence)
    {
        var parameters = new List<(string, object)> { ("$lib", scope.LibraryId), ("$min", minConfidence) };
        var where = "WHERE s.LibraryId = $lib AND s.Confidence >= $min AND s.ItemCount >= 2";
        if (scope.FolderId is { } folder)
        {
            parameters.Add(("$folder", folder));
            if (scope.IncludeSubfolders && FolderPath(connection, folder) is { } path)
            {
                parameters.Add(("$prefix", SeriesSql.SubfolderPrefix(path)));
                where += " AND (s.FolderId = $folder OR d.Path LIKE $prefix ESCAPE '\\')";
            }
            else
            {
                where += " AND s.FolderId = $folder";
            }
        }

        if (kinds is { Count: > 0 })
        {
            where += " AND s.Kind IN (" + string.Join(",", kinds.Select(k => ((int)k).ToString(CultureInfo.InvariantCulture))) + ")";
        }

        where += state switch
        {
            SeriesStateFilter.New => $" AND s.State = 0 AND NOT {SeriesSql.Merged("s")}",
            SeriesStateFilter.Open => $" AND s.State <> 2 AND NOT {SeriesSql.Merged("s")}",
            SeriesStateFilter.Merged => $" AND s.State <> 2 AND {SeriesSql.Merged("s")}",
            SeriesStateFilter.Dismissed => " AND s.State = 2",
            SeriesStateFilter.All => " AND s.State <> 2",
            _ => string.Empty, // null: alle Zustände (Flyout zählt selbst)
        };
        return (where, parameters);
    }

    private static (string Condition, List<(string Name, object Value)> Parameters) ResultScope(SqliteConnection connection, SeriesScope scope)
    {
        var parameters = new List<(string, object)> { ("$lib", scope.LibraryId) };
        if (scope.FolderId is not { } folder)
        {
            return ("rz.LibraryId = $lib", parameters);
        }

        parameters.Add(("$folder", folder));
        if (scope.IncludeSubfolders && FolderPath(connection, folder) is { } path)
        {
            parameters.Add(("$prefix", SeriesSql.SubfolderPrefix(path)));
            return ("rz.LibraryId = $lib AND (rz.FolderId = $folder OR rz.FolderId IN (SELECT dz.Id FROM Folders dz WHERE dz.LibraryId = $lib AND dz.Path LIKE $prefix ESCAPE '\\'))", parameters);
        }

        return ("rz.FolderId = $folder", parameters);
    }

    private static string? FolderPath(SqliteConnection connection, int folderId)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Path FROM Folders WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", folderId);
        return cmd.ExecuteScalar() as string;
    }

    private static List<SeriesSummary> Load(SqliteConnection connection, string where, List<(string Name, object Value)> parameters, CancellationToken ct)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT s.Id, s.LibraryId, s.FolderId, s.Kind, s.SuggestedMethod, s.SuggestedProjection, s.Confidence, s.ItemCount, s.FirstCapturedAt,
                   s.LastCapturedAt, (SELECT f.CameraModel FROM Files f WHERE f.Id = s.CoverFileId), s.ReasonsJson,
                   CASE WHEN EXISTS (SELECT 1 FROM Files f WHERE f.Id = s.CoverFileId) THEN s.CoverFileId END,
                   s.Signature, s.State, {SeriesSql.Merged("s")}
            FROM PhotoSeries s JOIN Folders d ON d.Id = s.FolderId
            {where};
            """;
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        var list = new List<SeriesSummary>();
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                ct.ThrowIfCancellationRequested();
                list.Add(new SeriesSummary(
                    r.GetInt32(0),
                    r.GetInt32(1),
                    r.GetInt32(2),
                    (SeriesKind)r.GetInt32(3),
                    (MergeMethod)r.GetInt32(4),
                    r.IsDBNull(5) ? null : (PanoramaProjection)r.GetInt32(5),
                    r.GetDouble(6),
                    r.GetInt32(7),
                    r.IsDBNull(8) ? null : SeriesCatalog.FromUnix(r.GetInt64(8)),
                    r.IsDBNull(9) ? null : SeriesCatalog.FromUnix(r.GetInt64(9)),
                    r.IsDBNull(10) ? null : r.GetString(10),
                    ParseReasons(r.GetString(11)),
                    r.IsDBNull(12) ? null : r.GetInt32(12),
                    r.GetString(13),
                    (SeriesState)r.GetInt32(14),
                    r.GetInt64(15) != 0,
                    []));
            }
        }

        if (list.Count == 0)
        {
            return list;
        }

        // Ergebnisse je Serie (eigene SeriesId oder Quellen der Serie), neueste zuerst
        var ids = list.Select(s => s.Id).ToList();
        var results = ids.ToDictionary(id => id, _ => new List<int>());
        foreach (var chunk in ids.Chunk(400))
        {
            using var rc = connection.CreateCommand();
            rc.CommandText = $"""
                SELECT DISTINCT x.SeriesId, x.ResultFileId, x.CreatedAtUtc FROM (
                    SELECT m.SeriesId AS SeriesId, m.FileId AS ResultFileId, m.CreatedAtUtc AS CreatedAtUtc FROM MergedPhotos m WHERE m.SeriesId IN ({string.Join(',', chunk)})
                    UNION
                    SELECT i.SeriesId, ms.ResultFileId, m.CreatedAtUtc FROM PhotoSeriesItems i
                    JOIN MergedPhotoSources ms ON ms.SourceFileId = i.FileId JOIN MergedPhotos m ON m.FileId = ms.ResultFileId
                    WHERE i.SeriesId IN ({string.Join(',', chunk)}) AND i.Origin <> 2) x
                ORDER BY x.CreatedAtUtc DESC, x.ResultFileId DESC;
                """;
            using var r = rc.ExecuteReader();
            while (r.Read())
            {
                if (results.TryGetValue(r.GetInt32(0), out var listOf) && !listOf.Contains(r.GetInt32(1)))
                {
                    listOf.Add(r.GetInt32(1));
                }
            }
        }

        return list.Select(s => s with { ResultFileIds = results[s.Id] }).ToList();
    }

    private static IReadOnlyList<string> ParseReasons(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
