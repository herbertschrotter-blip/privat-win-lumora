using System.Globalization;
using Lumora.Domain.Enums;
using Lumora.Services.Metadata;

namespace Lumora.Imaging.Series;

/// <summary>Grenzen und Schwellen der Serien-Erkennung (ADR-0078 Punkt 4).</summary>
public static class SeriesLimits
{
    /// <summary>Version der Erkennung — eine neue Version erkennt alle Ordner neu (Benutzerzustand bleibt über den Abgleich).</summary>
    public const int DetectorVersion = 1;

    /// <summary>Unter dieser Sicherheit wird nichts gespeichert.</summary>
    public const double StoreThreshold = 0.5;

    /// <summary>Ab dieser Sicherheit: Rahmen, Filter, Ein-Klick (darunter nur als Vorschlag im Fenster).</summary>
    public const double OfferThreshold = 0.7;

    /// <summary>Höchstens so viele Fotos je Stapel der Datei-Spur (ein großer Ordner bleibt eine Einheit).</summary>
    public const int MaxBatchFiles = 500;

    /// <summary>Enger Lauf: Lücke ≤ max(3 s; 2,5 × Median-Lücke) und ≤ Panorama-Abstand (Einstellung, 15 s), höchstens 10 min.</summary>
    public const double TightMinGapSeconds = 3;

    public const double TightMedianFactor = 2.5;

    public static readonly TimeSpan TightMaxDuration = TimeSpan.FromMinutes(10);

    /// <summary>Intervall: mindestens 20 Fotos, gleichmäßig (±10 %, mindestens ±1 s bei Sekunden-Genauigkeit), Abstand 2 s–10 min.</summary>
    public const int IntervalMinPhotos = 20;

    public const double IntervalMinSeconds = 2;

    public const double IntervalMaxSeconds = 600;

    public const double IntervalSpread = 0.10;

    /// <summary>Belichtungsreihe: Stufen ≥ 0,7 EV, 2–9 Fotos.</summary>
    public const double BracketMinStepEv = 0.7;

    public const int BracketMaxPhotos = 9;

    /// <summary>Abgleich: dieselbe Serie ab 50 % gemeinsamer Fotos (bezogen auf die kleinere).</summary>
    public const double MatchShare = 0.5;

    /// <summary>Vorhandenes Ergebnis: Seitenverhältnis ≥ 2 : 1 bzw. ≥ 1,5 × die Pixel eines Einzelbilds.</summary>
    public const double WideAspect = 2.0;

    public const double WidePixelFactor = 1.5;

    /// <summary>Haben so viele andere Bilder derselben Kamera genau diese Maße, ist es ein Sensor-Format, kein zusammengesetztes Ergebnis.</summary>
    public const int SensorFormatMinFiles = 3;

    /// <summary>Spielraum der Aufnahmezeit eines vorhandenen Ergebnisses um die Serie (Sekunden-Genauigkeit, Rundung).</summary>
    public static readonly TimeSpan ExistingResultSlack = TimeSpan.FromSeconds(2);

    /// <summary>Panorama aus der Hand: Überlappung 15–70 % je Nachbarpaar.</summary>
    public const double PanoramaMinOverlap = 0.15;

    public const double PanoramaMaxOverlap = 0.70;

    /// <summary>Stand (Serienbild): Überlappung ≥ 85 %, kaum Verschiebung.</summary>
    public const double StandMinOverlap = 0.85;

    /// <summary>Vorschlag Serienbild: Entrauschen ab ISO 800, Leute entfernen ab 5 Fotos über ≥ 10 s, Gruppenfoto ab 2 Gesichtern.</summary>
    public const int DenoiseMinIso = 800;

    public const int RemovePeopleMinPhotos = 5;

    public const double RemovePeopleMinSeconds = 10;

    public const int GroupShotMinFaces = 2;
}

/// <summary>Einstellungen › Zusammenfügen › Serien erkennen (ADR-0078 Punkt 17, Settings-Tabelle <c>series.*</c>).</summary>
/// <param name="Kinds">Erkannte Arten; null = alle.</param>
/// <param name="BurstGapSeconds">Zeitabstand Serienbild bzw. Belichtungsreihe (Standard 2 s).</param>
/// <param name="PanoramaGapSeconds">Größter Zeitabstand im engen Lauf (Standard 15 s).</param>
/// <param name="MinPhotos">Mindestens so viele Fotos (Standard 3).</param>
/// <param name="ShowDismissed">„Verworfene zeigen“ in der Galerie (Teil B).</param>
/// <param name="CollapseSources">„Quellen zusammengefügter Serien in der Galerie einklappen“ (Standard an, Abnahme Nr. 13).</param>
/// <param name="StackBackgroundFrom">Stapel ab so vielen Serien „nebenbei“ (Standard 3).</param>
public sealed record SeriesSettings(
    bool Enabled = true,
    IReadOnlySet<SeriesKind>? Kinds = null,
    double BurstGapSeconds = 2,
    double PanoramaGapSeconds = 15,
    int MinPhotos = 3,
    bool ShowDismissed = false,
    bool CollapseSources = true,
    int StackBackgroundFrom = 3)
{
    public static SeriesSettings Default { get; } = new();

    public bool Detects(SeriesKind kind) => Kinds is null || Kinds.Contains(kind);

    /// <summary>Was die Erkennung beeinflusst (Teil der Ordner-Signatur — eine Änderung erkennt neu).</summary>
    public string DetectionFingerprint
        => string.Create(CultureInfo.InvariantCulture,
            $"k{(Kinds is null ? "*" : string.Join(",", Kinds.Order().Select(k => (int)k)))}b{BurstGapSeconds:0.##}p{PanoramaGapSeconds:0.##}m{MinPhotos}");
}

/// <summary>Ob eine Datei gelesen werden darf (ADR-0078 Punkt 14).</summary>
public enum SeriesPhotoAccess
{
    /// <summary>Lokal — Dateikopf und Vorschaubild dürfen gelesen werden.</summary>
    Local = 0,

    /// <summary>OneDrive-Platzhalter (nur online): nie öffnen, nur Katalogdaten.</summary>
    OnlineOnly = 1,

    /// <summary>Wurzel nicht erreichbar bzw. Datei nicht da: nur Katalogdaten, nie als „fehlt“ gewertet.</summary>
    Unreachable = 2,
}

/// <summary>Ein Foto als Eingabe der Erkennung (Katalogzeile plus gelesene Aufnahmeangaben).</summary>
/// <param name="Faces">Erkannte Gesichter (Vorschlag „Bestes Gruppenfoto“).</param>
public sealed record SeriesPhoto(
    int FileId,
    string Name,
    string Extension,
    DateTime? CapturedAt,
    string? Camera,
    int? Width,
    int? Height,
    SeriesPhotoAccess Access = SeriesPhotoAccess.Local,
    CaptureDetails? Details = null,
    int Faces = 0)
{
    /// <summary>Aufnahmezeit mit Bruchteil der Sekunde (sobald gelesen).</summary>
    public DateTime? Time => CapturedAt?.AddMilliseconds(Details?.SubSecMs ?? 0);

    public bool IsRaw => Merge.MergeLimits.RawExtensions.Contains(Extension);

    public long? Pixels => Width is > 0 && Height is > 0 ? (long)Width.Value * Height.Value : null;

    /// <summary>Lange durch kurze Kante.</summary>
    public double? Aspect => Width is > 0 && Height is > 0 ? Math.Max(Width.Value, Height.Value) / (double)Math.Min(Width.Value, Height.Value) : null;

    public string Stem => Path.GetFileNameWithoutExtension(Name);
}

/// <summary>Art eines Laufs aus Stufe A.</summary>
public enum SeriesRunKind
{
    /// <summary>DJI-Panorama-Ordner (immer Kandidat).</summary>
    DjiFolder = 0,

    /// <summary>Enger Zeitlauf einer Kamera.</summary>
    Tight = 1,

    /// <summary>Gleichmäßiger Abstand über viele Fotos.</summary>
    Interval = 2,
}

/// <summary>Kandidat aus Stufe A (nach Zeit sortiert).</summary>
public sealed record SeriesRun(SeriesRunKind Kind, IReadOnlyList<SeriesPhoto> Photos)
{
    public string? Camera => Photos.Select(p => p.Camera).FirstOrDefault(c => c is not null);

    public TimeSpan? Duration => Photos.Count > 0 && Photos[0].Time is { } first && Photos[^1].Time is { } last ? last - first : null;
}

/// <summary>Ergebnis von Stufe A eines Ordners: Läufe und breite Dateien (mögliche schon vorhandene Ergebnisse).</summary>
public sealed record SeriesStageA(IReadOnlyList<SeriesRun> Runs, IReadOnlyList<SeriesPhoto> Wide);

/// <summary>Ein Foto einer erkannten Serie mit Rolle („row:2/yaw:45“, „ev:-2“).</summary>
public sealed record DetectedSeriesItem(int FileId, DateTime? Time, string? Role = null);

/// <summary>Eine erkannte Serie (Klassifizierer, vor dem Abgleich).</summary>
public sealed record DetectedSeries(
    SeriesKind Kind,
    MergeMethod Method,
    PanoramaProjection? Projection,
    double Confidence,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<DetectedSeriesItem> Items,
    string? Camera)
{
    public DateTime? First => Items.Select(i => i.Time).Where(t => t is not null).Min();

    public DateTime? Last => Items.Select(i => i.Time).Where(t => t is not null).Max();
}

/// <summary>
/// Gründe als Codes (ADR-0078 Punkt 4: „Gründe als Codes, Texte erst in der Oberfläche“; nie Namen oder Pfade). Mit Wert:
/// „code:wert“.
/// </summary>
public static class SeriesReasons
{
    public const string DjiFolder = "dji-folder";
    public const string Gimbal = "gimbal";

    /// <summary>Reihen nach Neigung mit Fotos je Reihe, „gimbal-rows:8-8-8-2“.</summary>
    public const string GimbalRows = "gimbal-rows";

    /// <summary>Gier-Spanne in Grad.</summary>
    public const string YawSpan = "yaw-span";

    /// <summary>Tiefste Neigung in Grad.</summary>
    public const string PitchMin = "pitch-min";

    public const string Count = "count";

    /// <summary>Dauer in Sekunden.</summary>
    public const string Duration = "duration";

    public const string SameCamera = "same-camera";

    /// <summary>So viele Fotos liegen nur in OneDrive (nur Katalogdaten).</summary>
    public const string OnlineOnly = "online-only";

    /// <summary>So viele Fotos liegen auf einem nicht erreichbaren Laufwerk.</summary>
    public const string Unreachable = "unreachable";

    /// <summary>Mittlere Überlappung der Nachbarn in Prozent (Bildprüfung).</summary>
    public const string Overlap = "overlap";

    /// <summary>Bewegung: pan, tilt, stand, zoom.</summary>
    public const string Motion = "motion";

    /// <summary>Panorama ohne sicheren Vorschlag der Aufnahmeart.</summary>
    public const string NoSuggestion = "no-suggestion";

    /// <summary>EXIF-Belichtungsreihe (<c>ExposureMode</c> = 2).</summary>
    public const string AutoBracket = "auto-bracket";

    /// <summary>Belichtungsstufen (Anzahl), „ev-steps:5“.</summary>
    public const string EvSteps = "ev-steps";

    /// <summary>Spanne der Belichtung in EV, „ev-range:4.0“.</summary>
    public const string EvRange = "ev-range";

    public const string Iso = "iso";

    /// <summary>Gleichmäßiger Abstand in Sekunden.</summary>
    public const string Interval = "interval";

    public const string FocusWalk = "focus-walk";

    /// <summary>Gesichter je Foto (Gruppenfoto).</summary>
    public const string Faces = "faces";

    /// <summary>Positionen × Belichtungen, „brackets:26x3“.</summary>
    public const string Brackets = "brackets";

    /// <summary>Bildprüfung nicht möglich (kein Rechen-Prozess, keine Vorschaubilder).</summary>
    public const string NoImageCheck = "no-image-check";

    /// <summary>Schon vorhandenes Ergebnis (eigene Datei) zugeordnet.</summary>
    public const string ExistingResult = "existing-result";

    /// <summary>So viele Kopien derselben Aufnahme (gleiche Zeit und Gimbal-Stellung) nicht in die Serie genommen.</summary>
    public const string Copies = "copies";

    /// <summary>Wert eines Codes „code:wert“ bzw. null.</summary>
    public static string? ValueOf(IEnumerable<string> reasons, string code)
        => reasons.Select(r => r.Split(':', 2)).FirstOrDefault(p => p.Length == 2 && p[0] == code)?[1];

    public static string With(string code, object value) => string.Create(CultureInfo.InvariantCulture, $"{code}:{value}");
}
