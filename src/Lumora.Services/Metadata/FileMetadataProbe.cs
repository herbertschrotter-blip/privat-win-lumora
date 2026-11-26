using System.Collections.Concurrent;

namespace Lumora.Services.Metadata;

/// <summary>
/// Was ein Lesedurchgang aus dem Dateikopf holt: Aufnahmedatum, Koordinate und GPS-Angaben (ohne Dateiname/XMP-Begleitdatei),
/// seit ADR-0078 Stufe 2 auch die Aufnahmeangaben der Serien-Erkennung (<see cref="Capture"/>: Belichtung, Brennweite,
/// DJI-Gimbal aus dem eingebetteten XMP).
/// </summary>
public sealed record FileMetadata(CaptureDateValue? MediaDate, GeoReading? MediaGps, GpsExifDetails? GpsDetails, CaptureDetails? Capture = null)
{
    public static FileMetadata Empty { get; } = new(null, null, null);
}

/// <summary>
/// Liest den Dateikopf einer Datei einmal für Aufnahmedatum, Orte und Genauigkeit (ADR-0074) und merkt sich das Ergebnis
/// kurz — der Hintergrund-Planer lässt die drei Dienste Stapel um Stapel über dieselben Dateien laufen, so dass nur der
/// erste die Datei öffnet.
/// </summary>
public interface IFileMetadataProbe
{
    FileMetadata Read(string path);
}

/// <summary>
/// Standard-Umsetzung: eine geöffnete Datei, vier Leser (<see cref="MediaDateReader"/>, <see cref="MediaGpsReader"/>,
/// <see cref="ExifGpsDetailsReader"/>, <see cref="CaptureDetailsReader"/> — Letzterer seit ADR-0078 für die Serien-Erkennung). Merkt sich höchstens <see cref="Capacity"/> Dateien, gültig solange Größe und
/// Änderungszeit gleich sind (eine kurze Abfrage statt eines erneuten Lesens). Eine nicht lesbare Datei (gesperrt, Fehler) merkt er
/// sich nicht — sie gilt sonst bis zur nächsten Änderung als „leer“ (Nachtrag 0.5.54).
/// </summary>
public sealed class FileMetadataProbe : IFileMetadataProbe
{
    public const int Capacity = 4096;

    private readonly ConcurrentDictionary<string, Entry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private long _clock;

    /// <summary>Wie oft wirklich gelesen wurde (Tests, Protokoll).</summary>
    public long Reads => Interlocked.Read(ref _reads);

    private long _reads;

    public FileMetadata Read(string path)
    {
        if (!TryStat(path, out var length, out var modified))
        {
            return FileMetadata.Empty;
        }

        if (_cache.TryGetValue(path, out var hit) && hit.Length == length && hit.Modified == modified)
        {
            hit.LastUse = Interlocked.Increment(ref _clock);
            return hit.Metadata;
        }

        var metadata = ReadOnce(path, out var failed);
        Interlocked.Increment(ref _reads);
        if (failed)
        {
            return metadata; // nicht lesbar (gesperrt, Fehler): nicht merken — der nächste Aufruf liest neu (Nachtrag 0.5.54)
        }

        _cache[path] = new Entry(length, modified, metadata) { LastUse = Interlocked.Increment(ref _clock) };
        if (_cache.Count > Capacity)
        {
            Trim();
        }

        return metadata;
    }

    /// <summary>Ein Lesedurchgang; <paramref name="failed"/>: die Datei ließ sich nicht öffnen bzw. lesen (dann leer, aber nicht „nichts gefunden“).</summary>
    internal static FileMetadata ReadOnce(string path, out bool failed)
    {
        failed = false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, FileOptions.RandomAccess);
            var date = MediaDateReader.Read(stream);
            stream.Position = 0;
            var gps = MediaGpsReader.Read(stream);
            stream.Position = 0;
            var details = ExifGpsDetailsReader.Read(stream);
            stream.Position = 0;
            return new FileMetadata(date, gps, details, ReadCapture(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            failed = true;
            return FileMetadata.Empty;
        }
    }

    /// <summary>
    /// Aufnahmeangaben der Serien-Erkennung (ADR-0078 Stufe B): wenige weitere Verzeichnis-Lesungen und das eingebettete XMP. Ein
    /// Zusatz — ein unerwarteter Fehler darin (kaputtes XMP o. ä.) kostet nicht Datum und Ort, die schon gelesen sind (Nachtrag 0.5.54).
    /// </summary>
    private static CaptureDetails? ReadCapture(Stream stream)
    {
        try
        {
            return CaptureDetailsReader.Read(stream);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static bool TryStat(string path, out long length, out DateTime modified)
    {
        try
        {
            var info = new FileInfo(path);
            length = info.Length;
            modified = info.LastWriteTimeUtc;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            length = 0;
            modified = default;
            return false;
        }
    }

    /// <summary>Die ältere Hälfte vergessen.</summary>
    private void Trim()
    {
        var cut = _cache.Values.Select(e => e.LastUse).OrderBy(t => t).ElementAtOrDefault(_cache.Count / 2);
        foreach (var (key, entry) in _cache)
        {
            if (entry.LastUse <= cut)
            {
                _cache.TryRemove(key, out _);
            }
        }
    }

    private sealed record Entry(long Length, DateTime Modified, FileMetadata Metadata)
    {
        public long LastUse { get; set; }
    }
}
