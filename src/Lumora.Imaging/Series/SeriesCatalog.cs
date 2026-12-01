using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Lumora.Domain.Enums;
using Lumora.Services.Metadata;

namespace Lumora.Imaging.Series;

/// <summary>
/// Stand eines Ordners für die Erkennung (Signatur aus dem Katalog, gespeicherter Stand). Der gespeicherte Stand trägt hinter der
/// Signatur Anhänge: „|o{n}“ = so viele Kandidaten lagen nur online bzw. waren nicht erreichbar, „|r{n}“ = so oft fehlte etwas, das
/// lokal hätte gelesen werden können (Datei gesperrt, Bildprüfung ausgefallen — Nachtrag 0.5.54). Beides prüft der erste Durchgang
/// jeder Sitzung neu.
/// </summary>
internal sealed record SeriesFolderState(int FolderId, int LibraryId, string Path, int Images, string Signature, string? Stored)
{
    public string Name => System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(Path));

    /// <summary>Ohne die Anhänge „|o…“ und „|r…“.</summary>
    public string? StoredBase => Stored is null ? null : string.Join('|', Stored.Split('|').Where(p => Marker(p) is null));

    /// <summary>Beim letzten Lauf lagen so viele Kandidaten nur online bzw. waren nicht erreichbar.</summary>
    public int StoredNotLocal => MarkerValue('o');

    /// <summary>Beim letzten Lauf fehlte so oft etwas Lokales (gesperrte Datei, Bildprüfung nicht möglich).</summary>
    public int StoredIncomplete => MarkerValue('r');

    /// <summary>Gespeicherter Stand: Signatur plus Anhänge (nur, wenn es etwas nachzuholen gibt).</summary>
    public static string Compose(string signature, int notLocal, int incomplete)
        => string.Create(CultureInfo.InvariantCulture, $"{signature}{(notLocal > 0 ? $"|o{notLocal}" : string.Empty)}{(incomplete > 0 ? $"|r{incomplete}" : string.Empty)}");

    private int MarkerValue(char kind)
        => Stored?.Split('|').Select(Marker).FirstOrDefault(m => m is { } x && x.Kind == kind) is { } found ? found.Value : 0;

    /// <summary>Ein Anhang „o12“ bzw. „r3“ (sonst null — die Teile der Signatur beginnen nie so).</summary>
    private static (char Kind, int Value)? Marker(string part)
        => part.Length >= 2 && part[0] is 'o' or 'r' && int.TryParse(part.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? (part[0], n) : null;
}

/// <summary>Eine Katalogzeile der Erkennung mit Pfad und Änderungszeit.</summary>
internal sealed record SeriesPhotoRow(SeriesPhoto Photo, string FullPath, DateTime ModifiedAtUtc, bool DetailsValid);

/// <summary>
/// Katalog-Zugriff der Serien-Erkennung (rohe SQL über die Lese- bzw. eine Schreibverbindung, ADR-0004): Ordner-Signaturen,
/// Fotos eines Ordners samt gültiger Aufnahmeangaben, gespeicherte Serien, Schreiben eines Abgleichs in EINER Transaktion
/// (Aufnahmeangaben, Serien, Fotos, vorhandene Ergebnisse, Ordner-Stand). Nur Zahlen ins Protokoll.
/// </summary>
internal static class SeriesCatalog
{
    private static readonly JsonSerializerOptions Json = new();

    /// <summary>Ordner mit Bildern (Signatur) und Ordner mit gespeichertem Stand, die keine Bilder mehr haben.</summary>
    public static List<SeriesFolderState> LoadFolderStates(SqliteConnection connection, string settingsFingerprint)
    {
        var list = new List<SeriesFolderState>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT d.Id, d.LibraryId, d.Path, a.n, a.maxId, a.maxMod, a.dated, a.sumCaptured, a.cameras, s.Signature
            FROM (SELECT f.FolderId AS FolderId, COUNT(*) AS n, MAX(f.Id) AS maxId, MAX(f.ModifiedAtUtc) AS maxMod, COUNT(f.CapturedAt) AS dated,
                         TOTAL(f.CapturedAt) AS sumCaptured, COUNT(f.CameraModel) AS cameras
                  FROM Files f WHERE f.MediaType = 0 AND f.Missing = 0 GROUP BY f.FolderId) a
            JOIN Folders d ON d.Id = a.FolderId
            LEFT JOIN SeriesFolderScans s ON s.FolderId = d.Id
            UNION ALL
            SELECT d.Id, d.LibraryId, d.Path, 0, 0, 0, 0, 0, 0, s.Signature
            FROM SeriesFolderScans s JOIN Folders d ON d.Id = s.FolderId
            WHERE NOT EXISTS (SELECT 1 FROM Files f WHERE f.FolderId = d.Id AND f.MediaType = 0 AND f.Missing = 0)
            ORDER BY 1;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var images = r.GetInt32(3);
            var signature = string.Create(CultureInfo.InvariantCulture,
                $"{images}:{r.GetInt64(4)}:{r.GetInt64(5)}:{r.GetInt64(6)}:{r.GetDouble(7):R}:{r.GetInt64(8)}|v{SeriesLimits.DetectorVersion}|{settingsFingerprint}");
            list.Add(new SeriesFolderState(r.GetInt32(0), r.GetInt32(1), r.GetString(2), images, signature, r.IsDBNull(9) ? null : r.GetString(9)));
        }

        return list;
    }

    /// <summary>
    /// Bilder des Ordners ohne fehlende, ohne zusammengefügte Ergebnisse und ohne Fassungen (ADR-0078 Punkt 4, Stufe A) — mit den
    /// gespeicherten Aufnahmeangaben (gültig für die Änderungszeit) und der Zahl der Gesichter.
    /// </summary>
    public static List<SeriesPhotoRow> LoadPhotos(SqliteConnection connection, int folderId, string folderPath)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT f.Id, f.Name, f.Extension, f.CapturedAt, f.CameraModel, f.Width, f.Height, f.ModifiedAtUtc,
                   c.SourceModifiedAtUtc, c.SubSecMs, c.ExposureTime, c.FNumber, c.Iso, c.ExposureBias, c.ExposureMode, c.FocalLength35,
                   c.FocusDistance, c.GimbalYaw, c.GimbalPitch, c.GimbalRoll, c.FlightYaw,
                   (SELECT COUNT(*) FROM Faces x WHERE x.FileId = f.Id)
            FROM Files f
            LEFT JOIN FileCaptureDetails c ON c.FileId = f.Id
            WHERE f.FolderId = $folder AND f.MediaType = 0 AND f.Missing = 0
              AND NOT EXISTS (SELECT 1 FROM MergedPhotos m WHERE m.FileId = f.Id AND m.Tools <> 'extern-abgelehnt')
              AND NOT EXISTS (SELECT 1 FROM PhotoVariants v WHERE v.FileId = f.Id)
            ORDER BY f.Id;
            """;
        cmd.Parameters.AddWithValue("$folder", folderId);
        var list = new List<SeriesPhotoRow>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var modified = FromUnix(r.GetInt64(7));
            var valid = !r.IsDBNull(8) && r.GetInt64(8) == r.GetInt64(7);
            CaptureDetails? details = valid
                ? new CaptureDetails(Int(r, 9), Dbl(r, 10), Dbl(r, 11), Int(r, 12), Dbl(r, 13), Int(r, 14), Dbl(r, 15), Dbl(r, 16), Dbl(r, 17), Dbl(r, 18), Dbl(r, 19), Dbl(r, 20))
                : null;
            var name = r.GetString(1);
            var photo = new SeriesPhoto(
                r.GetInt32(0),
                name,
                r.GetString(2),
                r.IsDBNull(3) ? null : FromUnix(r.GetInt64(3)),
                r.IsDBNull(4) ? null : r.GetString(4),
                Int(r, 5),
                Int(r, 6),
                SeriesPhotoAccess.Local,
                details,
                r.GetInt32(21));
            list.Add(new SeriesPhotoRow(photo, System.IO.Path.Combine(folderPath, name), modified, valid));
        }

        return list;
    }

    /// <summary>Alle Bilder des Ordners mit Katalogzeile — auch „fehlt“-markierte (deren Handarbeit bleibt beim Abgleich).</summary>
    public static HashSet<int> LoadFolderFileIds(SqliteConnection connection, int folderId, SqliteTransaction? tx = null)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT Id FROM Files WHERE FolderId = $folder AND MediaType = 0;";
        cmd.Parameters.AddWithValue("$folder", folderId);
        var set = new HashSet<int>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            set.Add(r.GetInt32(0));
        }

        return set;
    }

    /// <summary>
    /// Titelbild einer Serie (Alias <c>PhotoSeries</c> in einem UPDATE): das früheste nicht herausgenommene Foto nach Aufnahmezeit,
    /// dann Stelle — dieselbe Regel in Erkennung, „Serie anpassen“ und Rückkehr aus dem Papierkorb.
    /// </summary>
    public const string CoverSubquery = """
        (SELECT i.FileId FROM PhotoSeriesItems i JOIN Files f ON f.Id = i.FileId WHERE i.SeriesId = PhotoSeries.Id AND i.Origin <> 2
         ORDER BY COALESCE(f.CapturedAt, f.ModifiedAtUtc), i.Position, i.FileId LIMIT 1)
        """;

    /// <summary>
    /// Gespeicherte Serien des Ordners mit ihren Fotos — die Erkennung liest sie in ihrer Schreib-Transaktion (<paramref name="tx"/>,
    /// Nachtrag 0.5.54), damit eine gleichzeitige Änderung des Benutzers nicht von einem älteren Stand überschrieben wird.
    /// </summary>
    public static List<(StoredSeries Series, StoredSeriesState Fields)> LoadStored(SqliteConnection connection, int folderId, SqliteTransaction? tx = null)
    {
        var heads = new Dictionary<int, StoredSeriesState>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT Id, State, Kind, SuggestedProjection, Confidence, Signature, ItemCount, SuggestedMethod, ReasonsJson FROM PhotoSeries WHERE FolderId = $folder ORDER BY Id;";
            cmd.Parameters.AddWithValue("$folder", folderId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                heads[r.GetInt32(0)] = new StoredSeriesState(
                    (SeriesState)r.GetInt32(1),
                    (SeriesKind)r.GetInt32(2),
                    r.IsDBNull(3) ? null : (PanoramaProjection)r.GetInt32(3),
                    r.GetDouble(4),
                    r.GetString(5),
                    r.GetInt32(6),
                    (MergeMethod)r.GetInt32(7),
                    r.GetString(8));
            }
        }

        var items = heads.Keys.ToDictionary(id => id, _ => new List<StoredSeriesItem>());
        if (heads.Count > 0)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT i.SeriesId, i.FileId, i.Origin, i.Position, i.Role FROM PhotoSeriesItems i JOIN PhotoSeries s ON s.Id = i.SeriesId WHERE s.FolderId = $folder ORDER BY i.SeriesId, i.Position;";
            cmd.Parameters.AddWithValue("$folder", folderId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (items.TryGetValue(r.GetInt32(0), out var list))
                {
                    list.Add(new StoredSeriesItem(r.GetInt32(1), (SeriesItemOrigin)r.GetInt32(2), r.GetInt32(3), r.IsDBNull(4) ? null : r.GetString(4)));
                }
            }
        }

        return heads.Select(h => (new StoredSeries(h.Key, h.Value.State, items[h.Key], h.Value.Signature, h.Value.Kind), h.Value)).ToList();
    }

    /// <summary>Gültige Vorschaubilder (400 px, aktuelle Dateiversion) der Fotos: FileId → Cache-Datei.</summary>
    public static Dictionary<int, string> LoadThumbnails(SqliteConnection connection, IReadOnlyCollection<int> fileIds, int size)
    {
        var result = new Dictionary<int, string>();
        foreach (var chunk in fileIds.Distinct().Chunk(400))
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"""
                SELECT t.FileId, t.CachePath FROM Thumbnails t JOIN Files f ON f.Id = t.FileId
                WHERE t.FileId IN ({string.Join(',', chunk)}) AND t.Size = $size AND t.Kind = 0 AND t.Status = 2 AND t.SourceModifiedAtUtc = f.ModifiedAtUtc;
                """;
            cmd.Parameters.AddWithValue("$size", size);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (!r.IsDBNull(1))
                {
                    result[r.GetInt32(0)] = r.GetString(1);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Mögliche schon vorhandene Ergebnisse einer Panorama-Serie (ADR-0078 Punkt 4): Fotos derselben Kamera derselben Bibliothek
    /// (auch in anderen Ordnern) mit Aufnahmezeit innerhalb der Serie, die noch kein Ergebnis, keine Fassung, keine Quelle eines
    /// Ergebnisses und kein Foto einer Serie sind.
    /// </summary>
    public static List<SeriesPhoto> LoadResultCandidates(SqliteConnection connection, SqliteTransaction? tx, int libraryId, string camera, DateTime from, DateTime to)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT f.Id, f.Name, f.Extension, f.CapturedAt, f.CameraModel, f.Width, f.Height
            FROM Files f
            WHERE f.LibraryId = $lib AND COALESCE(f.CapturedAt, f.ModifiedAtUtc) BETWEEN $from AND $to AND f.CapturedAt IS NOT NULL
              AND f.MediaType = 0 AND f.Missing = 0 AND f.CameraModel = $camera COLLATE NOCASE
              AND NOT EXISTS (SELECT 1 FROM MergedPhotos m WHERE m.FileId = f.Id)
              AND NOT EXISTS (SELECT 1 FROM PhotoVariants v WHERE v.FileId = f.Id)
              AND NOT EXISTS (SELECT 1 FROM MergedPhotoSources ms WHERE ms.SourceFileId = f.Id)
              AND NOT EXISTS (SELECT 1 FROM PhotoSeriesItems i WHERE i.FileId = f.Id AND i.Origin <> 2);
            """;
        cmd.Parameters.AddWithValue("$lib", libraryId);
        cmd.Parameters.AddWithValue("$from", ToUnix(from));
        cmd.Parameters.AddWithValue("$to", ToUnix(to));
        cmd.Parameters.AddWithValue("$camera", camera);
        var list = new List<SeriesPhoto>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new SeriesPhoto(r.GetInt32(0), r.GetString(1), r.GetString(2), FromUnix(r.GetInt64(3)), r.IsDBNull(4) ? null : r.GetString(4), Int(r, 5), Int(r, 6)));
        }

        return list;
    }

    /// <summary>Aufnahmeangaben einer Datei (Upsert, nur solange die Datei noch dieselbe Version hat).</summary>
    public static void WriteDetails(SqliteConnection connection, SqliteTransaction tx, IReadOnlyList<(int FileId, DateTime Modified, CaptureDetails Details)> rows, DateTime now)
    {
        if (rows.Count == 0)
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO FileCaptureDetails (FileId, SubSecMs, ExposureTime, FNumber, Iso, ExposureBias, ExposureMode, FocalLength35, FocusDistance,
                                            GimbalYaw, GimbalPitch, GimbalRoll, FlightYaw, SourceModifiedAtUtc, ReadAtUtc)
            SELECT $id, $subsec, $time, $fnum, $iso, $bias, $mode, $focal, $dist, $yaw, $pitch, $roll, $flight, $mod, $now
            WHERE EXISTS (SELECT 1 FROM Files WHERE Id = $id AND ModifiedAtUtc = $mod)
            ON CONFLICT(FileId) DO UPDATE SET SubSecMs = excluded.SubSecMs, ExposureTime = excluded.ExposureTime, FNumber = excluded.FNumber,
                Iso = excluded.Iso, ExposureBias = excluded.ExposureBias, ExposureMode = excluded.ExposureMode, FocalLength35 = excluded.FocalLength35,
                FocusDistance = excluded.FocusDistance, GimbalYaw = excluded.GimbalYaw, GimbalPitch = excluded.GimbalPitch,
                GimbalRoll = excluded.GimbalRoll, FlightYaw = excluded.FlightYaw, SourceModifiedAtUtc = excluded.SourceModifiedAtUtc,
                ReadAtUtc = excluded.ReadAtUtc;
            """;
        var p = new Dictionary<string, SqliteParameter>();
        foreach (var name in new[] { "$id", "$subsec", "$time", "$fnum", "$iso", "$bias", "$mode", "$focal", "$dist", "$yaw", "$pitch", "$roll", "$flight", "$mod", "$now" })
        {
            p[name] = cmd.Parameters.AddWithValue(name, DBNull.Value); // Typ je Wert (ganze Zahl bzw. Kommazahl)
        }

        p["$now"].Value = ToUnix(now);
        foreach (var (fileId, modified, d) in rows)
        {
            p["$id"].Value = fileId;
            p["$subsec"].Value = (object?)d.SubSecMs ?? DBNull.Value;
            p["$time"].Value = (object?)d.ExposureTime ?? DBNull.Value;
            p["$fnum"].Value = (object?)d.FNumber ?? DBNull.Value;
            p["$iso"].Value = (object?)d.Iso ?? DBNull.Value;
            p["$bias"].Value = (object?)d.ExposureBias ?? DBNull.Value;
            p["$mode"].Value = (object?)d.ExposureMode ?? DBNull.Value;
            p["$focal"].Value = (object?)d.FocalLength35 ?? DBNull.Value;
            p["$dist"].Value = (object?)d.FocusDistance ?? DBNull.Value;
            p["$yaw"].Value = (object?)d.GimbalYaw ?? DBNull.Value;
            p["$pitch"].Value = (object?)d.GimbalPitch ?? DBNull.Value;
            p["$roll"].Value = (object?)d.GimbalRoll ?? DBNull.Value;
            p["$flight"].Value = (object?)d.FlightYaw ?? DBNull.Value;
            p["$mod"].Value = ToUnix(modified);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Schreibt den Abgleich eines Ordners: Löschen, Aktualisieren (Felder der Erkennung, Zustand bleibt), Anlegen, Fotos neu
    /// (nur, wenn die Datei noch in diesem Ordner liegt). Liefert die Ids der geänderten Serien und die Zuordnung Plan → Id.
    /// </summary>
    public static (List<int> Changed, List<(PlannedSeries Plan, int Id)> Written) WritePlan(
        SqliteConnection connection, SqliteTransaction tx, SeriesFolderState folder, SeriesPlan plan,
        IReadOnlyDictionary<int, StoredSeriesState> before, DateTime now)
    {
        var changed = new List<int>();
        var written = new List<(PlannedSeries, int)>();
        foreach (var id in plan.Delete)
        {
            Execute(connection, tx, "DELETE FROM PhotoSeries WHERE Id = $id;", ("$id", id));
            changed.Add(id);
        }

        foreach (var planned in plan.Keep)
        {
            var active = planned.Items.Where(i => i.Origin != SeriesItemOrigin.Excluded).ToList();
            var signature = SeriesReconciler.Signature(active.Select(i => i.FileId));
            var d = planned.Detected;
            var first = d?.First;
            var last = d?.Last;
            var cover = active.OrderBy(i => i.Position).Select(i => (int?)i.FileId).FirstOrDefault();
            int id;
            if (planned.ExistingId is { } existing)
            {
                id = existing;
                var old = before.GetValueOrDefault(existing);
                if (d is not null)
                {
                    Execute(connection, tx, """
                        UPDATE PhotoSeries SET Kind = $kind, SuggestedMethod = $method, SuggestedProjection = $projection, Confidence = $conf,
                            ReasonsJson = $reasons, ItemCount = $count, FirstCapturedAt = $first, LastCapturedAt = $last, CoverFileId = $cover,
                            Signature = $sig, DetectorVersion = $version, DetectedAtUtc = $now,
                            ChangedAtUtc = CASE WHEN Signature <> $sig OR Kind <> $kind OR IFNULL(SuggestedProjection, -1) <> IFNULL($projection, -1) THEN $now ELSE ChangedAtUtc END
                        WHERE Id = $id;
                        """,
                        ("$id", id), ("$kind", (int)d.Kind), ("$method", (int)d.Method), ("$projection", d.Projection is { } pr ? (int)pr : DBNull.Value),
                        ("$conf", d.Confidence), ("$reasons", JsonSerializer.Serialize(d.Reasons, Json)), ("$count", active.Count),
                        ("$first", first is { } f ? ToUnix(f) : DBNull.Value), ("$last", last is { } l ? ToUnix(l) : DBNull.Value),
                        ("$cover", cover is { } c ? c : DBNull.Value), ("$sig", signature), ("$version", SeriesLimits.DetectorVersion), ("$now", ToUnix(now)));
                }
                else
                {
                    Execute(connection, tx, "UPDATE PhotoSeries SET ItemCount = $count, CoverFileId = $cover, Signature = $sig WHERE Id = $id;",
                        ("$id", id), ("$count", active.Count), ("$cover", cover is { } c ? c : DBNull.Value), ("$sig", signature));
                }

                if (old is null || old.Signature != signature || (d is not null && (old.Kind != d.Kind || old.Projection != d.Projection || Math.Abs(old.Confidence - d.Confidence) > 0.001 || old.Method != d.Method)))
                {
                    changed.Add(id);
                }

                Execute(connection, tx, "DELETE FROM PhotoSeriesItems WHERE SeriesId = $id;", ("$id", id));
            }
            else
            {
                if (d is null)
                {
                    continue;
                }

                using var insert = connection.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO PhotoSeries (LibraryId, FolderId, Kind, SuggestedMethod, SuggestedProjection, Confidence, ReasonsJson, ItemCount,
                                             FirstCapturedAt, LastCapturedAt, CoverFileId, Signature, State, DetectorVersion, DetectedAtUtc, ChangedAtUtc)
                    SELECT $lib, $folder, $kind, $method, $projection, $conf, $reasons, $count, $first, $last, $cover, $sig, 0, $version, $now, $now
                    WHERE EXISTS (SELECT 1 FROM Folders WHERE Id = $folder);
                    SELECT CASE WHEN changes() > 0 THEN last_insert_rowid() ELSE 0 END;
                    """;
                Add(insert, ("$lib", folder.LibraryId), ("$folder", folder.FolderId), ("$kind", (int)d.Kind), ("$method", (int)d.Method),
                    ("$projection", d.Projection is { } pr ? (int)pr : DBNull.Value), ("$conf", d.Confidence),
                    ("$reasons", JsonSerializer.Serialize(d.Reasons, Json)), ("$count", active.Count),
                    ("$first", first is { } f ? ToUnix(f) : DBNull.Value), ("$last", last is { } l ? ToUnix(l) : DBNull.Value),
                    ("$cover", cover is { } c ? c : DBNull.Value), ("$sig", signature), ("$version", SeriesLimits.DetectorVersion), ("$now", ToUnix(now)));
                id = Convert.ToInt32(insert.ExecuteScalar(), CultureInfo.InvariantCulture);
                if (id == 0)
                {
                    continue; // Ordner inzwischen weg
                }

                changed.Add(id);
            }

            using (var items = connection.CreateCommand())
            {
                items.Transaction = tx;
                items.CommandText = """
                    INSERT OR IGNORE INTO PhotoSeriesItems (SeriesId, FileId, Position, Role, Origin)
                    SELECT $series, $file, $pos, $role, $origin WHERE EXISTS (SELECT 1 FROM Files WHERE Id = $file AND FolderId = $folder);
                    """;
                var pSeries = items.Parameters.Add("$series", SqliteType.Integer);
                var pFile = items.Parameters.Add("$file", SqliteType.Integer);
                var pPos = items.Parameters.Add("$pos", SqliteType.Integer);
                var pRole = items.Parameters.Add("$role", SqliteType.Text);
                var pOrigin = items.Parameters.Add("$origin", SqliteType.Integer);
                items.Parameters.AddWithValue("$folder", folder.FolderId);
                pSeries.Value = id;
                foreach (var item in planned.Items)
                {
                    pFile.Value = item.FileId;
                    pPos.Value = item.Position;
                    pRole.Value = (object?)item.Role ?? DBNull.Value;
                    pOrigin.Value = (int)item.Origin;
                    items.ExecuteNonQuery();
                }
            }

            Execute(connection, tx, $"UPDATE PhotoSeries SET CoverFileId = {CoverSubquery} WHERE Id = $id;", ("$id", id));
            written.Add((planned, id));
        }

        return (changed, written);
    }

    /// <summary>
    /// Wie viele andere Bilder derselben Kamera in der Bibliothek genau diese Maße haben (beide Ausrichtungen) — ein Sensor-Format
    /// (hochauflösende Aufnahme) statt eines zusammengesetzten Ergebnisses.
    /// </summary>
    public static int CountSameDimensions(SqliteConnection connection, SqliteTransaction? tx, int libraryId, string camera, int width, int height, int exceptFileId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT COUNT(*) FROM Files f
            WHERE f.LibraryId = $lib AND f.MediaType = 0 AND f.Id <> $except AND f.CameraModel = $camera COLLATE NOCASE
              AND ((f.Width = $w AND f.Height = $h) OR (f.Width = $h AND f.Height = $w));
            """;
        cmd.Parameters.AddWithValue("$lib", libraryId);
        cmd.Parameters.AddWithValue("$except", exceptFileId);
        cmd.Parameters.AddWithValue("$camera", camera);
        cmd.Parameters.AddWithValue("$w", width);
        cmd.Parameters.AddWithValue("$h", height);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Verknüpft eine eigene Datei als schon vorhandenes Ergebnis (<c>MergedPhotos.Tools</c> = „extern“) mit den Fotos der Serie.</summary>
    public static bool LinkExistingResult(SqliteConnection connection, SqliteTransaction tx, int resultFileId, int seriesId, PanoramaProjection? projection,
        IReadOnlyList<int> sources, DateTime now)
    {
        var inserted = Execute(connection, tx, """
            INSERT OR IGNORE INTO MergedPhotos (FileId, Method, Projection, SourceCount, SeriesId, Tools, RecipeJson, CreatedAtUtc, BatchId)
            SELECT $file, 0, $projection, $count, $series, $tools, '{}', $now, 0 WHERE EXISTS (SELECT 1 FROM Files WHERE Id = $file);
            """,
            ("$file", resultFileId), ("$projection", projection is { } p && p != PanoramaProjection.Auto ? (int)p : DBNull.Value),
            ("$count", sources.Count), ("$series", seriesId), ("$tools", Lumora.Services.Merge.MergedPhotoInfo.ExternalTools), ("$now", ToUnix(now)));
        if (inserted == 0)
        {
            return false;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO MergedPhotoSources (ResultFileId, SourceFileId, Position) SELECT $result, $source, $pos WHERE EXISTS (SELECT 1 FROM Files WHERE Id = $source);";
        cmd.Parameters.AddWithValue("$result", resultFileId);
        var pSource = cmd.Parameters.Add("$source", SqliteType.Integer);
        var pPos = cmd.Parameters.Add("$pos", SqliteType.Integer);
        for (var i = 0; i < sources.Count; i++)
        {
            pSource.Value = sources[i];
            pPos.Value = i;
            cmd.ExecuteNonQuery();
        }

        return true;
    }

    /// <summary>
    /// Stand des Ordners merken: Signatur plus Zahl der nicht lokalen Kandidaten („|o“) und der Lücken, die lokal nachzuholen sind
    /// („|r“: gesperrte Datei, Bildprüfung ausgefallen — Nachtrag 0.5.54).
    /// </summary>
    public static void WriteFolderScan(SqliteConnection connection, SqliteTransaction tx, int folderId, string signature, int notLocal, DateTime now, int incomplete = 0)
        => Execute(connection, tx, """
            INSERT INTO SeriesFolderScans (FolderId, Signature, DetectorVersion, ScannedAtUtc)
            SELECT $folder, $sig, $version, $now WHERE EXISTS (SELECT 1 FROM Folders WHERE Id = $folder)
            ON CONFLICT(FolderId) DO UPDATE SET Signature = excluded.Signature, DetectorVersion = excluded.DetectorVersion, ScannedAtUtc = excluded.ScannedAtUtc;
            """,
            ("$folder", folderId), ("$sig", SeriesFolderState.Compose(signature, notLocal, incomplete)),
            ("$version", SeriesLimits.DetectorVersion), ("$now", ToUnix(now)));

    internal static int Execute(SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        Add(cmd, parameters);
        return cmd.ExecuteNonQuery();
    }

    private static void Add(SqliteCommand cmd, params (string Name, object Value)[] parameters)
    {
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }
    }

    internal static long ToUnix(DateTime value) => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)).ToUnixTimeSeconds();

    internal static DateTime FromUnix(long seconds) => DateTime.SpecifyKind(DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime, DateTimeKind.Utc);

    private static int? Int(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);

    private static double? Dbl(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
}

/// <summary>Gespeicherte Felder einer Serie (Vergleich vor/nach dem Abgleich).</summary>
internal sealed record StoredSeriesState(SeriesState State, SeriesKind Kind, PanoramaProjection? Projection, double Confidence, string Signature, int ItemCount, MergeMethod Method, string ReasonsJson);
