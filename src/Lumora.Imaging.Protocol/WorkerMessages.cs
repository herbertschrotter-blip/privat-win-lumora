using System.Text.Json.Serialization;

namespace Lumora.Imaging.Protocol;

// Nachrichten zwischen Lumora und dem Hilfsprozess (ADR-0078, Nachtrag „Bau Stufe 1 Teil A“). Eine Nachricht je Zeile,
// JSON mit Kennung „type“, über stdin (Lumora → Hilfsprozess) und stdout (Hilfsprozess → Lumora), siehe WorkerProtocol.
// Texte für den Benutzer entstehen erst in Lumora: der Hilfsprozess meldet Codes (WorkerStep, WorkerErrorCode, Hinweise).

/// <summary>Basis aller Nachrichten; <see cref="Id"/> ordnet Antworten der Anfrage zu (0 = ohne Anfrage).</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(EstimateRequest), "estimate")]
[JsonDerivedType(typeof(ComposeRequest), "compose")]
[JsonDerivedType(typeof(RenderRequest), "render")]
[JsonDerivedType(typeof(CancelRequest), "cancel")]
[JsonDerivedType(typeof(ThreadsRequest), "threads")]
[JsonDerivedType(typeof(QuitRequest), "quit")]
[JsonDerivedType(typeof(DebugRequest), "debug")]
[JsonDerivedType(typeof(OverlapRequest), "overlap")]
[JsonDerivedType(typeof(FillRequest), "fill")]
[JsonDerivedType(typeof(CapabilitiesRequest), "capabilities")]
[JsonDerivedType(typeof(CapabilitiesResult), "capable")]
[JsonDerivedType(typeof(PrepareRequest), "prepare")]
[JsonDerivedType(typeof(PrepareResult), "prepared")]
[JsonDerivedType(typeof(FinishRequest), "finish")]
[JsonDerivedType(typeof(ReadyMessage), "ready")]
[JsonDerivedType(typeof(OverlapResult), "overlapped")]
[JsonDerivedType(typeof(ProgressMessage), "progress")]
[JsonDerivedType(typeof(EstimateResult), "estimated")]
[JsonDerivedType(typeof(ComposeResult), "composed")]
[JsonDerivedType(typeof(ErrorMessage), "error")]
public abstract record WorkerMessage
{
    public int Id { get; init; }
}

// ------------------------------------------------------------------ Anfragen (Lumora → Hilfsprozess)

/// <summary>
/// Phase 1 (IPanoramaStitcher.EstimateAsync): Quellen lesen (verkleinert auf <see cref="DecodeEdge"/>, 0 = volle Größe),
/// Merkmale, Paarabgleich, Startwerte, Bündelausgleich, Horizont. Der Hilfsprozess behält die gelesenen Bilder für folgende
/// <see cref="ComposeRequest"/> (Vorschau-Sitzung).
/// </summary>
public sealed record EstimateRequest : WorkerMessage
{
    public required IReadOnlyList<SourceSpec> Sources { get; init; }

    /// <summary>Längste Kante beim Lesen (Vorschau ≈ 1 600 px); 0 = volle Auflösung.</summary>
    public int DecodeEdge { get; init; } = 1600;

    /// <summary>Arbeitsgröße für Merkmale und Abgleich in Megapixeln (Spike 20: 2 MP; 1 MP ließ ein Bild fallen).</summary>
    public double WorkMegapixels { get; init; } = 2.0;

    /// <summary>Fester Startwert für RANSAC (je Paar abgeleitet) — gleiche Eingabe, gleiches Ergebnis.</summary>
    public int Seed { get; init; } = 20_781;

    /// <summary>
    /// Entwicklung der DNG-Quellen (Stufe 3): null = der Hilfsprozess bestimmt sie aus den Quellen (gemeinsamer Weißabgleich und
    /// gemeinsame Belichtung der Serie) und meldet sie in <see cref="EstimateResult.Development"/>.
    /// </summary>
    public RawDevelopSpec? Development { get; init; }
}

/// <summary>
/// Phase 2 (IPanoramaStitcher.ComposeAsync) in der laufenden Sitzung: aus der letzten Ausrichtung und den gelesenen Bildern
/// zusammensetzen und als JPEG nach <see cref="OutputPath"/> schreiben (Temp-Ordner des Katalogs).
/// </summary>
public sealed record ComposeRequest : WorkerMessage
{
    public required ComposeSpec Settings { get; init; }

    public required string OutputPath { get; init; }

    public int JpegQuality { get; init; } = 85;

    /// <summary>
    /// Bühne des Fensters (Nachtrag 0.5.47): bei „Gerade Kanten“ zusätzlich das ungeschnittene Panorama mit schraffierten
    /// Lücken hierhin schreiben (JPEG, Temp-Ordner); null = nicht. Den Zuschnitt darin nennt <see cref="ComposeResult.Frame"/>.
    /// </summary>
    public string? FramePath { get; init; }
}

/// <summary>Ungeschnittenes Vorschau-Panorama (schraffierte Lücken) und die Lage des Zuschnitts darin (Pixel der Rahmen-Datei).</summary>
public sealed record PreviewFrame
{
    public required string Path { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    public int CropX { get; init; }

    public int CropY { get; init; }

    public int CropWidth { get; init; }

    public int CropHeight { get; init; }
}

/// <summary>
/// Volle Auflösung aus dem Rezept in einem frischen Lauf: Quellen in voller Größe lesen, mit der gespeicherten Ausrichtung
/// (keine zweite Ausrichtung) zusammensetzen, prüfen, als JPEG schreiben. Reicht <see cref="MaxBytes"/> nicht oder wäre eine
/// Kante länger als <see cref="MaxEdge"/>, wird die größte passende Stufe gewählt und im Ergebnis gemeldet.
/// </summary>
public sealed record RenderRequest : WorkerMessage
{
    public required IReadOnlyList<SourceSpec> Sources { get; init; }

    public required AlignmentSpec Alignment { get; init; }

    public required ComposeSpec Settings { get; init; }

    public required string OutputPath { get; init; }

    public int JpegQuality { get; init; } = 92;

    /// <summary>Arbeitsspeicher, der für den Lauf frei ist (Bytes, 0 = unbegrenzt).</summary>
    public long MaxBytes { get; init; }

    /// <summary>Längste erlaubte Kante (JPEG-Grenze; TIFF: <see cref="WorkerLimits.MaxTiffEdge"/>).</summary>
    public int MaxEdge { get; init; } = WorkerLimits.MaxJpegEdge;

    /// <summary>Ausgabe: JPEG (8 bit) oder TIFF 16 bit (Stufe 3).</summary>
    public WireOutputFormat Format { get; init; } = WireOutputFormat.Jpeg;

    /// <summary>Entwicklung der DNG-Quellen aus der Vorschau (Rezept) — gleiche Farbe wie die Vorschau; null = selbst bestimmen.</summary>
    public RawDevelopSpec? Development { get; init; }

    /// <summary>
    /// Lücken zusätzlich außerhalb füllen lassen (LaMa in Lumora, Stufe 3): der Hilfsprozess füllt selbst (OpenCV), legt verkleinerte
    /// Ausschnitte der Lücken in den Temp-Ordner, antwortet mit <see cref="ComposeResult.AwaitingFill"/> und wartet auf
    /// <see cref="FillRequest"/>; erst dann schreibt er das Ergebnis. Ohne Lücken antwortet er gleich mit dem fertigen Ergebnis.
    /// </summary>
    public bool ExternalFill { get; init; }
}

/// <summary>
/// Zweiter Schritt eines Renderns mit <see cref="RenderRequest.ExternalFill"/>: die Ausschnitte <see cref="Done"/> liegen gefüllt unter
/// ihrem <see cref="FillPatch.OutputPath"/> (leer = beim eigenen Füllen bleiben). Der Hilfsprozess setzt sie weich ein und schreibt
/// das Ergebnis; Antwort ist das endgültige <see cref="ComposeResult"/>.
/// </summary>
public sealed record FillRequest : WorkerMessage
{
    public IReadOnlyList<int> Done { get; init; } = [];
}

/// <summary>Fähigkeiten des Hilfsprozesses (Raw-Bilderweiterung für andere Rohformate, Stufe 3).</summary>
public sealed record CapabilitiesRequest : WorkerMessage;

/// <summary>Antwort auf <see cref="CapabilitiesRequest"/>.</summary>
public sealed record CapabilitiesResult : WorkerMessage
{
    /// <summary>„Microsoft Raw Image Decoder“ (Raw-Bilderweiterung aus dem Microsoft Store) ist vorhanden.</summary>
    public bool RawCodec { get; init; }

    public string RawCodecVersion { get; init; } = string.Empty;
}

/// <summary>
/// Hugin (Stufe 3 Teil C): Quellen für die Hugin-Werkzeuge vorbereiten. Jede Quelle wird gelesen wie für die eigene Kette (WIC mit
/// EXIF-Ausrichtung und Umrechnung nach sRGB, DNG über die eigene Entwicklung, sonst Raw-Bilderweiterung) und als TIFF mit
/// ASCII-Namen <c>src000.tif</c> … nach <see cref="OutputDir"/> geschrieben — aufrecht, sRGB, 8 bit bzw. 16 bit bei eigener
/// DNG-Entwicklung mit <see cref="Sixteen"/>. Die Hugin-Werkzeuge vertragen unter Windows keine Pfade außerhalb der ANSI-Codepage
/// (Umlaute gehen, Emojis nicht) und kennen weder die EXIF-Ausrichtung jeder Quelle noch Display-P3-Profile; so sehen sie dieselben
/// Pixel wie die eigene Kette. Antwort: <see cref="PrepareResult"/>.
/// </summary>
public sealed record PrepareRequest : WorkerMessage
{
    public required IReadOnlyList<SourceSpec> Sources { get; init; }

    /// <summary>Längste Kante (0 = volle Auflösung).</summary>
    public int DecodeEdge { get; init; }

    /// <summary>Zielordner (Temp-Ordner des Katalogs, Pfad für die Hugin-Werkzeuge geeignet).</summary>
    public required string OutputDir { get; init; }

    /// <summary>DNG (eigene Entwicklung) in 16 bit schreiben (Rendern); sonst 8 bit.</summary>
    public bool Sixteen { get; init; }

    /// <summary>Entwicklung der DNG-Quellen (Rezept); null = aus den Quellen bestimmen und in <see cref="PrepareResult.Development"/> melden.</summary>
    public RawDevelopSpec? Development { get; init; }

    /// <summary>Nur diese Stellen (Index in <see cref="Sources"/>) vorbereiten; null = alle.</summary>
    public IReadOnlyList<int>? Only { get; init; }
}

/// <summary>Antwort auf <see cref="PrepareRequest"/>.</summary>
public sealed record PrepareResult : WorkerMessage
{
    /// <summary>Vorbereitete Quellen in der Reihenfolge der Anfrage (ausgelassene fehlen).</summary>
    public IReadOnlyList<PreparedSource> Sources { get; init; } = [];

    public RawDevelopSpec? Development { get; init; }

    /// <summary>Tonwert-Statistik aller Quellen (für den Tonwert-Angleich beim Fertigstellen).</summary>
    public ToneStatsSpec? Tone { get; init; }

    public double Seconds { get; init; }

    public long PeakBytes { get; init; }
}

/// <summary>Eine vorbereitete Quelle: Datei (nur der Name im Zielordner), Maße der Datei und bei voller Auflösung, Kopf-Angaben.</summary>
public sealed record PreparedSource
{
    public int Index { get; init; }

    /// <summary>Dateiname im Zielordner (ASCII, z. B. <c>src003.tif</c>).</summary>
    public required string FileName { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    /// <summary>Volle Maße (nach Ausrichtung und DNG-Zuschnitt).</summary>
    public int FullWidth { get; init; }

    public int FullHeight { get; init; }

    /// <summary>8 oder 16 (Datei).</summary>
    public int Bits { get; init; } = 8;

    public WireDecoder Decoder { get; init; }

    public string? Fallback { get; init; }

    /// <summary>Brennweite KB aus dem Kopf bzw. Katalog, null = unbekannt.</summary>
    public double? Focal35 { get; init; }

    public double? GimbalYaw { get; init; }

    public double? GimbalPitch { get; init; }

    public double? GimbalRoll { get; init; }

    public bool HasCamera { get; init; }
}

/// <summary>Tonwert-Statistik der Quellen (L*-Verteilung als Summenkurve, mittlere Buntheit, L*-Streuung).</summary>
public sealed record ToneStatsSpec
{
    public required double[] Cdf { get; init; }

    public double Chroma { get; init; }

    public double LStd { get; init; }
}

/// <summary>
/// Hugin (Stufe 3 Teil C): Lumora-Nachbearbeitung eines von Hugin (nona + enblend) gerechneten Panoramas — TIFF mit Alphakanal
/// (Deckung) in <see cref="InputPath"/>. Zuschnitt (gerade Kanten aus der Deckung, Lücken füllen, ungeschnitten; Kugel als Streifen
/// bzw. 2 : 1 mit gefülltem Zenit/Nadir), Tonwert-Angleich an die Quellen, Farbverstärkung, Prüfung (Zuschnitthöhe und -fläche plus
/// die Probleme der Ausrichtung aus Lumora) und Schreiben als JPEG bzw. TIFF 16 bit — dieselben Bausteine wie die eigene Kette. Mit
/// <see cref="ExternalFill"/> wie <see cref="RenderRequest.ExternalFill"/>. Antwort: <see cref="ComposeResult"/>.
/// </summary>
public sealed record FinishRequest : WorkerMessage
{
    public required string InputPath { get; init; }

    public required string OutputPath { get; init; }

    public required ComposeSpec Settings { get; init; }

    /// <summary>Tatsächliche Aufnahmeart (für das Ergebnis).</summary>
    public WireProjection Projection { get; init; }

    /// <summary>Das Bild umfasst 360° waagrecht (linker und rechter Rand laufen ineinander).</summary>
    public bool Wraps { get; init; }

    /// <summary>2 : 1-Rundum-Bild: Zenit und Nadir füllen (Kugel, Form 2 : 1).</summary>
    public bool FullSphere { get; init; }

    /// <summary>Kugel als Horizontstreifen: Zeile des Horizonts im Eingabebild und Pixel je Grad (0 = kein Streifen).</summary>
    public double HorizonRow { get; init; }

    public double PixelsPerDegree { get; init; }

    /// <summary>Senkrechter Schwenk: die Zuschnitthöhe zählt quer (Breite).</summary>
    public bool Vertical { get; init; }

    /// <summary>Mittlere Bildhöhe (bzw. -breite bei <see cref="Vertical"/>) eines Einzelbilds auf dieser Leinwand in Pixeln (Prüfung „Zuschnitthöhe“).</summary>
    public double ImageExtentPx { get; init; }

    /// <summary>Maßstab der Leinwand gegenüber voller Auflösung (für die vollen Maße im Ergebnis).</summary>
    public double Scale { get; init; } = 1;

    /// <summary>Geschätzte Speicherspitze bei voller Auflösung (nur durchgereicht).</summary>
    public long FullPeakBytes { get; init; }

    public ToneStatsSpec? Tone { get; init; }

    /// <summary>Vorschau: ungeschnittenes Panorama mit schraffierten Lücken hierhin (nur „Gerade Kanten“), sonst null.</summary>
    public string? FramePath { get; init; }

    public WireOutputFormat Format { get; init; } = WireOutputFormat.Jpeg;

    public int JpegQuality { get; init; } = 92;

    /// <summary>
    /// Grenzen des fertigen Formats (Speichern; 0 = keine): längste Kante (JPEG 65 500, TIFF 65 535 px) und Dateigröße eines TIFF (4 GiB) —
    /// geprüft am fertigen Zuschnitt, nicht an der Leinwand von Hugin (Nachtrag 0.5.59 S11, H14).
    /// </summary>
    public int MaxEdge { get; init; }

    public long MaxFileBytes { get; init; }

    public bool ExternalFill { get; init; }

    /// <summary>Probleme der Ausrichtung (Codes wie in <see cref="QualityCheck.Problems"/>), von Lumora aus Hugins Optimierung bestimmt.</summary>
    public IReadOnlyList<string> AlignmentProblems { get; init; } = [];

    /// <summary>Hinweise der Ausrichtung (Codes), werden dem Ergebnis vorangestellt.</summary>
    public IReadOnlyList<string> AlignmentNotes { get; init; } = [];

    public double ResidualMedianPx { get; init; }

    public double ResidualP90Px { get; init; }

    public int UsedImages { get; init; }

    public int TotalImages { get; init; }

    /// <summary>Genauigkeit der Quellen (8 oder 16 bit).</summary>
    public int Bits { get; init; } = 8;

    /// <summary>Eingabe nach dem Lesen löschen (Platz auf dem Datenträger, Rendern).</summary>
    public bool DeleteInput { get; init; }
}

/// <summary>Bricht die laufende Arbeit <see cref="TargetId"/> zwischen Stufen, Bildern und Bändern ab.</summary>
public sealed record CancelRequest : WorkerMessage
{
    public int TargetId { get; init; }
}

/// <summary>
/// Rechen-Threads ändern, wirksam ab dem nächsten parallelen Abschnitt („Im Hintergrund weiterrechnen“: halbe Kerne, ADR-0078
/// Punkt 12).
/// </summary>
public sealed record ThreadsRequest : WorkerMessage
{
    public int Threads { get; init; }
}

/// <summary>Beendet den Hilfsprozess (Sitzung geschlossen).</summary>
public sealed record QuitRequest : WorkerMessage;

/// <summary>Nur für Tests (Umgebungsvariable <see cref="WorkerLimits.TestHooksVariable"/>): Absturz, Hängen, Ende.</summary>
public sealed record DebugRequest : WorkerMessage
{
    /// <summary>„crash“ (harter Abbruch), „hang“ (antwortet nie, auch nicht auf Abbrechen), „exit“ (Ende mit Code 3), „echo“.</summary>
    public required string Action { get; init; }
}

/// <summary>
/// Bildprüfung der Serien-Erkennung (ADR-0078 Punkt 4, Stufe C): ORB-Abgleich je Bildpaar auf Vorschaubildern (≈ 400 px aus dem
/// Cache des Katalogs, nie die Originale) — Überlappung und Bewegung (Schwenk, Stand, Zoom). Leicht: kein schwerer Lauf.
/// </summary>
public sealed record OverlapRequest : WorkerMessage
{
    public required IReadOnlyList<OverlapPair> Pairs { get; init; }

    /// <summary>Merkmale je Bild (ORB).</summary>
    public int MaxFeatures { get; init; } = 500;

    /// <summary>Lange Kante, auf die die Vorschaubilder vor dem Abgleich verkleinert werden.</summary>
    public int WorkEdge { get; init; } = 480;

    /// <summary>Fester Startwert für RANSAC — gleiche Eingabe, gleiches Ergebnis.</summary>
    public int Seed { get; init; } = 4_211;
}

/// <summary>Ein Bildpaar (A vor B in der Aufnahmefolge).</summary>
public sealed record OverlapPair
{
    public required string PathA { get; init; }

    public required string PathB { get; init; }
}

// ------------------------------------------------------------------ Antworten (Hilfsprozess → Lumora)

/// <summary>Ergebnis von <see cref="OverlapRequest"/> in derselben Reihenfolge wie die Paare.</summary>
public sealed record OverlapResult : WorkerMessage
{
    public required IReadOnlyList<OverlapMeasurement> Pairs { get; init; }
}

/// <summary>
/// Abgleich eines Paars: <see cref="Matched"/> = genug stimmige Treffer für eine Ähnlichkeitsabbildung B → A. Verschiebung in
/// Bruchteilen der Breite bzw. Höhe von A (positiv = B liegt rechts bzw. unten), Maßstab, Drehung in Grad, Überlappung als Anteil
/// der Fläche von A, dazu die Maße von A nach dem Verkleinern (Hoch- oder Querformat).
/// </summary>
public sealed record OverlapMeasurement
{
    public bool Matched { get; init; }

    /// <summary>Datei nicht lesbar (fehlt, kein Bild).</summary>
    public bool Unreadable { get; init; }

    public int Inliers { get; init; }

    public double Overlap { get; init; }

    public double Dx { get; init; }

    public double Dy { get; init; }

    public double Scale { get; init; } = 1;

    public double Rotation { get; init; }

    public int WidthA { get; init; }

    public int HeightA { get; init; }
}

/// <summary>Erste Zeile nach dem Start: Protokoll- und OpenCV-Version.</summary>
public sealed record ReadyMessage : WorkerMessage
{
    public int ProtocolVersion { get; init; }

    public string OpenCvVersion { get; init; } = string.Empty;

    public int Threads { get; init; }
}

/// <summary>Fortschritt einer Arbeit: Schritt (Code), Teil <see cref="Index"/> von <see cref="Count"/>, Anteil 0…1.</summary>
public sealed record ProgressMessage : WorkerMessage
{
    public WorkerStep Step { get; init; }

    public int Index { get; init; }

    public int Count { get; init; }

    public double Fraction { get; init; }
}

/// <summary>Ergebnis von <see cref="EstimateRequest"/>.</summary>
public sealed record EstimateResult : WorkerMessage
{
    public required AlignmentSpec Alignment { get; init; }

    /// <summary>Vorschlag der Aufnahmeart aus Abdeckung, Gimbal und Bildwinkel.</summary>
    public WireProjection SuggestedProjection { get; init; }

    /// <summary>Hinweise als Codes („dropped:3“, „gimbal“, „focal-estimated“ …).</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    public double Seconds { get; init; }

    public long PeakBytes { get; init; }

    /// <summary>Entwicklung der DNG-Quellen (nur mit DNG; gehört ins Rezept und ins Rendern).</summary>
    public RawDevelopSpec? Development { get; init; }

    /// <summary>Wie jede Quelle gelesen wurde (gleiche Reihenfolge wie die Quellen).</summary>
    public IReadOnlyList<SourceReport> Sources { get; init; } = [];
}

/// <summary>Ergebnis von <see cref="ComposeRequest"/> bzw. <see cref="RenderRequest"/>.</summary>
public sealed record ComposeResult : WorkerMessage
{
    public required string OutputPath { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    /// <summary>Maße bei voller Auflösung (Maßstab 1) mit denselben Einstellungen.</summary>
    public int FullWidth { get; init; }

    public int FullHeight { get; init; }

    /// <summary>Maßstab gegenüber voller Auflösung (1 = voll).</summary>
    public double Scale { get; init; }

    /// <summary>Geschätzte Speicherspitze bei voller Auflösung (Bytes).</summary>
    public long FullPeakBytes { get; init; }

    public required QualityCheck Check { get; init; }

    /// <summary>Hinweise als Codes („size-reduced:memory“, „size-reduced:jpeg-edge“, „tone:…“ …).</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>Tatsächlich verwendete Aufnahmeart (bei Automatisch der Vorschlag).</summary>
    public WireProjection Projection { get; init; }

    public double Seconds { get; init; }

    public long PeakBytes { get; init; }

    /// <summary>Ungeschnittenes Panorama mit Zuschnitt-Rahmen (nur Vorschau mit <see cref="ComposeRequest.FramePath"/>).</summary>
    public PreviewFrame? Frame { get; init; }

    /// <summary>Geschriebenes Format (Rendern; Vorschau immer JPEG).</summary>
    public WireOutputFormat Format { get; init; }

    /// <summary>Genauigkeit der Kette: 16 bei DNG-Quellen (eigene Entwicklung), sonst 8.</summary>
    public int Bits { get; init; } = 8;

    /// <summary>
    /// Rendern mit <see cref="RenderRequest.ExternalFill"/>: Ausschnitte der Lücken, die Lumora füllen darf; das Ergebnis ist noch
    /// nicht geschrieben, bis <see cref="FillRequest"/> kommt.
    /// </summary>
    public bool AwaitingFill { get; init; }

    public IReadOnlyList<FillPatch> FillPatches { get; init; } = [];
}

/// <summary>
/// Ein verkleinerter Ausschnitt einer Lücke (Stufe 3): Bild und Maske (PNG, 8 bit, Maske 255 = füllen) im Temp-Ordner des Katalogs,
/// gefüllt zurück nach <see cref="OutputPath"/> (gleiche Maße). <see cref="Kind"/>: „pole-top“/„pole-bottom“ (Zenit/Nadir des
/// 2 : 1-Bilds, als Blick senkrecht nach oben bzw. unten), „edge“ (Rand bei „Lücken füllen“).
/// </summary>
public sealed record FillPatch
{
    public int Id { get; init; }

    public required string ImagePath { get; init; }

    public required string MaskPath { get; init; }

    public required string OutputPath { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    public string Kind { get; init; } = "edge";
}

/// <summary>
/// Entwicklung der DNG-Quellen einer Serie (ADR-0078 Stufe 3, Abnahme Nr. 3): ein gemeinsamer Weißabgleich (Kamera-Neutral, Median der
/// Aufnahmewerte) und eine gemeinsame Belichtung — sonst bekäme jedes Bild eine eigene Farbe und Helligkeit, und die Nähte fielen auf.
/// Steht im Rezept, damit volle Auflösung und „Neu berechnen…“ dieselben Farben liefern wie die Vorschau.
/// </summary>
public sealed record RawDevelopSpec
{
    public int Version { get; init; } = 1;

    /// <summary>Gemeinsames Kamera-Neutral (R, G, B; Grün = 1).</summary>
    public required double[] Neutral { get; init; }

    /// <summary>
    /// Gemeinsamer Weißpunkt (x, y) bei DNG verschiedener Kameramodelle (Nachtrag 0.5.59): Kamera-Neutrale sind zwischen Modellen nicht
    /// vergleichbar — jedes Bild rechnet sein Neutral daraus mit der eigenen Farbmatrix. null = <see cref="Neutral"/> für alle (ein Modell).
    /// </summary>
    public double[]? WhiteXy { get; init; }

    /// <summary>Gemeinsame Belichtung der Serie (linearer Faktor auf die Entwicklung).</summary>
    public double Exposure { get; init; } = 1;

    /// <summary>Ausgleich je Quelle nach EXIF (Belichtungszeit, Blende, ISO) gegenüber dem Median, je SourceSpec.Index.</summary>
    public IReadOnlyList<RawSourceExposure> PerSource { get; init; } = [];

    /// <summary>Grundkurve (Schulter für die Lichter, sRGB-Gamma, sanftes S); aus nur für Tests (lineare Wiedergabe mit sRGB-Gamma).</summary>
    public bool Tone { get; init; } = true;

    /// <summary>DNG-Kameraprofil anwenden (HueSatMap, LookTable).</summary>
    public bool Profile { get; init; } = true;

    /// <summary>Objektiv-Korrektur aus den Opcodes (GainMap, WarpRectilinear).</summary>
    public bool Lens { get; init; } = true;

    /// <summary>Schärfung in voller Auflösung (Unschärfemaske, Anteil 0…1; 0 = aus).</summary>
    public double Sharpen { get; init; } = 0.7;

    /// <summary>Farbrauschen mindern (Cr/Cb leicht weichzeichnen, wie Rohkonverter).</summary>
    public bool NoiseReduction { get; init; } = true;
}

/// <summary>Belichtungsausgleich einer Quelle (linearer Faktor).</summary>
public sealed record RawSourceExposure(int Index, double Factor);

/// <summary>Wie eine Quelle gelesen wurde (Stufe 3).</summary>
public sealed record SourceReport
{
    public int Index { get; init; }

    public WireDecoder Decoder { get; init; }

    /// <summary>8 oder 16 (Genauigkeit beim Rendern).</summary>
    public int Bits { get; init; } = 8;

    /// <summary>Volle Maße nach Ausrichtung (und DNG-Zuschnitt).</summary>
    public int Width { get; init; }

    public int Height { get; init; }

    /// <summary>Grund des Rückfalls auf die Raw-Bilderweiterung (DngHeader.Unsupported), sonst null.</summary>
    public string? Fallback { get; init; }
}

/// <summary>Leseweg einer Quelle.</summary>
public enum WireDecoder
{
    /// <summary>WIC (JPEG, HEIC, PNG, TIFF).</summary>
    Standard = 0,

    /// <summary>Eigene 16-bit-Entwicklung (DNG).</summary>
    Dng = 1,

    /// <summary>Raw-Bilderweiterung über WIC (8 bit; andere Rohformate und nicht unterstützte DNG).</summary>
    RawCodec = 2,
}

/// <summary>Format des gespeicherten Ergebnisses.</summary>
public enum WireOutputFormat
{
    /// <summary>JPEG (8 bit).</summary>
    Jpeg = 0,

    /// <summary>TIFF 16 bit RGB, unkomprimiert, mit sRGB-Profil (Stufe 3).</summary>
    Tiff16 = 1,
}

/// <summary>Fehler einer Arbeit (der Hilfsprozess läuft weiter).</summary>
public sealed record ErrorMessage : WorkerMessage
{
    public WorkerErrorCode Code { get; init; }

    /// <summary>Technische Meldung (ohne Pfade persönlicher Dateien; nur für das Protokoll auf Debug-Ebene).</summary>
    public string Detail { get; init; } = string.Empty;
}

// ------------------------------------------------------------------ Bausteine

/// <summary>Eine Quelle: Pfad, Stelle in der Auswahl, Hinweise aus dem Katalog (fehlen sie, liest der Hilfsprozess die Datei).</summary>
public sealed record SourceSpec
{
    public required string Path { get; init; }

    /// <summary>Position in der Auswahl (0 = erstes Einzelbild).</summary>
    public int Index { get; init; }

    /// <summary>Brennweite KB (35 mm), null = aus der Datei lesen.</summary>
    public double? Focal35 { get; init; }

    /// <summary>Gimbal-Gier/-Neigung/-Rollen (DJI-XMP) in Grad, null = aus der Datei lesen.</summary>
    public double? GimbalYaw { get; init; }

    public double? GimbalPitch { get; init; }

    public double? GimbalRoll { get; init; }
}

/// <summary>Ausrichtung aus Phase 1 — steht im Rezept, damit volle Auflösung und „Neu berechnen“ nicht neu ausrichten.</summary>
public sealed record AlignmentSpec
{
    public int Version { get; init; } = 1;

    /// <summary>Kameras der verwendeten Quellen (volle, gedrehte Auflösung).</summary>
    public required IReadOnlyList<CameraSpec> Cameras { get; init; }

    /// <summary>Quellen (Index aus <see cref="SourceSpec.Index"/>), die nicht eingebunden werden konnten.</summary>
    public IReadOnlyList<int> Dropped { get; init; } = [];

    /// <summary>
    /// Teil von <see cref="Dropped"/>: Quellen, die überlappen, sich aber nicht sicher einsetzen ließen (kaum Treffer, z. B. nur
    /// Himmel, oder widersprüchliche Paare) und deshalb ausgelassen statt falsch eingebaut sind (0.5.50).
    /// </summary>
    public IReadOnlyList<int> Unplaced { get; init; } = [];

    /// <summary>Die Bilder decken 360° rundum ab.</summary>
    public bool Is360 { get; init; }

    /// <summary>Gimbal-Winkel dienten als Startwerte und zur Ausrichtung am Horizont.</summary>
    public bool UsedGimbal { get; init; }

    /// <summary>Restfehler des Bündelausgleichs in Pixeln bei voller Auflösung (Median / 90 %).</summary>
    public double ResidualMedianPx { get; init; }

    public double ResidualP90Px { get; init; }

    /// <summary>Belichtung, Weißabgleich und Vignettierung je Bild (nur angewandt, wenn das Modell die Überlappungen erklärt).</summary>
    public PhotometricSpec? Photometric { get; init; }

    /// <summary>„Nur verschieben“ (Scans): Ähnlichkeits-Abbildung je Kamera in Pixeln der vollen Auflösung.</summary>
    public IReadOnlyList<SimilaritySpec>? Similarity { get; init; }

    /// <summary>Startwert, mit dem diese Ausrichtung entstand.</summary>
    public int Seed { get; init; }

    /// <summary>
    /// Ausrichtung durch Hugin (Stufe 3 Teil C) statt eigener Kameras (<see cref="Cameras"/> ist dann leer): das optimierte Projekt
    /// steht im Rezept, damit volle Auflösung und „Neu berechnen…“ ohne neues Ausrichten rechnen.
    /// </summary>
    public HuginAlignmentSpec? Hugin { get; init; }
}

/// <summary>
/// Optimiertes Hugin-Projekt (PTO-Text ohne Pfade: Bilder heißen <c>src000.tif</c> …, ohne Kontrollpunkte), die Maße der Bilder, auf die
/// es sich bezieht (Vorschau-Lesegröße), und die Hugin-Version.
/// </summary>
public sealed record HuginAlignmentSpec
{
    public int Version { get; init; } = 1;

    /// <summary>Hugin-Version („2026.0.0“).</summary>
    public string ToolVersion { get; init; } = string.Empty;

    /// <summary>PTO-Zeilen <c>p</c>, <c>m</c> und je verwendeter Quelle eine <c>i</c>-Zeile (Reihenfolge = <see cref="Sources"/>).</summary>
    public required string Project { get; init; }

    /// <summary>Stelle (<c>SourceSpec.Index</c>) je <c>i</c>-Zeile.</summary>
    public required IReadOnlyList<int> Sources { get; init; }

    /// <summary>Kontrollpunkte und mittlerer bzw. größter Restfehler (Pixel der Projekt-Bilder).</summary>
    public int ControlPoints { get; init; }

    public double MeanErrorPx { get; init; }

    public double MaxErrorPx { get; init; }

    /// <summary>Wolken vor der Merkmalssuche ausgeblendet (Celeste).</summary>
    public bool Celeste { get; init; }
}

/// <summary>Kamera: Rotation (Kamera → Welt, zeilenweise), Brennweite und Verzeichnung bei voller Auflösung.</summary>
public sealed record CameraSpec
{
    public int Source { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    public double F { get; init; }

    public double K1 { get; init; }

    public double K2 { get; init; }

    public double Ppx { get; init; }

    public double Ppy { get; init; }

    public required double[] R { get; init; }
}

/// <summary>Photometrisches Modell (Hugin-Art, Spike 20 Runde 2), Werte je Kamera in derselben Reihenfolge wie die Kameras.</summary>
public sealed record PhotometricSpec
{
    public required double[] E { get; init; }

    public required double[] Wr { get; init; }

    public required double[] Wb { get; init; }

    public double B1 { get; init; }

    public double B2 { get; init; }

    public double B3 { get; init; }

    public bool Applied { get; init; }

    public double RmsBefore { get; init; }

    public double RmsAfter { get; init; }
}

/// <summary>Ähnlichkeits-Abbildung Bild → Leinwand: x' = A·x + B·y + Tx, y' = −B·x + A·y + Ty (volle Auflösung).</summary>
public sealed record SimilaritySpec
{
    public int Source { get; init; }

    public double A { get; init; }

    public double B { get; init; }

    public double Tx { get; init; }

    public double Ty { get; init; }
}

/// <summary>Einstellungen der Phase 2 (ComposeSettings aus ADR-0078 Punkt 3).</summary>
public sealed record ComposeSpec
{
    public WireProjection Projection { get; init; } = WireProjection.Auto;

    /// <summary>Kugel 360°: Horizontstreifen oder 2 : 1-Rundum-Bild (Zenit/Nadir einfach gefüllt).</summary>
    public WireSphereForm SphereForm { get; init; } = WireSphereForm.Band;

    public WireCrop Crop { get; init; } = WireCrop.Straight;

    /// <summary>Belichtung ausgleichen (photometrisches Modell + Blockverstärkung).</summary>
    public bool Exposure { get; init; } = true;

    /// <summary>Nähte suchen (Graph-Cut); aus = nur Mehrband-Überblendung über die ganze Überlappung.</summary>
    public bool Seams { get; init; } = true;

    /// <summary>Entgeisterung im Nahtband (optischer Fluss) — teuer, Standard nur bei voller Auflösung.</summary>
    public bool Deghost { get; init; } = true;

    /// <summary>Stärke des Tonwert-Angleichs an die Quellen, 0…1 (Helligkeitsverteilung und Buntheit; 0 = aus).</summary>
    public double ToneMatch { get; init; } = 0.75;

    /// <summary>
    /// Farbverstärkung nach dem Tonwert-Angleich in Prozent (Dynamik + leichte Sättigung, Hauttöne gedämpft, Grau bleibt grau,
    /// kein Abschneiden): 0 = aus (treu zu den Quellen), 100 = Standard „wie Photoshop“, höchstens 150. Ändert sich in der
    /// Vorschau-Sitzung nur sie bzw. <see cref="ToneMatch"/>, tont der Hilfsprozess das letzte Bild nur neu.
    /// </summary>
    public int ColorBoost { get; init; } = 100;

    /// <summary>Maßstab gegenüber voller Auflösung (≤ 0 = so groß wie die gelesenen Bilder erlauben).</summary>
    public double Scale { get; init; }

    /// <summary>Obergrenze der Ausgabe in Pixeln (0 = keine), z. B. Vorschau ≈ 5 MP.</summary>
    public long MaxOutputPixels { get; init; }

    /// <summary>Nahtsuche in Megapixeln (Spike 20: 0,5 MP; Vorschau 0,1 MP).</summary>
    public double SeamMegapixels { get; init; } = 0.5;
}

/// <summary>Prüfung vor dem Speichern (Nachtrag 0.5.44, Punkt 6): Restfehler, Nahtgüte, Zuschnitthöhe.</summary>
public sealed record QualityCheck
{
    public bool Passed { get; init; }

    /// <summary>Gründe als Codes („residual“, „seams“, „crop-height“, „crop-size“, „images-dropped“, „images-unplaced“, „tilted“, „misplaced“).</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    public double ResidualMedianPx { get; init; }

    public double ResidualP90Px { get; init; }

    /// <summary>Median der Nahtgüte (NCC im texturierten Nahtband, 1 = deckungsgleich), NaN ohne Messung.</summary>
    public double SeamNcc { get; init; } = double.NaN;

    /// <summary>Nahtgüte der schlechtesten Naht mit genug Textur (0.5.50), NaN ohne Messung.</summary>
    public double WorstSeamNcc { get; init; } = double.NaN;

    /// <summary>
    /// Median-Transferfehler des schlechtesten Bildpaars in Prozent der Bilddiagonale (0.5.50; ab 4 % gilt es als falsch
    /// platziert — „misplaced“), NaN ohne Messung (Ausrichtung aus dem Rezept).
    /// </summary>
    public double WorstPairPercent { get; init; } = double.NaN;

    /// <summary>Überlappende Quellen, die sich nicht sicher einsetzen ließen und ausgelassen sind (0.5.50).</summary>
    public int UnplacedImages { get; init; }

    /// <summary>Höhe des Zuschnitts quer zum Schwenk gegenüber der mittleren Bildhöhe (1 = eine Bildhöhe).</summary>
    public double CropHeightFraction { get; init; }

    /// <summary>Fläche des Zuschnitts gegenüber dem Rahmen der gedeckten Fläche (0…1).</summary>
    public double CropAreaFraction { get; init; } = 1;

    /// <summary>Ungedeckte Pixel im Zuschnitt vor jedem Füllen (ADR-0078 Nachtrag 0.5.47): „Gerade Kanten“ immer 0.</summary>
    public long UncoveredPixels { get; init; }

    public int UsedImages { get; init; }

    public int TotalImages { get; init; }
}

/// <summary>Aufnahmeart auf der Leitung (gleiche Reihenfolge wie Domain.PanoramaProjection).</summary>
public enum WireProjection
{
    Auto = 0,
    Spherical360 = 1,
    Cylindrical = 2,
    Perspective = 3,
    Vertical = 4,
    ShiftOnly = 5,
}

/// <summary>Form der Kugel 360°.</summary>
public enum WireSphereForm
{
    /// <summary>Horizontstreifen (wie die bisherigen Photoshop-Ergebnisse, ≈ 5 : 1).</summary>
    Band = 0,

    /// <summary>2 : 1-Rundum-Bild mit gefülltem Zenit und Nadir (GPano).</summary>
    Full = 1,
}

/// <summary>Zuschnitt.</summary>
public enum WireCrop
{
    /// <summary>Gerade Kanten: größtes Rechteck ohne Lücken (schmale Ränder werden gefüllt).</summary>
    Straight = 0,

    /// <summary>Lücken füllen: ganze Leinwand, Lücken weich gefüllt.</summary>
    Fill = 1,

    /// <summary>Ungeschnitten: ganze Leinwand, Lücken schwarz.</summary>
    None = 2,
}

/// <summary>Schritte der Rechenkette (Texte in Lumora).</summary>
public enum WorkerStep
{
    Load = 0,
    Features = 1,
    Match = 2,
    Bundle = 3,
    Exposure = 4,
    Seams = 5,
    Deghost = 6,
    Warp = 7,
    Blend = 8,
    Finish = 9,
    Write = 10,
}

/// <summary>Fehlerarten (Texte in Lumora).</summary>
public enum WorkerErrorCode
{
    Unknown = 0,

    /// <summary>Eine Quelle ließ sich nicht lesen (fehlt, gesperrt, Format).</summary>
    SourceUnreadable = 1,

    /// <summary>Zu wenige Quellen überlappen (weniger als 2 eingebunden).</summary>
    NotEnoughOverlap = 2,

    /// <summary>Die Prüfung vor dem Speichern hat das Ergebnis auch nach Wiederholung verworfen.</summary>
    CheckFailed = 3,

    /// <summary>Kein Arbeitsspeicher für die kleinste Stufe.</summary>
    OutOfMemory = 4,

    /// <summary>Abgebrochen.</summary>
    Canceled = 5,

    /// <summary>Anfrage passt nicht (z. B. Zusammensetzen ohne Ausrichtung).</summary>
    BadRequest = 6,

    /// <summary>OpenCV hat einen Fehler gemeldet.</summary>
    OpenCv = 7,

    /// <summary>Ergebnis ließ sich nicht schreiben.</summary>
    WriteFailed = 8,
}

/// <summary>Grenzen und feste Werte des Protokolls.</summary>
public static class WorkerLimits
{
    /// <summary>
    /// Längste Kante eines JPEG: das Format erlaubt 65 535 px, libjpeg(-turbo) in OpenCV schreibt höchstens 65 500
    /// (<c>JPEG_MAX_DIMENSION</c>) — deshalb diese Grenze.
    /// </summary>
    public const int MaxJpegEdge = 65_500;

    /// <summary>Längste Kante eines TIFF-Ergebnisses (klassisches TIFF mit 16-bit-Maßen in vielen Lesern).</summary>
    public const int MaxTiffEdge = 65_535;

    /// <summary>
    /// Größte TIFF-Datei: klassisches TIFF adressiert mit 32 bit (4 GiB); abzüglich Platz für Kopf, Profil und Metadaten. Darüber
    /// wählt der Hilfsprozess die größte passende Stufe (BigTIFF liest Windows nicht).
    /// </summary>
    public const long MaxTiffBytes = 4_294_967_295L - 64L * 1024 * 1024;

    /// <summary>
    /// Größtes Bild, das der Hilfsprozess liest (<c>OPENCV_IO_MAX_IMAGE_PIXELS</c>, OpenCV-Standard 2^30): 2^34 Pixel — ein Hugin-Ergebnis
    /// ist vor dem Zuschnitt größer als das gespeicherte Panorama und nur durch den Speicher begrenzt (Nachtrag 0.5.59).
    /// </summary>
    public const long MaxReadPixels = 1L << 34;

    /// <summary>Umgebungsvariable, die <see cref="DebugRequest"/> im Hilfsprozess zulässt (nur Tests).</summary>
    public const string TestHooksVariable = "LUMORA_IMAGING_WORKER_TEST";
}
