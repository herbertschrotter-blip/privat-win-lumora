using Lumora.Domain.Enums;
using Lumora.Imaging.Protocol;

namespace Lumora.Imaging.Merge;

/// <summary>Zustand einer Quelle in der Auswahl (Filmstreifen-Marken „nicht eingebunden“, „nur OneDrive“, „fehlt“).</summary>
public enum MergeSourceState
{
    /// <summary>Lokal lesbar (JPEG, HEIC, PNG, TIFF).</summary>
    Usable = 0,

    Video = 1,

    /// <summary>Eintrag in einem Archiv (ZIP …).</summary>
    Archive = 2,

    /// <summary>Datei fehlt (Katalog „fehlt“ bzw. nicht mehr vorhanden).</summary>
    Missing = 3,

    /// <summary>OneDrive-Platzhalter: liegt nur online (ADR-0077) — Laden nur nach Rückfrage.</summary>
    OnlineOnly = 4,

    /// <summary>Laufwerk nicht erreichbar (PLAN Kap. 12) — nie als „fehlt“ gewertet.</summary>
    Offline = 5,

    /// <summary>
    /// RAW, das nicht gelesen werden kann (Stufe 3: weder eigene DNG-Entwicklung noch Raw-Bilderweiterung) — nicht eingebunden, Grund in
    /// <see cref="MergeSourceInfo.RawReason"/>.
    /// </summary>
    Raw = 6,

    /// <summary>Anderes Format (WebP, GIF …).</summary>
    Unsupported = 7,
}

/// <summary>Leseweg einer Quelle (Stufe 3).</summary>
public enum MergeSourceDecode
{
    /// <summary>WIC (JPEG, HEIC, PNG, TIFF), 8 bit.</summary>
    Standard = 0,

    /// <summary>DNG über die eigene 16-bit-Entwicklung.</summary>
    Dng16 = 1,

    /// <summary>Rohformat über die Raw-Bilderweiterung (8 bit).</summary>
    RawCodec8 = 2,
}

/// <summary>Welche Datei eines Fotos mit JPEG- und RAW-Fassung zusammengefügt wird (Stufe 3).</summary>
public enum MergeSourceChoice
{
    /// <summary>RAW, wenn für alle eingebundenen Fotos ein unterstütztes DNG da ist (eigene 16-bit-Entwicklung), sonst JPEG.</summary>
    Auto = 0,

    Jpeg = 1,

    Raw = 2,
}

/// <summary>Format des Ergebnisses (Stufe 3).</summary>
public enum MergeOutputFormat
{
    /// <summary>JPEG (Qualität aus den Einstellungen, Standard 92).</summary>
    Jpeg = 0,

    /// <summary>TIFF 16 bit (unkomprimiert, sRGB-Profil) — volle Genauigkeit der DNG-Entwicklung.</summary>
    Tiff16 = 1,
}

/// <summary>Werkzeug, das das Panorama rechnet (Stufe 3 Teil C, Abnahme 2026-11-18 Nr. 2).</summary>
public enum MergeTool
{
    /// <summary>Eigene Kette auf OpenCV-Bausteinen (Standard).</summary>
    Lumora = 0,

    /// <summary>Hugin als eigenes Programm (aus Modelle &amp; Daten), zum Vergleich — etwa bei Felsen im Nahbereich.</summary>
    Hugin = 1,
}

/// <summary>Größe des Ergebnisses (Stufe 3; Abnahme Nr. 11: voll ist Standard).</summary>
public enum MergeSize
{
    Full = 0,

    /// <summary>Lange Kante höchstens 16 384 px.</summary>
    K16 = 1,

    /// <summary>Lange Kante höchstens 8 192 px.</summary>
    K8 = 2,
}

/// <summary>Eine Quelle bzw. ein Zeit-Nachbar im Filmstreifen.</summary>
/// <param name="Position">Stelle nach Aufnahmezeit (0 = erstes Einzelbild).</param>
/// <param name="ReplacesRawFileId">Diese JPEG-Datei steht für das gewählte RAW-Geschwister (Quelle JPEG).</param>
/// <param name="Decode">Leseweg (Stufe 3): WIC, eigene DNG-Entwicklung (16 bit) oder Raw-Bilderweiterung (8 bit).</param>
/// <param name="RawFileId">RAW-Fassung dieses Fotos (selbst oder Geschwister), sonst null.</param>
/// <param name="JpegFileId">JPEG-Fassung dieses Fotos (selbst oder Geschwister), sonst null.</param>
/// <param name="RawReason">Warum ein DNG nicht selbst entwickelt wird (Code aus <c>DngHeader.Unsupported</c>, z. B. „compression:7“), sonst null.</param>
public sealed record MergeSourceInfo(
    int FileId,
    int Position,
    string Name,
    DateTime? CapturedAt,
    string? Camera,
    int? Width,
    int? Height,
    long Size,
    MergeSourceState State,
    int? ReplacesRawFileId = null,
    MergeSourceDecode Decode = MergeSourceDecode.Standard,
    int? RawFileId = null,
    int? JpegFileId = null,
    string? RawReason = null)
{
    public bool IsUsable => State == MergeSourceState.Usable;

    /// <summary>Wird als RAW gelesen (eigene Entwicklung oder Raw-Bilderweiterung).</summary>
    public bool IsRaw => Decode != MergeSourceDecode.Standard;
}

/// <summary>
/// Quelle der Auswahl (Stufe 3): gewählt (Automatisch/JPEG/RAW), tatsächlich (JPEG oder RAW), Zahl der Fotos mit RAW-Fassung, mit
/// unterstütztem DNG und mit JPEG-Fassung, dazu ein Satz für die Oberfläche („Automatisch: RAW — alle 26 Fotos als DNG (16 bit)“).
/// </summary>
public sealed record MergeSourceSummary(
    MergeSourceChoice Choice,
    MergeSourceChoice Resolved,
    int Photos,
    int WithRaw,
    int WithDng16,
    int WithJpeg,
    MergeNote Reason)
{
    /// <summary>Die Wahl JPEG/RAW ändert etwas (mindestens ein Foto hat beide Fassungen).</summary>
    public bool ChoiceMatters => WithRaw > 0 && WithJpeg > 0;
}

/// <summary>Ein Verfahren in der Liste links: gebaut (Stufe 1: nur Panorama), passt/eher nicht, Grund.</summary>
public sealed record MergeMethodInfo(MergeMethod Method, string Name, bool Built, bool Suits, string Reason);

/// <summary>Hinweis mit Code (für Tests/Marken) und deutschem Text (für die Oberfläche).</summary>
public sealed record MergeNote(string Code, string Text);

/// <summary>
/// Analyse einer Auswahl (<see cref="IMergeService.AnalyzeAsync"/>, nur Katalog und Dateisystem, schnell): Quellen nach
/// Aufnahmezeit, Zeit-Nachbarn (bei einem Foto: gleicher Ordner, gleiche Kamera, ± 2 min), Bibliothek, Verfahren mit Eignung,
/// Vorschlag, Hinweise.
/// </summary>
public sealed record MergeAnalysis(
    IReadOnlyList<MergeSourceInfo> Sources,
    IReadOnlyList<MergeSourceInfo> Neighbors,
    int? LibraryId,
    bool MixedLibraries,
    IReadOnlyList<MergeMethodInfo> Methods,
    MergeMethod SuggestedMethod,
    PanoramaProjection SuggestedProjection,
    IReadOnlyList<MergeNote> Notes,
    int OnlineOnlyCount,
    long OnlineOnlyBytes,
    MergeSourceSummary? Source = null)
{
    /// <summary>Lokal lesbare Quellen.</summary>
    public int UsableCount => Sources.Count(s => s.IsUsable);

    /// <summary>Vorschau möglich: eine Bibliothek, mindestens zwei lesbare Fotos (Platzhalter zählen nach Zustimmung mit).</summary>
    public bool CanPreview => !MixedLibraries && UsableCount + OnlineOnlyCount >= MergeLimits.MinSources;
}

/// <summary>Form der Kugel 360° (Abnahme 2026-11-18 Nr. 4: gleichrangig wählbar).</summary>
public enum MergeSphereForm
{
    /// <summary>Horizontstreifen (wie die bisherigen Photoshop-Ergebnisse).</summary>
    Band = 0,

    /// <summary>2 : 1-Rundum-Bild, Zenit/Nadir einfach gefüllt, GPano.</summary>
    Full = 1,
}

/// <summary>Zuschnitt (ADR-0078 Punkt 6).</summary>
public enum MergeCrop
{
    Straight = 0,
    Fill = 1,
    None = 2,
}

/// <summary>
/// Optionen des Panoramas; <see cref="SphereForm"/> null = zuletzt gewählte Form (Einstellung <c>merge.panorama.sphereForm</c>).
/// <see cref="Source"/> (Stufe 3): JPEG oder RAW bei Fotos mit beiden Fassungen — eine andere Quelle liest andere Dateien und richtet
/// deshalb neu aus.
/// </summary>
/// <param name="ColorBoost">
/// „Farbe kräftiger“ in Prozent (<see cref="MergeLimits.ColorBoostOff"/> 0 = aus, treu zu den Quellen;
/// <see cref="MergeLimits.ColorBoostDefault"/> 100 = Standard „wie Photoshop“; bis <see cref="MergeLimits.ColorBoostMax"/> 150);
/// null = zuletzt gewählte Stärke (Einstellung <c>merge.colorBoost</c>, erstes Mal 100). Ändert sich in der Vorschau nur sie
/// (bzw. <see cref="ToneMatch"/>), wird nur neu getont — keine neue Ausrichtung, kein neues Zusammensetzen.
/// </param>
public sealed record MergeOptions(
    PanoramaProjection Projection = PanoramaProjection.Auto,
    MergeSphereForm? SphereForm = null,
    MergeCrop Crop = MergeCrop.Straight,
    bool Exposure = true,
    double ToneMatch = 0.75,
    int? ColorBoost = null,
    MergeSourceChoice? Source = null)
{
    /// <summary>Gleich bis auf Tonwert-Angleich und Farbverstärkung (nur „neu tonen“).</summary>
    public bool SameGeometry(MergeOptions other)
        => other is not null && this with { ToneMatch = 0, ColorBoost = null } == other with { ToneMatch = 0, ColorBoost = null };
}

/// <summary>Auftrag für eine Vorschau-Sitzung.</summary>
/// <param name="FileIds">Angehakte Fotos (Reihenfolge egal — sortiert wird nach Aufnahmezeit).</param>
/// <param name="AllowOnlineOnlyDownload">Benutzer hat „Herunterladen und fortfahren“ bestätigt (ADR-0078 Punkt 14).</param>
/// <param name="Quiet">Ohne eigene Einträge in der Aktivitäts-Anzeige (Stapel: der Lauf ist EIN Vorgang, ADR-0078 Punkt 12).</param>
/// <param name="Background">
/// „Nebenbei“ (Stapel, Stufe 2): ohne Vorrang vor dem Hintergrund, halbe Kerne und niedrige Priorität für Vorschau und Speichern —
/// Lightbox und Galerie bleiben flüssig.
/// </param>
/// <param name="Tool">Werkzeug der Sitzung (Stufe 3 Teil C): ein Wechsel öffnet eine neue Vorschau-Sitzung.</param>
public sealed record MergeRequest(
    IReadOnlyList<int> FileIds,
    MergeMethod Method = MergeMethod.Panorama,
    MergeOptions? Options = null,
    int? SeriesId = null,
    bool AllowOnlineOnlyDownload = false,
    bool Quiet = false,
    bool Background = false,
    MergeTool Tool = MergeTool.Lumora);

/// <summary>Ergebnis der Prüfung vor dem Speichern (Restfehler, Nahtgüte, Zuschnitthöhe) mit verständlichen Gründen.</summary>
public sealed record MergeQuality(
    bool Passed,
    IReadOnlyList<MergeNote> Problems,
    double ResidualMedianPx,
    double SeamNcc,
    double CropHeightFraction,
    int UsedImages,
    int TotalImages);

/// <summary>Eine fertige Vorschau (JPEG im Temp-Ordner des Katalogs, ≈ 4–6 MP).</summary>
/// <param name="FullPeakBytes">Speicherspitze bei voller Auflösung laut Werkzeug (Hugin; 0 = aus den Quellen geschätzt).</param>
/// <param name="Tool">Werkzeug, das die Vorschau gerechnet hat; <paramref name="ToolVersion"/> z. B. „2026.0.0“ bei Hugin.</param>
public sealed record MergePreview(
    string ImagePath,
    int Width,
    int Height,
    int FullWidth,
    int FullHeight,
    PanoramaProjection Projection,
    PanoramaProjection SuggestedProjection,
    MergeSphereForm SphereForm,
    MergeQuality Quality,
    IReadOnlyList<MergeNote> Notes,
    IReadOnlyList<int> DroppedFileIds,
    TimeSpan Elapsed,
    MergePreviewFrame? Frame = null,
    int RenderBits = 8,
    long FullPeakBytes = 0,
    MergeTool Tool = MergeTool.Lumora,
    string? ToolVersion = null)
{
    /// <summary>Speichern nur, wenn die Prüfung bestanden ist (nie still speichern).</summary>
    public bool CanSave => Quality.Passed;
}

/// <summary>
/// Bühne des Fensters bei „Gerade Kanten“ (Nachtrag 0.5.47): ungeschnittenes Vorschau-Panorama mit schraffierten Lücken (vor
/// Tonwert-Angleich und Farbverstärkung) und die Lage des Zuschnitts darin in Pixeln der Rahmen-Datei.
/// </summary>
public sealed record MergePreviewFrame(string ImagePath, int Width, int Height, int CropX, int CropY, int CropWidth, int CropHeight);

/// <summary>Fortschritt („Nähte suchen 4/6“) einer Vorschau bzw. des Speicherns.</summary>
/// <param name="Saving">true beim Speichern (volle Auflösung), false bei der Vorschau.</param>
/// <param name="Fraction">Anteil 0…1 des ganzen Vorgangs.</param>
public sealed record MergeProgress(bool Saving, WorkerStep Step, string Text, int Index, int Count, double Fraction);

/// <summary>
/// Schätzung für „Als neue Datei speichern“ (ADR-0078 Punkt 12, Abnahme Nr. 11): Größe (volle Auflösung, sonst die größte
/// passende Stufe mit Grund), Speicherspitze, frei verfügbarer Arbeitsspeicher, Zeit, Platz auf dem Datenträger.
/// </summary>
/// <param name="Sizes">Stufe 3: je Größe (voll, 16K, 8K) machbar ja/nein mit Grund und Zahl (für die Größenwahl).</param>
/// <param name="Bits">Genauigkeit der Rechenkette beim Speichern: 16 bei DNG-Quellen (eigene Entwicklung), sonst 8. Die Datei selbst hat
/// bei JPEG immer 8 bit, bei TIFF 16 bit (aus einer 8-bit-Kette gestreckt).</param>
public sealed record MergeEstimate(
    int Width,
    int Height,
    double Scale,
    MergeNote? Reduction,
    long PeakBytes,
    long AvailableBytes,
    TimeSpan Duration,
    long DiskBytes,
    IReadOnlyList<MergeSizeEstimate>? Sizes = null,
    MergeOutputFormat Format = MergeOutputFormat.Jpeg,
    MergeSize Size = MergeSize.Full,
    int Bits = 8);

/// <summary>
/// Eine Größe der Größenwahl (Stufe 3): Maße, Maßstab, machbar (Speicher, JPEG-Kante bzw. TIFF-Grenze 4 GiB) und sonst Grund samt
/// größter passender Stufe; <see cref="SameAsFull"/>: das Panorama ist kleiner als die Stufe (16K = voll).
/// </summary>
public sealed record MergeSizeEstimate(
    MergeSize Size,
    int Width,
    int Height,
    double Scale,
    bool Feasible,
    MergeNote? Reason,
    long PeakBytes,
    long DiskBytes,
    bool SameAsFull);

/// <summary>Optionen beim Speichern; null = Wert aus der Sitzung bzw. den Einstellungen.</summary>
/// <param name="AlbumId">„auch ins Album …“ (ADR-0078 Punkt 7).</param>
/// <param name="Format">JPEG oder TIFF 16 bit (Stufe 3); null = Einstellung <c>merge.format</c>.</param>
/// <param name="Size">Voll, 16K, 8K (Stufe 3); null = Einstellung <c>merge.size</c>.</param>
/// <param name="UseInpaintModel">Lücken mit LaMa füllen, wenn das Modell geladen ist (Stufe 3); null = ja.</param>
public sealed record MergeSaveOptions(
    MergeOptions? Options = null,
    bool? CopyCommonTags = null,
    bool? CopyRating = null,
    int? AlbumId = null,
    MergeOutputFormat? Format = null,
    MergeSize? Size = null,
    bool? UseInpaintModel = null);

/// <summary>Ergebnis von <see cref="IMergePreviewSession.SaveAsync"/>.</summary>
/// <param name="Bits">Genauigkeit der Rechenkette (16 bei DNG-Quellen, sonst 8) — wie <see cref="MergeEstimate.Bits"/>; die Bittiefe der
/// Datei folgt aus <paramref name="Format"/>.</param>
/// <param name="Notes">Hinweise, u. a. „größte passende Größe“ (Code <c>size-reduced:memory</c> bzw. <c>size-reduced:jpeg-edge</c>).</param>
/// <param name="Tool">Werkzeug („Hugin 2026.0.0“ bzw. „Lumora (eigene Kette)“ in der Fertig-Ansicht, Stufe 3 Teil C).</param>
public sealed record MergeSaveResult(
    bool Success,
    int ResultFileId,
    int BatchId,
    string? Path,
    int Width,
    int Height,
    double Scale,
    IReadOnlyList<MergeNote> Notes,
    string? Error,
    MergeOutputFormat Format = MergeOutputFormat.Jpeg,
    int Bits = 8,
    MergeTool Tool = MergeTool.Lumora,
    string? ToolVersion = null)
{
    public static MergeSaveResult Failed(string error, IReadOnlyList<MergeNote>? notes = null) => new(false, 0, 0, null, 0, 0, 0, notes ?? [], error);
}

/// <summary>Ergebnis von „Rückgängig“ eines Ergebnisses (Fertig-Ansicht, Aktivität).</summary>
public sealed record MergeUndoOutcome(bool Succeeded, string Message);

/// <summary>Wertet das Rückgängig eines CreateMerged-Batches aus — Erfolg nur, wenn es wirklich gelang (0.5.48).</summary>
public static class MergeUndo
{
    /// <summary>
    /// Rückgängig des Batches samt Auswertung; war er schon zurückgenommen (z. B. über die Aktivitäts-Anzeige), gilt das als
    /// erledigt statt als Fehlschlag.
    /// </summary>
    public static async Task<MergeUndoOutcome> UndoAsync(Lumora.Services.Operations.IFileOperationService ops, int batchId, string methodName, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ops);
        var result = await ops.UndoBatchAsync(batchId, ct).ConfigureAwait(false);
        var outcome = Describe(result, methodName);
        if (outcome.Succeeded || result is null)
        {
            return outcome;
        }

        var batches = await ops.GetRecentBatchesAsync(200, ct).ConfigureAwait(false);
        return batches.FirstOrDefault(b => b.Id == batchId) is { Status: BatchStatus.Undone }
            ? new MergeUndoOutcome(true, "Schon rückgängig gemacht — das Ergebnis liegt im Papierkorb.")
            : outcome;
    }

    public static MergeUndoOutcome Describe(Lumora.Services.Operations.FileOperationBatchResult? result, string methodName)
    {
        if (result is null)
        {
            return new MergeUndoOutcome(false, "Rückgängig nicht möglich — der Vorgang steht nicht mehr im Protokoll.");
        }

        if (result.Succeeded > 0)
        {
            var hint = result.Items.FirstOrDefault(i => i.Success && !string.IsNullOrEmpty(i.Error))?.Error;
            return new MergeUndoOutcome(true, hint ?? $"{methodName} in den Papierkorb — die Einzelbilder sind unverändert.");
        }

        var error = result.Items.FirstOrDefault(i => !i.Success)?.Error;
        return new MergeUndoOutcome(false, "Rückgängig fehlgeschlagen" + (string.IsNullOrEmpty(error) ? "." : ": " + error));
    }
}

/// <summary>Ist „Zusammenfügen“ verfügbar (Hilfsprozess vorhanden, OpenCV ladbar)?</summary>
/// <param name="Transient">Nicht verfügbar, aber nur gerade (Startfehler, 0.5.48): beim nächsten Versuch wird neu geprüft — nicht merken.</param>
/// <param name="RawCodec">Raw-Bilderweiterung vorhanden (Stufe 3; andere Rohformate und nicht unterstützte DNG); null = unbekannt.</param>
public sealed record MergeAvailability(bool Available, string? Reason, string? OpenCvVersion, bool Transient = false, bool? RawCodec = null, string? RawCodecVersion = null);

/// <summary>Wo das Ergebnis liegt (ADR-0078 Punkt 10/17).</summary>
public enum MergeSaveLocation
{
    /// <summary>Neben dem ersten Einzelbild.</summary>
    NextToFirst = 0,

    /// <summary>Unterordner „zusammengefügt“ neben dem ersten Einzelbild.</summary>
    Subfolder = 1,
}

/// <summary>Einstellungen › Zusammenfügen (Teil Ergebnis; Settings-Tabelle des Katalogs, <c>merge.*</c>).</summary>
public sealed record MergeSettings(
    MergeSphereForm SphereForm = MergeSphereForm.Band,
    MergeSaveLocation Location = MergeSaveLocation.NextToFirst,
    string SubfolderName = MergeSettings.DefaultSubfolder,
    string PanoramaSuffix = MergeSettings.DefaultPanoramaSuffix,
    int JpegQuality = 92,
    bool CopyCommonTags = true,
    bool CopyRating = true,
    bool DroneFolderOneUp = false,
    int ColorBoost = MergeLimits.ColorBoostDefault,
    MergeSourceChoice Source = MergeSourceChoice.Auto,
    MergeOutputFormat Format = MergeOutputFormat.Jpeg,
    MergeSize Size = MergeSize.Full,
    MergeTool Tool = MergeTool.Lumora)
{
    public const string DefaultSubfolder = "zusammengefügt";
    public const string DefaultPanoramaSuffix = "_panorama";

    public static MergeSettings Default { get; } = new();
}

/// <summary>Grenzen je Verfahren (ADR-0078 Punkt 5).</summary>
public static class MergeLimits
{
    public const int MinSources = 2;

    /// <summary>Farbverstärkung aus (treu zu den Quellen).</summary>
    public const int ColorBoostOff = 0;

    /// <summary>Farbverstärkung Standard „wie Photoshop“ (Herbert 2026-11-18).</summary>
    public const int ColorBoostDefault = 100;

    /// <summary>Höchste Farbverstärkung.</summary>
    public const int ColorBoostMax = 150;

    /// <summary>Panorama: höchstens 200 Quellen.</summary>
    public const int MaxPanoramaSources = 200;

    /// <summary>Lange Kante der Vorschau beim Lesen (ADR-0078 Punkt 12: ≈ 1 600 px).</summary>
    public const int PreviewDecodeEdge = 1600;

    /// <summary>Größe der Vorschau (ADR-0078 Punkt 12: ≈ 4–6 MP).</summary>
    public const long PreviewMaxPixels = 5_000_000;

    /// <summary>Lange Kante der Größe „16K“ (Stufe 3).</summary>
    public const int K16Edge = 16_384;

    /// <summary>Lange Kante der Größe „8K“ (Stufe 3).</summary>
    public const int K8Edge = 8_192;

    /// <summary>Lesbare Formate über WIC (ohne Rohformate).</summary>
    public static readonly IReadOnlySet<string> ReadableExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".heic", ".heif", ".png", ".tif", ".tiff",
    };

    /// <summary>RAW-Formate (gemeinsame Liste mit dem Hilfsprozess, Stufe 3).</summary>
    public static IReadOnlySet<string> RawExtensions => Lumora.Imaging.Protocol.Raw.RawFormats.Extensions;
}
