namespace Lumora.Services.Scanning;

/// <summary>
/// Serien über „Neu aufbauen“ (ADR-0078 Punkt 11, Stufe 2). <c>PhotoSeries</c> hängt am Ordner, <c>PhotoSeriesItems</c> an Serie
/// und Datei — beide löscht die Kaskade mit den alten Ordner- und Files-Zeilen. Erkannte Serien rechnet die Erkennung neu
/// (die Ordner-Stände in <c>SeriesFolderScans</c> gehen mit den Ordnern); mitgetragen wird nur der Benutzerzustand: Serien, die
/// gesehen oder verworfen sind, die von Hand angepasst wurden (Origin 1/2) oder auf die eine gesicherte Datei-Verknüpfung zeigt
/// (<c>FileLinkUndo</c> 8/9) — mit allen ihren Fotos, damit die nächste Erkennung sie über den Abgleich (≥ 50 % gemeinsame Fotos)
/// wiederfindet und den Zustand behält. Zuordnung über die Ordner- und Dateipfade wie bei den übrigen Benutzerdaten; neue
/// Serien-Ids werden mengenbasiert hinter der höchsten bisherigen vergeben (AUTOINCREMENT — alte Ids nie wieder). Dazu die
/// Serie zusammengefügter Ergebnisse (<c>MergedPhotos.SeriesId</c>) und die Ziele gesicherter Datei-Verknüpfungen 8/9; was
/// kein Gegenstück hat, verfällt.
/// </summary>
public sealed partial class UserDataCarryOver
{
    // Dateien in mitgetragenen Serien (CaptureFilesSql nimmt sie mit auf, damit pv_carry_map sie zuordnet)
    internal const string SeriesFileCondition = """
        EXISTS (SELECT 1 FROM PhotoSeriesItems si JOIN PhotoSeries ps ON ps.Id = si.SeriesId WHERE si.FileId = f.Id
                AND (ps.State <> 0
                     OR EXISTS (SELECT 1 FROM PhotoSeriesItems sj WHERE sj.SeriesId = ps.Id AND sj.Origin <> 0)
                     OR EXISTS (SELECT 1 FROM FileLinkUndo su WHERE su.Kind IN (8, 9) AND su.TargetId = ps.Id)))
        """;

    private const string ParkSeriesSql = """
        DROP TABLE IF EXISTS temp.pv_carry_series;
        DROP TABLE IF EXISTS temp.pv_carry_series_items;
        DROP TABLE IF EXISTS temp.pv_carry_series_results;
        DROP TABLE IF EXISTS temp.pv_carry_series_undo;
        CREATE TEMP TABLE pv_carry_series(
            OldSeriesId         INTEGER PRIMARY KEY,
            FolderKey           TEXT NOT NULL,
            Kind                INTEGER NOT NULL,
            SuggestedMethod     INTEGER NOT NULL,
            SuggestedProjection INTEGER,
            Confidence          REAL NOT NULL,
            ReasonsJson         TEXT NOT NULL,
            FirstCapturedAt     INTEGER,
            LastCapturedAt      INTEGER,
            Signature           TEXT NOT NULL,
            State               INTEGER NOT NULL,
            DetectorVersion     INTEGER NOT NULL,
            DetectedAtUtc       INTEGER NOT NULL,
            ChangedAtUtc        INTEGER NOT NULL,
            NewFolderId         INTEGER,
            NewSeriesId         INTEGER);
        INSERT INTO temp.pv_carry_series(OldSeriesId, FolderKey, Kind, SuggestedMethod, SuggestedProjection, Confidence, ReasonsJson,
                                         FirstCapturedAt, LastCapturedAt, Signature, State, DetectorVersion, DetectedAtUtc, ChangedAtUtc)
            SELECT s.Id, pv_casefold(d.Path), s.Kind, s.SuggestedMethod, s.SuggestedProjection, s.Confidence, s.ReasonsJson,
                   s.FirstCapturedAt, s.LastCapturedAt, s.Signature, s.State, s.DetectorVersion, s.DetectedAtUtc, s.ChangedAtUtc
            FROM PhotoSeries s JOIN Folders d ON d.Id = s.FolderId
            WHERE s.LibraryId = $lib
              AND (s.State <> 0
                   OR EXISTS (SELECT 1 FROM PhotoSeriesItems i WHERE i.SeriesId = s.Id AND i.Origin <> 0)
                   OR EXISTS (SELECT 1 FROM FileLinkUndo u WHERE u.Kind IN (8, 9) AND u.TargetId = s.Id));
        CREATE TEMP TABLE pv_carry_series_items(
            OldSeriesId INTEGER NOT NULL,
            OldFileId   INTEGER NOT NULL,
            Position    INTEGER NOT NULL,
            Role        TEXT,
            Origin      INTEGER NOT NULL,
            PRIMARY KEY(OldSeriesId, OldFileId)) WITHOUT ROWID;
        INSERT INTO temp.pv_carry_series_items(OldSeriesId, OldFileId, Position, Role, Origin)
            SELECT i.SeriesId, i.FileId, i.Position, i.Role, i.Origin FROM PhotoSeriesItems i
            WHERE i.SeriesId IN (SELECT OldSeriesId FROM temp.pv_carry_series);
        CREATE TEMP TABLE pv_carry_series_results(
            OldResultId INTEGER PRIMARY KEY,
            OldSeriesId INTEGER NOT NULL);
        INSERT INTO temp.pv_carry_series_results(OldResultId, OldSeriesId)
            SELECT m.FileId, m.SeriesId FROM MergedPhotos m
            WHERE m.SeriesId IN (SELECT OldSeriesId FROM temp.pv_carry_series);
        CREATE TEMP TABLE pv_carry_series_undo(
            UndoId      INTEGER PRIMARY KEY,
            OldSeriesId INTEGER NOT NULL);
        INSERT INTO temp.pv_carry_series_undo(UndoId, OldSeriesId)
            SELECT u.Id, u.TargetId FROM FileLinkUndo u JOIN PhotoSeries s ON s.Id = u.TargetId
            WHERE u.Kind IN (8, 9) AND s.LibraryId = $lib;
        """;

    private const string RestoreSeriesSql = """
        UPDATE temp.pv_carry_series SET NewFolderId = (SELECT nf.FolderId FROM temp.pv_carry_folders nf WHERE nf.FolderKey = pv_carry_series.FolderKey);
        UPDATE temp.pv_carry_series SET NewSeriesId =
            MAX(COALESCE((SELECT seq FROM sqlite_sequence WHERE name = 'PhotoSeries'), 0), COALESCE((SELECT MAX(Id) FROM PhotoSeries), 0))
            + (SELECT COUNT(*) FROM temp.pv_carry_series c2 WHERE c2.NewFolderId IS NOT NULL AND c2.OldSeriesId <= pv_carry_series.OldSeriesId)
        WHERE NewFolderId IS NOT NULL;
        INSERT INTO PhotoSeries(Id, LibraryId, FolderId, Kind, SuggestedMethod, SuggestedProjection, Confidence, ReasonsJson, ItemCount,
                                FirstCapturedAt, LastCapturedAt, CoverFileId, Signature, State, DetectorVersion, DetectedAtUtc, ChangedAtUtc)
            SELECT c.NewSeriesId, $lib, c.NewFolderId, c.Kind, c.SuggestedMethod, c.SuggestedProjection, c.Confidence, c.ReasonsJson, 0,
                   c.FirstCapturedAt, c.LastCapturedAt, NULL, c.Signature, c.State, c.DetectorVersion, c.DetectedAtUtc, c.ChangedAtUtc
            FROM temp.pv_carry_series c WHERE c.NewSeriesId IS NOT NULL
            ORDER BY c.NewSeriesId;
        INSERT OR IGNORE INTO PhotoSeriesItems(SeriesId, FileId, Position, Role, Origin)
            SELECT c.NewSeriesId, m.NewFileId, i.Position, i.Role, i.Origin
            FROM temp.pv_carry_series_items i
            CROSS JOIN temp.pv_carry_series c ON c.OldSeriesId = i.OldSeriesId
            CROSS JOIN temp.pv_carry_map m ON m.OldFileId = i.OldFileId
            CROSS JOIN Files f ON f.Id = m.NewFileId
            WHERE c.NewSeriesId IS NOT NULL AND f.FolderId = c.NewFolderId;
        DELETE FROM PhotoSeries WHERE Id IN (SELECT NewSeriesId FROM temp.pv_carry_series WHERE NewSeriesId IS NOT NULL)
            AND NOT EXISTS (SELECT 1 FROM PhotoSeriesItems i WHERE i.SeriesId = PhotoSeries.Id);
        UPDATE PhotoSeries SET
            ItemCount = (SELECT COUNT(*) FROM PhotoSeriesItems i WHERE i.SeriesId = PhotoSeries.Id AND i.Origin <> 2),
            CoverFileId = (SELECT i.FileId FROM PhotoSeriesItems i JOIN Files f ON f.Id = i.FileId WHERE i.SeriesId = PhotoSeries.Id AND i.Origin <> 2
                           ORDER BY COALESCE(f.CapturedAt, f.ModifiedAtUtc), i.Position, i.FileId LIMIT 1)
        WHERE Id IN (SELECT NewSeriesId FROM temp.pv_carry_series WHERE NewSeriesId IS NOT NULL);
        UPDATE MergedPhotos SET SeriesId = c.NewSeriesId
            FROM temp.pv_carry_series_results r
            CROSS JOIN temp.pv_carry_map m ON m.OldFileId = r.OldResultId
            CROSS JOIN temp.pv_carry_series c ON c.OldSeriesId = r.OldSeriesId
            WHERE MergedPhotos.FileId = m.NewFileId AND c.NewSeriesId IS NOT NULL
              AND EXISTS (SELECT 1 FROM PhotoSeries s WHERE s.Id = c.NewSeriesId);
        UPDATE FileLinkUndo SET TargetId = c.NewSeriesId
            FROM temp.pv_carry_series_undo u CROSS JOIN temp.pv_carry_series c ON c.OldSeriesId = u.OldSeriesId
            WHERE FileLinkUndo.Id = u.UndoId AND c.NewSeriesId IS NOT NULL AND EXISTS (SELECT 1 FROM PhotoSeries s WHERE s.Id = c.NewSeriesId);
        DELETE FROM FileLinkUndo WHERE Id IN (
            SELECT u.UndoId FROM temp.pv_carry_series_undo u LEFT JOIN temp.pv_carry_series c ON c.OldSeriesId = u.OldSeriesId
            WHERE c.NewSeriesId IS NULL OR NOT EXISTS (SELECT 1 FROM PhotoSeries s WHERE s.Id = c.NewSeriesId));
        DROP TABLE IF EXISTS temp.pv_carry_series;
        DROP TABLE IF EXISTS temp.pv_carry_series_items;
        DROP TABLE IF EXISTS temp.pv_carry_series_results;
        DROP TABLE IF EXISTS temp.pv_carry_series_undo;
        """;

    private void ParkSeries() => Execute(_connection, _transaction, ParkSeriesSql, _libraryId);

    private void RestoreSeries() => Execute(_connection, _transaction, RestoreSeriesSql, _libraryId);
}
