namespace Lumora.Domain.Enums;

/// <summary>Art einer erkannten Serie (ADR-0078 Punkt 4/11). Bestimmt Rahmenfarbe (Abnahme Nr. 20) und Vorschlag.</summary>
public enum SeriesKind
{
    /// <summary>Serienbild: ≥ 3 Fotos kurz hintereinander mit gleichen Einstellungen.</summary>
    Burst = 0,

    Panorama = 1,

    /// <summary>Belichtungsreihe (automatische Reihe bzw. gestufte Belichtung).</summary>
    ExposureBracket = 2,

    /// <summary>Fokusreihe (wandernder Fokusabstand bei gleicher Belichtung).</summary>
    FocusBracket = 3,

    /// <summary>Intervall (gleichmäßiger Abstand, Zeitraffer).</summary>
    Interval = 4,

    /// <summary>Panorama-Belichtungsreihe (wiederkehrende Gimbal-Stellungen mit 3 oder 5 Belichtungen).</summary>
    PanoramaBracket = 5,
}

/// <summary>Benutzerzustand einer Serie; „zusammengefügt“ wird nicht gespeichert, sondern abgeleitet (ADR-0078 Punkt 4).</summary>
public enum SeriesState
{
    New = 0,

    /// <summary>Einmal geöffnet (Serien-Leiste) — zählt nicht mehr als „neu“.</summary>
    Seen = 1,

    /// <summary>„Keine Serie“ — bleibt über jede neue Erkennung erhalten, wieder herstellbar.</summary>
    Dismissed = 2,
}

/// <summary>Herkunft eines Fotos in einer Serie.</summary>
public enum SeriesItemOrigin
{
    /// <summary>Von der Erkennung gefunden (wird bei jeder neuen Erkennung ersetzt).</summary>
    Detected = 0,

    /// <summary>Von Hand hinzugefügt („Zur Serie hinzufügen ▸“).</summary>
    Added = 1,

    /// <summary>Von Hand herausgenommen („Serie anpassen“) — bleibt draußen, auch wenn die Erkennung es wieder findet.</summary>
    Excluded = 2,
}
