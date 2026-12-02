using System.Diagnostics;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;

namespace Lumora.Services.ModelPackages;

/// <summary>
/// Hugin als Eintrag in Einstellungen › Modelle &amp; Daten (ADR-0078 Abnahme Nr. 2, ADR-0070 Nachtrag 0.5.58): ein eigenständiges
/// Panorama-Programm (GPL), das Lumora nie einbindet, sondern als eigenen Prozess aufruft. Geladen wird nur nach Bestätigung genau
/// das geprüfte Installationspaket (Größe + SHA-256); es wird per Verwaltungs-Entpacken (<c>msiexec /a</c>) nur entpackt — keine
/// Installation, keine Verknüpfungen, kein Eintrag in „Apps“. Nie im Repo, nie im portablen Paket.
/// </summary>
public static class HuginPackage
{
    public const string Id = "programs.hugin";

    /// <summary>Hugin-Version dieses Pakets.</summary>
    public const string Version = "2026.0.0";

    public const string MsiName = "Hugin-2026.0.0-win64.msi";

    public const long MsiSize = 50_270_208;

    public const string MsiSha256 = "045e304ad231cd6db6836f4395940ca65ab67f0d5d9d6bbee936ff0782a611f6";

    /// <summary>Offizielle Projektseite auf SourceForge; Lumora folgt der Weiterleitung zum Spiegel.</summary>
    public static readonly Uri DownloadUri = new("https://sourceforge.net/projects/hugin/files/hugin/hugin-2026.0/Hugin-2026.0.0-win64.msi/download");

    /// <summary>Unterordner des Modellordners.</summary>
    public const string FolderName = "hugin";

    /// <summary>Ordner, in den entpackt wird (relativ zum Paket-Ordner).</summary>
    public const string ExtractFolder = Version;

    /// <summary>Werkzeuge im entpackten Paket (relativ zum Entpack-Ordner).</summary>
    public const string BinRelative = "Hugin\\bin";

    /// <summary>Laufzeit-Bibliotheken (VC++), die eine Installation nach System32 legen würde — Lumora hängt sie an den Suchpfad.</summary>
    public const string RuntimeRelative = "System64";

    /// <summary>Umgebungsvariable mit einem fertigen <c>bin</c>-Ordner (Entwicklung/Tests): nur anzeigen und prüfen, nie laden oder entfernen.</summary>
    public const string OverrideVariable = "LUMORA_HUGIN_DIR";

    /// <summary>Werkzeuge, die „Mit Hugin rechnen“ braucht (ohne <c>.exe</c>).</summary>
    public static readonly IReadOnlyList<string> RequiredTools = ["cpfind", "cpclean", "linefind", "autooptimiser", "pano_modify", "checkpto", "nona", "enblend"];

    public static ModelPackageDefinition Definition { get; } = new(
        Id,
        "Panorama-Programm",
        "Hugin",
        "„Mit Hugin rechnen“ im Fenster „Zusammenfügen“ — zum Vergleich mit der eigenen Kette, etwa bei Felsen im Nahbereich.",
        ModelPackageGroup.Program,
        Version,
        new ModelPackageOrigin("Hugin-Projekt (hugin.sourceforge.io)", new Uri("https://hugin.sourceforge.io/")),
        "GPL-2.0 oder später — eigenes Programm, von Lumora nur aufgerufen, nicht eingebunden",
        DownloadSize: MsiSize,
        FolderName: FolderName,
        Files: [new ModelPackageFile(MsiName, MsiSize, MsiSha256)],
        UpdateSource: null,
        Note: "Das Installationspaket wird nur entpackt (ohne Installation, ohne Verknüpfungen, ≈ 135 MB); Lumora startet die Werkzeuge als eigene Prozesse.");
}

/// <summary>Zustand und Ort der Hugin-Werkzeuge für „Zusammenfügen“ (Imaging) — ohne Netz, ohne Prüfsummen.</summary>
public interface IHuginPackage
{
    /// <summary><c>bin</c>-Ordner mit allen <see cref="HuginPackage.RequiredTools"/>, sonst null.</summary>
    string? ToolDirectory { get; }

    /// <summary>Ordner mit den Laufzeit-Bibliotheken des Pakets (für den Suchpfad), sonst null.</summary>
    string? RuntimeDirectory { get; }

    /// <summary>Ordner über <see cref="HuginPackage.OverrideVariable"/> vorgegeben.</summary>
    bool IsOverridden { get; }

    /// <summary>Zustand wie in Modelle &amp; Daten.</summary>
    ModelPackageStatus ComputeStatus();

    /// <summary>Derselbe Zustand ohne den Platzbedarf (geht nicht durch den entpackten Ordner — für jede Vorschau und jedes Fenster).</summary>
    ModelPackageStatus ComputeReadiness();
}

/// <summary>Entpackt ein Windows-Installationspaket ohne Installation (hinter einer Schnittstelle für Tests).</summary>
public interface IMsiExtractor
{
    /// <summary>Verwaltungs-Entpacken von <paramref name="msiPath"/> nach <paramref name="targetDir"/> (wird angelegt).</summary>
    Task ExtractAsync(string msiPath, string targetDir, CancellationToken ct);
}

/// <summary>
/// <c>msiexec /a &lt;paket&gt; /qn TARGETDIR=&lt;ziel&gt;</c>: legt die Dateien des Pakets nur ab (administrative Installation) — ohne
/// Registrierung als installiertes Programm, ohne Startmenü, ohne Neustart. Abbrechen beendet den Prozess.
/// </summary>
public sealed class MsiExecExtractor(TimeSpan? timeout = null) : IMsiExtractor
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromMinutes(10);

    public async Task ExtractAsync(string msiPath, string targetDir, CancellationToken ct)
    {
        Directory.CreateDirectory(targetDir);
        var exe = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
        // msiexec liest seine Befehlszeile selbst (Eigenschaft="Wert"), deshalb als Zeichenkette statt ArgumentList
        var info = new ProcessStartInfo(exe, $"/a \"{msiPath}\" /qn /norestart TARGETDIR=\"{targetDir.TrimEnd('\\')}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(info) ?? throw new ModelPackageException("Das Entpacken ließ sich nicht starten.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000); // erst danach aufräumen (S12)
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // schon beendet
            }

            ct.ThrowIfCancellationRequested();
            throw new ModelPackageException("Das Entpacken hat zu lange gedauert und wurde abgebrochen.");
        }

        if (process.ExitCode is not (0 or 3010))
        {
            throw new ModelPackageException($"Das Entpacken ist gescheitert (Windows Installer, Code {process.ExitCode}).");
        }
    }
}

/// <summary>
/// Hugin in Modelle &amp; Daten: geladen wird das geprüfte Installationspaket (eine Datei, Größe + SHA-256, Weiterleitungen von
/// SourceForge werden verfolgt; liefert der Server eine Webseite statt der Datei, scheitert das Laden mit Grund), danach entpackt
/// (<see cref="IMsiExtractor"/>) in <c>hugin\2026.0.0</c> und geprüft, ob alle nötigen Werkzeuge da sind. „Geladen“ heißt: Paket mit
/// passender Größe und alle Werkzeuge entpackt; fehlen Werkzeuge, ist der Eintrag „unvollständig“ und „Neu laden…“ entpackt erneut.
/// „Entfernen“ löscht Paket, Entpacktes und Vermerk. Mit <see cref="HuginPackage.OverrideVariable"/> nur anzeigen und prüfen.
/// </summary>
public sealed class HuginPackageSource : FileModelPackageSource, IHuginPackage
{
    private readonly IModelDownloader _downloader;
    private readonly IMsiExtractor _extractor;
    private readonly IMessenger _messenger;
    private readonly string? _override;

    /// <param name="definition">Nur Tests: andere Paket-Datei (Größe, Prüfsumme); null = <see cref="HuginPackage.Definition"/>.</param>
    public HuginPackageSource(IModelStorage storage, IModelDownloader downloader, IMsiExtractor extractor, ILogger<HuginPackageSource>? logger = null,
        IMessenger? messenger = null, string? overrideDirectory = null, ModelPackageDefinition? definition = null)
        : base(definition ?? HuginPackage.Definition, logger)
    {
        _downloader = downloader;
        _extractor = extractor;
        _messenger = messenger ?? WeakReferenceMessenger.Default;
        _override = string.IsNullOrWhiteSpace(overrideDirectory) ? null : Path.GetFullPath(overrideDirectory);
        Folder = _override ?? Path.Combine(storage.ModelsRoot, HuginPackage.FolderName);
    }

    /// <summary>Aus der Umgebung (<see cref="HuginPackage.OverrideVariable"/>).</summary>
    public static string? OverrideFromEnvironment() => Environment.GetEnvironmentVariable(HuginPackage.OverrideVariable) is { Length: > 0 } dir ? dir : null;

    public override string Folder { get; }

    public override bool IsOverridden => _override is not null;

    public override Uri? DownloadUri => HuginPackage.DownloadUri;

    /// <summary>Entpack-Ordner (<c>hugin\2026.0.0</c>).</summary>
    public string ExtractDirectory => Path.Combine(Folder, HuginPackage.ExtractFolder);

    private string BinCandidate => _override ?? Path.Combine(ExtractDirectory, HuginPackage.BinRelative);

    public string? ToolDirectory => MissingTools(BinCandidate).Count == 0 ? BinCandidate : null;

    public string? RuntimeDirectory
    {
        get
        {
            if (_override is not null)
            {
                // …\Hugin\bin → …\System64 (so liegt es nach dem Entpacken)
                var candidate = Path.GetFullPath(Path.Combine(_override, "..", "..", HuginPackage.RuntimeRelative));
                return Directory.Exists(candidate) ? candidate : null;
            }

            var runtime = Path.Combine(ExtractDirectory, HuginPackage.RuntimeRelative);
            return Directory.Exists(runtime) ? runtime : null;
        }
    }

    /// <summary>Fehlende Werkzeuge im <c>bin</c>-Ordner (Namen ohne Endung).</summary>
    public static IReadOnlyList<string> MissingTools(string binDir)
        => HuginPackage.RequiredTools.Where(t => !File.Exists(Path.Combine(binDir, t + ".exe"))).ToList();

    public override ModelPackageStatus ComputeStatus() => Compute(diskSize: true);

    public ModelPackageStatus ComputeReadiness() => Compute(diskSize: false);

    private ModelPackageStatus Compute(bool diskSize)
    {
        if (IsOverridden)
        {
            var missing = MissingTools(BinCandidate);
            return missing.Count == 0
                ? new ModelPackageStatus(ModelPackageState.Installed, "geladen", "Ordner über eine Umgebungsvariable vorgegeben (Entwicklung/Test).")
                : new ModelPackageStatus(ModelPackageState.Broken, "unvollständig", $"Es fehlt: {string.Join(", ", missing)}.");
        }

        var status = base.ComputeStatus();
        if (status.State == ModelPackageState.NotInstalled)
        {
            return status;
        }

        var lacking = MissingTools(BinCandidate);
        if (lacking.Count > 0)
        {
            return new ModelPackageStatus(ModelPackageState.Broken, "nicht entpackt", $"Es fehlen Werkzeuge: {string.Join(", ", lacking)} — „Neu laden…“ entpackt erneut.",
                status.InstalledVersion, DiskBytes: status.DiskBytes);
        }

        // bereit nur mit positivem Prüf-Vermerk (S3): scheiterte die Prüfung nach dem Entpacken (etwa eine gesperrte Datei), galt das Paket
        // bis 0.5.58 als „geladen, nicht geprüft“ — und Hugin als bereit
        if (status.State == ModelPackageState.Installed && ReadManifest() is not { Ok: true })
        {
            return new ModelPackageStatus(ModelPackageState.Broken, "nicht geprüft", "Das Paket wurde noch nicht erfolgreich geprüft — „Prüfen“ bzw. „Neu laden…“.",
                status.InstalledVersion, DiskBytes: status.DiskBytes);
        }

        return diskSize && status.State is ModelPackageState.Installed or ModelPackageState.UpdateAvailable
            ? status with { DiskBytes = (status.DiskBytes ?? 0) + FolderBytes(ExtractDirectory) }
            : status;
    }

    /// <summary>
    /// Vor „Laden…“: nur den Prüf-Vermerk weg — ein vorhandenes Paket prüft <see cref="DownloadAsync"/> selbst (SHA-256) und lädt nur neu, wenn es
    /// nicht stimmt (eine fehlgeschlagene Prüfung wegen fehlender Werkzeuge braucht keinen neuen Download).
    /// </summary>
    internal override void PrepareDownload() => TryDelete(ManifestPath);

    public override async Task DownloadAsync(IProgress<ModelPackageProgress>? progress, CancellationToken ct)
    {
        if (IsOverridden)
        {
            throw new ModelPackageException("Der Hugin-Ordner ist über eine Umgebungsvariable vorgegeben — Lumora lädt dorthin nichts.");
        }

        var file = Definition.FileList[0];
        var msi = PathOf(file);
        Directory.CreateDirectory(Folder);
        if (SafeLength(msi) == file.Size)
        {
            // vorhandenes Paket: vor dem Entpacken prüfen (sonst entpackte Lumora ein fremdes Paket); stimmt es nicht, neu laden
            progress?.Report(new ModelPackageProgress("Prüfsumme wird geprüft", file.Size, file.Size));
            if (!string.Equals(await ComputeSha256Async(msi, null, ct).ConfigureAwait(false), file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(msi);
                if (File.Exists(msi))
                {
                    // nicht löschbar (schreibgeschützt, in Benutzung): nie ein ungeprüftes Paket entpacken (S3)
                    throw new ModelPackageException($"{file.RelativePath} stimmt nicht mit der Prüfsumme überein und lässt sich nicht ersetzen — bitte die Datei im Modellordner löschen.");
                }
            }
        }

        if (SafeLength(msi) != file.Size)
        {
            var temp = msi + ".download";
            try
            {
                await _downloader.DownloadAsync(HuginPackage.DownloadUri, temp, file.Size,
                    new ActionProgress<long>(d => progress?.Report(new ModelPackageProgress("Wird heruntergeladen", d, file.Size))), ct).ConfigureAwait(false);
                if (SafeLength(temp) != file.Size)
                {
                    throw new ModelPackageException(LooksLikeWebPage(temp)
                        ? "Der Server hat eine Webseite statt des Installationspakets geliefert — bitte später erneut versuchen."
                        : $"{file.RelativePath} hat nicht die erwartete Größe — die Datei wurde verworfen.");
                }

                progress?.Report(new ModelPackageProgress("Prüfsumme wird geprüft", file.Size, file.Size));
                var hash = await ComputeSha256Async(temp, null, ct).ConfigureAwait(false);
                if (!string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ModelPackageException($"Die Prüfsumme von {file.RelativePath} stimmt nicht — die Datei wurde verworfen.");
                }

                File.Move(temp, msi, overwrite: true);
            }
            finally
            {
                TryDelete(temp);
            }
        }

        // keine Meldung hier: bereit ist Hugin erst mit dem Prüf-Vermerk (S3), den die Verwaltung nach der Prüfung schreibt — eine Meldung
        // dazwischen hieß „nicht geprüft“, und das Fenster „Zusammenfügen“ stellte auf die eigene Kette um (Review 0.5.59)
        await ExtractAsync(msi, progress, ct).ConfigureAwait(false);
    }

    /// <summary>In einen frischen Nebenordner entpacken, Werkzeuge prüfen, dann an den Platz des alten Ordners.</summary>
    private async Task ExtractAsync(string msi, IProgress<ModelPackageProgress>? progress, CancellationToken ct)
    {
        progress?.Report(new ModelPackageProgress("Wird entpackt", 0, 0));
        var staging = ExtractDirectory + ".extract";
        DeleteDirectory(staging);
        try
        {
            await _extractor.ExtractAsync(msi, staging, ct).ConfigureAwait(false);
            var missing = MissingTools(Path.Combine(staging, HuginPackage.BinRelative));
            if (missing.Count > 0)
            {
                throw new ModelPackageException($"Im entpackten Paket fehlen Werkzeuge: {string.Join(", ", missing)}.");
            }

            RemoveExtracted();
            Directory.Move(staging, ExtractDirectory);
        }
        catch
        {
            // Aufräumen darf den eigentlichen Grund (Abbruch, Zeitgrenze, Fehler) nicht verdecken (S12); ein Rest räumt der nächste Lauf
            TryDeleteDirectory(staging);
            throw;
        }
    }

    public override async Task<ModelVerifyResult> VerifyAsync(IProgress<ModelPackageProgress>? progress, CancellationToken ct)
    {
        var missing = MissingTools(BinCandidate);
        if (IsOverridden)
        {
            return missing.Count == 0
                ? ModelVerifyResult.Success($"Alle {HuginPackage.RequiredTools.Count} Werkzeuge sind da (Ordner über eine Umgebungsvariable).")
                : new ModelVerifyResult(false, $"Es fehlen Werkzeuge: {string.Join(", ", missing)}.", missing.ToList());
        }

        var result = await base.VerifyAsync(progress, ct).ConfigureAwait(false);
        if (!result.Ok || missing.Count == 0)
        {
            return result.Ok ? ModelVerifyResult.Success(result.Message + $" Alle {HuginPackage.RequiredTools.Count} Werkzeuge sind entpackt.") : result;
        }

        return new ModelVerifyResult(false, $"Das Paket stimmt, aber es fehlen Werkzeuge: {string.Join(", ", missing)}. „Neu laden…“ entpackt erneut.", missing.ToList());
    }

    public override async Task RemoveAsync(CancellationToken ct)
    {
        if (IsOverridden)
        {
            throw new ModelPackageException("Der Hugin-Ordner ist über eine Umgebungsvariable vorgegeben — Lumora entfernt dort nichts.");
        }

        TryDeleteDirectory(ExtractDirectory + ".extract"); // ein gesperrter Rest eines abgebrochenen Entpackens hält Entfernen nicht auf
        RemoveExtracted();

        await base.RemoveAsync(ct).ConfigureAwait(false);
    }

    protected override void OnChanged() => _messenger.Send(new ModelPackageChangedMessage(Definition.Id, ComputeStatus().State));

    protected override void OnManifestWritten() => OnChanged();

    /// <summary>Anfang der Datei sieht nach HTML aus (Seite statt Datei, z. B. eine Wartezeit-Seite des Spiegels).</summary>
    internal static bool LooksLikeWebPage(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var head = new byte[512];
            var n = stream.Read(head, 0, head.Length);
            var text = System.Text.Encoding.ASCII.GetString(head, 0, n).TrimStart().ToLowerInvariant();
            return text.StartsWith("<!doctype html", StringComparison.Ordinal) || text.StartsWith("<html", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static long FolderBytes(string dir)
    {
        try
        {
            return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static void DeleteDirectory(string dir)
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private void TryDeleteDirectory(string dir)
    {
        try
        {
            DeleteDirectory(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogDebug("Modelle: Nebenordner von Hugin nicht gelöscht ({Error})", ex.GetType().Name);
        }
    }

    /// <summary>
    /// Entpackten Ordner entfernen — erst beiseite benennen: läuft gerade ein Hugin-Werkzeug daraus, scheitert schon das Umbenennen und
    /// nichts ist gelöscht (S12; bis 0.5.58 blieb ein halb gelöschter Ordner zurück).
    /// </summary>
    private void RemoveExtracted()
    {
        if (!Directory.Exists(ExtractDirectory))
        {
            return;
        }

        // Reste früherer Läufe (eine gesperrte Datei) nur versuchen — eindeutiger Name, damit ein Rest nicht jedes weitere Entfernen sperrt
        var parent = Path.GetDirectoryName(ExtractDirectory)!;
        foreach (var old in Directory.EnumerateDirectories(parent, Path.GetFileName(ExtractDirectory) + ".remove*"))
        {
            TryDeleteDirectory(old);
        }

        var aside = ExtractDirectory + ".remove-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            Directory.Move(ExtractDirectory, aside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ModelPackageException("Hugin ist gerade in Benutzung (läuft ein Zusammenfügen?). Bitte später erneut versuchen.", ex);
        }

        TryDeleteDirectory(aside);
    }
}
