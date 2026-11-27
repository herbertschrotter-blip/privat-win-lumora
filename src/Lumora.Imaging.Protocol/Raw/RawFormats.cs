namespace Lumora.Imaging.Protocol.Raw;

/// <summary>Rohformate (Endungen) — Lumora (Analyse, Quelle wählen) und Hilfsprozess (Leseweg) brauchen dieselbe Liste (Stufe 3).</summary>
public static class RawFormats
{
    /// <summary>Endung der Formate mit eigener 16-bit-Entwicklung.</summary>
    public const string DngExtension = ".dng";

    public static readonly IReadOnlySet<string> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".dng", ".cr2", ".cr3", ".crw", ".nef", ".nrw", ".arw", ".srf", ".sr2", ".orf", ".rw2", ".raf", ".pef", ".srw", ".raw", ".rwl", ".3fr", ".iiq", ".erf", ".kdc", ".mrw", ".x3f",
    };

    public static bool IsRaw(string? pathOrExtension)
        => pathOrExtension is not null && Extensions.Contains(pathOrExtension.StartsWith('.') ? pathOrExtension : Path.GetExtension(pathOrExtension));

    public static bool IsDng(string? pathOrExtension)
        => pathOrExtension is not null && string.Equals(pathOrExtension.StartsWith('.') ? pathOrExtension : Path.GetExtension(pathOrExtension), DngExtension, StringComparison.OrdinalIgnoreCase);
}
