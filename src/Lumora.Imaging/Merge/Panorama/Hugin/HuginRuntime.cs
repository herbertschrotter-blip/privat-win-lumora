using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Lumora.Services.Infrastructure;
using Lumora.Services.ModelPackages;

namespace Lumora.Imaging.Merge.Panorama.Hugin;

/// <summary>Zustand von „Mit Hugin rechnen“.</summary>
public enum HuginState
{
    /// <summary>Paket geladen, alle Werkzeuge da, Pfade für die Werkzeuge geeignet.</summary>
    Ready = 0,

    /// <summary>Nicht geladen (Einstellungen › Modelle &amp; Daten).</summary>
    NotInstalled = 1,

    /// <summary>Geladen, aber unvollständig oder defekt.</summary>
    Broken = 2,

    /// <summary>Ein nötiger Ordner hat Zeichen, die die Hugin-Werkzeuge nicht verarbeiten, und keinen kurzen Namen.</summary>
    PathUnsupported = 3,

    /// <summary>In der versteckten Bibliothek gesperrt (ADR-0078 Punkt 13).</summary>
    BlockedHidden = 4,
}

/// <summary>Zustand mit Version („2026.0.0“) und Grund für die Oberfläche.</summary>
public sealed record HuginStatus(HuginState State, string? Version, string? Reason, bool IsOverridden = false)
{
    public bool IsReady => State == HuginState.Ready;

    /// <summary>„Hugin 2026.0.0“.</summary>
    public string DisplayName => "Hugin" + (string.IsNullOrEmpty(Version) ? string.Empty : " " + Version);
}

/// <summary>Ist Hugin bereit, und mit welchen Werkzeugen und Arbeitsordnern wird es gestartet?</summary>
public interface IHuginRuntime
{
    HuginStatus GetStatus();

    /// <summary>Startet Werkzeuge (nur bei <see cref="HuginState.Ready"/>).</summary>
    IHuginProcessRunner CreateRunner();

    /// <summary>
    /// Arbeitsordner unter <paramref name="parent"/> (Temp-Ordner des Katalogs) anlegen und den Pfad für die Werkzeuge liefern (bei Bedarf
    /// den kurzen Namen); null, wenn der Ordner für Hugin nicht erreichbar ist.
    /// </summary>
    string? CreateWorkDirectory(string parent);
}

/// <summary>
/// Hugin aus Modelle &amp; Daten (<see cref="IHuginPackage"/>): bereit, wenn alle Werkzeuge da sind und ihr Ordner für die Werkzeuge
/// selbst erreichbar ist (ANSI-Codepage bzw. kurzer Name, <see cref="HuginPaths"/>). Die Version kommt aus dem Paket.
/// </summary>
public sealed class HuginRuntime(IHuginPackage package, ICatalogStoragePaths storage, ILogger<HuginRuntime>? logger = null) : IHuginRuntime
{
    private readonly ILogger _logger = logger ?? (ILogger)NullLogger<HuginRuntime>.Instance;

    public HuginStatus GetStatus()
    {
        var status = package.ComputeReadiness();
        if (status.State == ModelPackageState.NotInstalled)
        {
            return new HuginStatus(HuginState.NotInstalled, null, MergeTexts.HuginNotInstalled, package.IsOverridden);
        }

        if (package.ToolDirectory is not { } bin || !status.IsInstalled)
        {
            return new HuginStatus(HuginState.Broken, null, MergeTexts.HuginBroken(status.Detail), package.IsOverridden);
        }

        if (HuginPaths.ToolSafe(bin) is null)
        {
            return new HuginStatus(HuginState.PathUnsupported, HuginPackage.Version, MergeTexts.HuginPathUnsupported, package.IsOverridden);
        }

        if (HuginPaths.ToolSafe(storage.TempRoot) is null && !CanUseShortName(storage.TempRoot))
        {
            return new HuginStatus(HuginState.PathUnsupported, HuginPackage.Version, MergeTexts.HuginTempUnsupported, package.IsOverridden);
        }

        return new HuginStatus(HuginState.Ready, HuginPackage.Version, null, package.IsOverridden);
    }

    public IHuginProcessRunner CreateRunner()
    {
        var bin = package.ToolDirectory ?? throw new InvalidOperationException("Hugin ist nicht bereit.");
        var safeBin = HuginPaths.ToolSafe(bin) ?? throw new InvalidOperationException("Hugin-Ordner ist für die Werkzeuge nicht erreichbar.");
        var runtime = package.RuntimeDirectory is { } r ? HuginPaths.ToolSafe(r) : null;
        return new HuginProcessRunner(safeBin, runtime, _logger);
    }

    public string? CreateWorkDirectory(string parent)
    {
        var dir = Path.Combine(parent, "hugin-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(dir);
        var safe = HuginPaths.ToolSafe(dir);
        if (safe is null)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Hugin: Arbeitsordner nicht gelöscht");
            }
        }

        return safe;
    }

    /// <summary>Der Temp-Ordner selbst ist nicht darstellbar: erreichbar, wenn er (angelegt) einen kurzen Namen hat.</summary>
    private static bool CanUseShortName(string tempRoot)
    {
        try
        {
            Directory.CreateDirectory(tempRoot);
            return HuginPaths.ToolSafe(tempRoot) is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>Ohne Modelle &amp; Daten (Tests, eingeschränkte Sitzungen): Hugin ist nicht geladen.</summary>
public sealed class NoHuginRuntime : IHuginRuntime
{
    public HuginStatus GetStatus() => new(HuginState.NotInstalled, null, MergeTexts.HuginNotInstalled);

    public IHuginProcessRunner CreateRunner() => throw new InvalidOperationException("Hugin ist nicht geladen.");

    public string? CreateWorkDirectory(string parent) => null;
}
