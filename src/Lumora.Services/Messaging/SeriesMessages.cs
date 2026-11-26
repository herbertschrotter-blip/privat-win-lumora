namespace Lumora.Services.Messaging;

// Serien (ADR-0078 Punkt 4, Stufe 2). Gesendet vom Thread-Pool — UI-Empfänger müssen selbst dispatchen.

/// <summary>Was sich an Serien geändert hat.</summary>
public enum SeriesChangeKind
{
    /// <summary>Die Erkennung hat Serien angelegt, geändert oder entfernt (Rahmen, Chip, Serien-Leiste neu laden).</summary>
    Detected = 0,

    /// <summary>Zustand geändert: gesehen, „Keine Serie“, wieder hergestellt (Zähler „n neu“, Rahmen).</summary>
    State = 1,

    /// <summary>Fotos von Hand hinzugefügt bzw. herausgenommen („Serie anpassen“).</summary>
    Items = 2,

    /// <summary>Ein schon vorhandenes Ergebnis (eigene Datei, z. B. aus Photoshop) wurde einer Serie zugeordnet.</summary>
    ExistingResult = 3,
}

/// <summary>
/// Serien einer Bibliothek haben sich geändert; <paramref name="SeriesIds"/> leer = unbekannt welche (ganze Bibliothek neu
/// laden). „Zusammengefügt“ folgt aus <see cref="MergeSavedMessage"/> bzw. <see cref="FilesChangedMessage"/> (abgeleitet).
/// </summary>
public sealed record SeriesChangedMessage(int LibraryId, SeriesChangeKind Kind, IReadOnlyList<int> SeriesIds);

/// <summary>Fortschritt der Serien-Erkennung (gedrosselt). <paramref name="Message"/> ohne <paramref name="IsRunning"/> = Wartegrund.</summary>
/// <param name="Done">Erledigte Fotos dieses Durchgangs (geänderter Ordner).</param>
/// <param name="Total">Fotos aller geänderten Ordner dieses Durchgangs.</param>
public sealed record SeriesIndexStatus(bool IsRunning, int Done, int Total, string? Message = null)
{
    public static SeriesIndexStatus Idle { get; } = new(false, 0, 0);
}

/// <summary>Fortschritt der Serien-Erkennung (Aktivitäts-Anzeige „Serien erkennen · 12 400 / 48 000“).</summary>
public sealed record SeriesIndexStatusMessage(SeriesIndexStatus Status);

/// <summary>
/// Einstellungen › Zusammenfügen › Serien wurden gespeichert (Teil B 0.5.53): die Galerie liest „Quellen einklappen“ und
/// „Verworfene zeigen“ neu.
/// </summary>
public sealed record SeriesSettingsChangedMessage;
