using Lumora.Domain.Enums;

namespace Lumora.Domain.Entities;

/// <summary>
/// Erkannte Serie (ADR-0078 Punkt 4/11, Tabelle "PhotoSeries"): Fotos eines Ordners, aus denen ein Bild werden kann (Panorama,
/// Belichtungsreihe, Serienbild …). Eine Serie bleibt immer in einem Ordner. Verschwindet Bibliothek oder Ordner, geht sie per
/// Kaskade mit; ihre Fotos stehen in <see cref="PhotoSeriesItem"/>. „Zusammengefügt“ ist kein gespeicherter Zustand, sondern
/// folgt aus <c>MergedPhotos</c> (Ergebnis mit dieser Id bzw. die Fotos als Quellen eines Ergebnisses).
/// </summary>
public sealed class PhotoSeries
{
    public int Id { get; set; }

    public int LibraryId { get; set; }

    public int FolderId { get; set; }

    public SeriesKind Kind { get; set; }

    /// <summary>Vorgeschlagenes Verfahren (Ein-Klick, Stapel).</summary>
    public MergeMethod SuggestedMethod { get; set; }

    /// <summary>Vorgeschlagene Aufnahmeart bei Panoramen (<see cref="PanoramaProjection.Auto"/> = kein sicherer Vorschlag), sonst null.</summary>
    public PanoramaProjection? SuggestedProjection { get; set; }

    /// <summary>Sicherheit 0…1: ab 0,7 Rahmen, Filter und Ein-Klick; 0,5–0,7 nur als Vorschlag im Fenster.</summary>
    public double Confidence { get; set; }

    /// <summary>Gründe als Codes (JSON-Feld von Zeichenketten wie „dji-folder“, „gimbal-rows:8-8-8-2“) — nie Namen oder Pfade.</summary>
    public required string ReasonsJson { get; set; }

    /// <summary>Fotos der Serie ohne die ausgenommenen.</summary>
    public int ItemCount { get; set; }

    public DateTime? FirstCapturedAt { get; set; }

    public DateTime? LastCapturedAt { get; set; }

    /// <summary>Titelbild (erstes Foto) ohne Fremdschlüssel — beim Lesen geprüft.</summary>
    public int? CoverFileId { get; set; }

    /// <summary>Kurzer Fingerabdruck der Fotos (Cache-Name der Probe-Vorschau, Teil B/Stufe 3).</summary>
    public required string Signature { get; set; }

    public SeriesState State { get; set; }

    public int DetectorVersion { get; set; }

    public DateTime DetectedAtUtc { get; set; }

    public DateTime ChangedAtUtc { get; set; }
}

/// <summary>Ein Foto einer Serie (Tabelle "PhotoSeriesItems", Schlüssel SeriesId + FileId).</summary>
public sealed class PhotoSeriesItem
{
    public int SeriesId { get; set; }

    public int FileId { get; set; }

    /// <summary>Stelle nach Aufnahmezeit (0 = erstes Foto).</summary>
    public int Position { get; set; }

    /// <summary>Rolle als Code („row:2/yaw:45“, „ev:-2“), null ohne.</summary>
    public string? Role { get; set; }

    public SeriesItemOrigin Origin { get; set; }
}

/// <summary>
/// Aufnahmeangaben aus dem Dateikopf, die die Serien-Erkennung braucht (ADR-0078 Punkt 4 Stufe B, Tabelle
/// "FileCaptureDetails") — getrennt von <c>Files</c>, damit die Galerie-Tabelle schmal bleibt. Gültig, solange
/// <see cref="SourceModifiedAtUtc"/> zur Datei passt. Alle Werte können fehlen (Zeile ohne Werte = gelesen, nichts gefunden).
/// </summary>
public sealed class FileCaptureDetails
{
    public int FileId { get; set; }

    /// <summary>Bruchteil der Sekunde der Aufnahme (<c>SubSecTimeOriginal</c>) in Millisekunden.</summary>
    public int? SubSecMs { get; set; }

    /// <summary>Belichtungszeit in Sekunden.</summary>
    public double? ExposureTime { get; set; }

    public double? FNumber { get; set; }

    public int? Iso { get; set; }

    /// <summary>Belichtungskorrektur in EV.</summary>
    public double? ExposureBias { get; set; }

    /// <summary>EXIF <c>ExposureMode</c>: 0 Automatik, 1 manuell, 2 automatische Belichtungsreihe.</summary>
    public int? ExposureMode { get; set; }

    /// <summary>Brennweite KB (35 mm).</summary>
    public double? FocalLength35 { get; set; }

    /// <summary>Fokusabstand in Metern (<c>SubjectDistance</c>), wo die Kamera ihn liefert.</summary>
    public double? FocusDistance { get; set; }

    /// <summary>DJI-Gimbal (XMP <c>drone-dji:</c>) in Grad.</summary>
    public double? GimbalYaw { get; set; }

    public double? GimbalPitch { get; set; }

    public double? GimbalRoll { get; set; }

    public double? FlightYaw { get; set; }

    /// <summary>Änderungszeit der Datei beim Lesen (wie <c>Files.ModifiedAtUtc</c>).</summary>
    public DateTime SourceModifiedAtUtc { get; set; }

    public DateTime ReadAtUtc { get; set; }
}

/// <summary>
/// Stand der Serien-Erkennung je Ordner (Tabelle "SeriesFolderScans"): die Erkennung läuft wieder, sobald sich die Signatur
/// (Anzahl, größte FileId, jüngste Änderung, Aufnahmezeiten, Kameras, Einstellungen) oder die Erkenner-Version ändert.
/// </summary>
public sealed class SeriesFolderScan
{
    public int FolderId { get; set; }

    public required string Signature { get; set; }

    public int DetectorVersion { get; set; }

    public DateTime ScannedAtUtc { get; set; }
}
