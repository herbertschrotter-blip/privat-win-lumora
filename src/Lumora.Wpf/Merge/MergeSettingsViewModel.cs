using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Lumora.Imaging.Merge;

namespace Lumora.Merge;

/// <summary>
/// Einstellungen › Zusammenfügen (ADR-0078 Punkt 17, Mockup 28 Ansicht 15) — Stufe 1: „Farbe kräftiger“, Vorauswahl der Kugel
/// (Horizontstreifen | 2 : 1), Ablage (neben dem ersten Einzelbild | Unterordner; Drohnen-Ordner eine Ebene höher), Namenszusatz,
/// JPEG-Qualität, Übernahme von Tags und Sternen/Favorit, Größe/Speichergrenze (Anzeige) und der Rechen-Prozess (OpenCV).
/// Serien erkennen kam mit Stufe 2; Stufe 3 Teil B: Vorauswahl für Quelle (Automatisch / JPEG / RAW), Format (JPEG / TIFF 16 bit) und Größe
/// (Voll / 16K / 8K) und der Zustand der Raw-Bilderweiterung. Stufe 3 Teil C: Vorauswahl des Werkzeugs (Lumora / Hugin, gilt auch für den
/// Stapel) und der Zustand von Hugin aus Modelle &amp; Daten. Änderungen werden sofort gespeichert (Settings-Tabelle des Katalogs,
/// <c>merge.*</c>) — alle Schlüssel, auch die vom Fenster gemerkten.
/// </summary>
public sealed partial class MergeSettingsViewModel : ObservableObject, IDisposable
{
    private readonly IMergeService _service;
    private readonly ILogger _logger;
    private bool _loading = true;

    /// <summary>Stand beim Laden: was das Fenster seitdem gemerkt hat (Quelle, Format, Größe, Farbe, Kugel), überschreibt die Seite nur, wenn sie es selbst änderte.</summary>
    private MergeSettings _loaded = MergeSettings.Default;
    private CancellationTokenSource? _saveCts;

    /// <summary>Ein Speichervorgang zur Zeit, in der Reihenfolge der Änderungen (der letzte Stand gewinnt).</summary>
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    public MergeSettingsViewModel(IMergeService service, ILogger<MergeSettingsViewModel>? logger = null, Lumora.SeriesUi.SeriesSettingsViewModel? series = null)
    {
        _service = service;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        Series = series;
    }

    /// <summary>Teil „Serien erkennen“ (ADR-0078 Stufe 2 Teil B, 0.5.53); null ohne Serien-Dienst (Tests).</summary>
    public Lumora.SeriesUi.SeriesSettingsViewModel? Series { get; }

    public bool HasSeries => Series is not null;

    [ObservableProperty] private bool _isLoaded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ColorBoostText))]
    private int _colorBoost = MergeLimits.ColorBoostDefault;

    public string ColorBoostText => MergeTexts.ColorBoost(ColorBoost);

    public int ColorBoostMax => MergeLimits.ColorBoostMax;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SphereFull))]
    private bool _sphereBand = true;

    public bool SphereFull
    {
        get => !SphereBand;
        set => SphereBand = !value;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NextToFirst), nameof(FileNameExample))]
    private bool _useSubfolder;

    public bool NextToFirst
    {
        get => !UseSubfolder;
        set => UseSubfolder = !value;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FileNameExample))]
    private string _subfolderName = MergeSettings.DefaultSubfolder;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FileNameExample))]
    private string _panoramaSuffix = MergeSettings.DefaultPanoramaSuffix;

    [ObservableProperty] private bool _droneFolderOneUp;

    [ObservableProperty] private int _jpegQuality = 92;

    [ObservableProperty] private bool _copyCommonTags = true;

    [ObservableProperty] private bool _copyRating = true;

    // ---- Stufe 3 Teil B: Vorauswahl Quelle, Format, Größe ----------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceAuto), nameof(SourceJpeg), nameof(SourceRaw))]
    private MergeSourceChoice _source = MergeSourceChoice.Auto;

    public bool SourceAuto
    {
        get => Source == MergeSourceChoice.Auto;
        set => SetIf(value, () => Source = MergeSourceChoice.Auto);
    }

    public bool SourceJpeg
    {
        get => Source == MergeSourceChoice.Jpeg;
        set => SetIf(value, () => Source = MergeSourceChoice.Jpeg);
    }

    public bool SourceRaw
    {
        get => Source == MergeSourceChoice.Raw;
        set => SetIf(value, () => Source = MergeSourceChoice.Raw);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormatJpeg), nameof(FormatTiff), nameof(FileNameExample))]
    private MergeOutputFormat _format = MergeOutputFormat.Jpeg;

    public bool FormatJpeg
    {
        get => Format == MergeOutputFormat.Jpeg;
        set => SetIf(value, () => Format = MergeOutputFormat.Jpeg);
    }

    public bool FormatTiff
    {
        get => Format == MergeOutputFormat.Tiff16;
        set => SetIf(value, () => Format = MergeOutputFormat.Tiff16);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeFull), nameof(SizeK16), nameof(SizeK8))]
    private MergeSize _size = MergeSize.Full;

    public bool SizeFull
    {
        get => Size == MergeSize.Full;
        set => SetIf(value, () => Size = MergeSize.Full);
    }

    public bool SizeK16
    {
        get => Size == MergeSize.K16;
        set => SetIf(value, () => Size = MergeSize.K16);
    }

    public bool SizeK8
    {
        get => Size == MergeSize.K8;
        set => SetIf(value, () => Size = MergeSize.K8);
    }

    public string SourceAutoHint => MergeTexts.SourceChoiceHint(MergeSourceChoice.Auto);

    public string SourceJpegHint => MergeTexts.SourceChoiceHint(MergeSourceChoice.Jpeg);

    public string SourceRawHint => MergeTexts.SourceChoiceHint(MergeSourceChoice.Raw);

    public string JpegHint => MergeTexts.FormatHint(MergeOutputFormat.Jpeg);

    public string TiffHint => MergeTexts.FormatHint(MergeOutputFormat.Tiff16);

    public string SizeFullHint => MergeTexts.SizeHint(MergeSize.Full);

    public string SizeK16Hint => MergeTexts.SizeHint(MergeSize.K16);

    public string SizeK8Hint => MergeTexts.SizeHint(MergeSize.K8);

    /// <summary>Raw-Bilderweiterung (Microsoft Store): „vorhanden“, „fehlt“ bzw. „wird geprüft…“.</summary>
    [ObservableProperty] private string _rawCodecState = "wird geprüft…";

    [ObservableProperty] private string _rawCodecDetail = "für andere Rohformate und DNG, die Lumora nicht selbst entwickelt";

    /// <summary>true = vorhanden, false = fehlt, null = unbekannt.</summary>
    [ObservableProperty] private bool? _rawCodecFound;

    // ---- Stufe 3 Teil C: Werkzeug und Hugin ------------------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolLumora), nameof(ToolHugin))]
    private MergeTool _tool = MergeTool.Lumora;

    public bool ToolLumora
    {
        get => Tool == MergeTool.Lumora;
        set => SetIf(value, () => Tool = MergeTool.Lumora);
    }

    public bool ToolHugin
    {
        get => Tool == MergeTool.Hugin;
        set => SetIf(value, () => Tool = MergeTool.Hugin);
    }

    /// <summary>Hugin: „bereit · Version 2026.0.0“, „nicht geladen“, „unvollständig“ …</summary>
    [ObservableProperty] private string _huginState = "wird geprüft…";

    [ObservableProperty] private string _huginDetail = "eigenes Programm (GPL), über Modelle & Daten";

    /// <summary>true = bereit, false = nicht bereit, null = unbekannt.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChooseHugin))]
    private bool? _huginReady;

    /// <summary>„Hugin“ als Vorauswahl wählbar (bereit oder schon gewählt — dann rechnet bis zum Laden die eigene Kette).</summary>
    public bool CanChooseHugin => HuginReady == true || Tool == MergeTool.Hugin;

    /// <summary>„Modelle &amp; Daten“ öffnen (gesetzt von der Seite: Reiter wechseln).</summary>
    public Action? OpenModelPackages { get; set; }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void ShowModelPackages() => OpenModelPackages?.Invoke();

    private async Task CheckHuginAsync()
    {
        try
        {
            var h = await _service.GetHuginStatusAsync().ConfigureAwait(true);
            ApplyHugin(h);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            HuginReady = null;
            HuginState = "unbekannt";
            HuginDetail = ex.Message;
        }
    }

    internal void ApplyHugin(Lumora.Imaging.Merge.Panorama.Hugin.HuginStatus h)
    {
        HuginReady = h.IsReady;
        HuginState = h.State switch
        {
            Lumora.Imaging.Merge.Panorama.Hugin.HuginState.Ready => "bereit · Version " + (h.Version ?? "?"),
            Lumora.Imaging.Merge.Panorama.Hugin.HuginState.NotInstalled => "nicht geladen",
            Lumora.Imaging.Merge.Panorama.Hugin.HuginState.Broken => "unvollständig",
            Lumora.Imaging.Merge.Panorama.Hugin.HuginState.BlockedHidden => "gesperrt",
            _ => "nicht nutzbar",
        };
        HuginDetail = h.IsReady
            ? "eigenes Programm (GPL), von Lumora nur aufgerufen" + (h.IsOverridden ? " · Ordner über eine Umgebungsvariable vorgegeben" : string.Empty)
            : h.Reason ?? MergeTexts.HuginNotInstalled;
    }

    private static void SetIf(bool value, Action set)
    {
        if (value)
        {
            set();
        }
    }

    /// <summary>Beispiel „IMG_0001_panorama.jpg“ bzw. mit Unterordner.</summary>
    public string FileNameExample => (UseSubfolder ? MergeNaming.CleanFolderName(SubfolderName) + "\\" : string.Empty) + "IMG_0001" + MergeNaming.CleanSuffix(PanoramaSuffix)
                                     + (Format == MergeOutputFormat.Tiff16 ? ".tif" : ".jpg"); // Endung nach der Vorauswahl (W16)

    /// <summary>Freier Arbeitsspeicher und Budget (Anzeige „Größe und Speichergrenze“).</summary>
    [ObservableProperty] private string _memoryText = string.Empty;

    /// <summary>Zustand des Rechen-Prozesses (OpenCV).</summary>
    [ObservableProperty] private string _toolState = "wird geprüft…";

    [ObservableProperty] private string _toolDetail = "OpenCV im eigenen Rechen-Prozess";

    [ObservableProperty] private bool _toolReady;

    public async Task RefreshAsync()
    {
        _loading = true;
        try
        {
            var s = await _service.LoadSettingsAsync().ConfigureAwait(true);
            _loaded = s;
            ColorBoost = s.ColorBoost;
            SphereBand = s.SphereForm == MergeSphereForm.Band;
            UseSubfolder = s.Location == MergeSaveLocation.Subfolder;
            SubfolderName = s.SubfolderName;
            PanoramaSuffix = s.PanoramaSuffix;
            DroneFolderOneUp = s.DroneFolderOneUp;
            JpegQuality = s.JpegQuality;
            CopyCommonTags = s.CopyCommonTags;
            CopyRating = s.CopyRating;
            Source = s.Source;
            Format = s.Format;
            Size = s.Size;
            Tool = s.Tool;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Einstellungen › Zusammenfügen nicht lesbar");
        }
        finally
        {
            _loading = false;
        }

        var (_, available) = MergeMemoryBudget.Query();
        var budget = MergeMemoryBudget.Budget();
        MemoryText = available > 0
            ? $"Frei {MergeTexts.Bytes(available)} · Lumora rechnet bis {MergeTexts.Bytes(Math.Max(0, budget))} (frei − 1,5 GB); darüber die größte passende Stufe. Keine Kante über 65 500 px (JPEG)."
            : "Volle Auflösung; reicht der Arbeitsspeicher nicht, die größte passende Stufe. Keine Kante über 65 500 px (JPEG).";
        IsLoaded = true;
        _ = CheckToolAsync();
        _ = CheckHuginAsync();
        if (Series is not null)
        {
            await Series.RefreshAsync().ConfigureAwait(true); // Serien erkennen (Teil B 0.5.53)
        }
    }

    /// <summary>Nur Hugin und Rechen-Prozess (samt Raw-Bilderweiterung) neu prüfen — ohne die Einstellungen neu zu laden (W5).</summary>
    public Task RefreshPackagesAsync() => Task.WhenAll(CheckToolAsync(), CheckHuginAsync());

    private async Task CheckToolAsync()
    {
        try
        {
            var a = await _service.GetAvailabilityAsync().ConfigureAwait(true);
            ToolReady = a.Available;
            ToolState = a.Available ? "geladen" : "fehlt";
            ToolDetail = a.Available ? $"OpenCV {a.OpenCvVersion ?? "?"} im eigenen Rechen-Prozess (stürzt er ab, läuft Lumora weiter)" : a.Reason ?? "nicht verfügbar";
            ApplyRawCodec(a);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ToolState = "fehlt";
            ToolDetail = ex.Message;
            RawCodecState = "unbekannt";
        }
    }

    /// <summary>Zustand der Raw-Bilderweiterung aus der Prüfung des Rechen-Prozesses (Stufe 3).</summary>
    internal void ApplyRawCodec(MergeAvailability a)
    {
        RawCodecFound = a.Available ? a.RawCodec : null;
        (RawCodecState, RawCodecDetail) = RawCodecFound switch
        {
            true => ("vorhanden", "Version " + (string.IsNullOrWhiteSpace(a.RawCodecVersion) ? "unbekannt" : a.RawCodecVersion)
                                  + " · liest andere Rohformate und DNG, die Lumora nicht selbst entwickelt (8 bit)"),
            false => ("fehlt", "„Raw-Bilderweiterung“ aus dem Microsoft Store — ohne sie nimmt Lumora bei anderen Rohformaten die JPEG-Fassung; DNG der Drohne entwickelt Lumora selbst (16 bit)"),
            _ => ("unbekannt", a.Available ? "der Rechen-Prozess meldet sie nicht" : "Rechen-Prozess nicht verfügbar"),
        };
    }

    partial void OnColorBoostChanged(int value) => ScheduleSave(250);

    partial void OnSphereBandChanged(bool value) => ScheduleSave(0);

    partial void OnUseSubfolderChanged(bool value) => ScheduleSave(0);

    partial void OnSubfolderNameChanged(string value) => ScheduleSave(400);

    partial void OnPanoramaSuffixChanged(string value) => ScheduleSave(400);

    partial void OnDroneFolderOneUpChanged(bool value) => ScheduleSave(0);

    partial void OnJpegQualityChanged(int value) => ScheduleSave(300);

    partial void OnCopyCommonTagsChanged(bool value) => ScheduleSave(0);

    partial void OnCopyRatingChanged(bool value) => ScheduleSave(0);

    partial void OnSourceChanged(MergeSourceChoice value) => ScheduleSave(0);

    partial void OnFormatChanged(MergeOutputFormat value) => ScheduleSave(0);

    partial void OnSizeChanged(MergeSize value) => ScheduleSave(0);

    partial void OnToolChanged(MergeTool value)
    {
        OnPropertyChanged(nameof(CanChooseHugin));
        ScheduleSave(0);
    }

    private void ScheduleSave(int delayMs)
    {
        if (_loading)
        {
            return;
        }

        _saveCts?.Cancel();
        var cts = _saveCts = new CancellationTokenSource();
        _ = SaveLaterAsync(delayMs, cts.Token);
    }

    private async Task SaveLaterAsync(int delayMs, CancellationToken ct)
    {
        try
        {
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(true);
            }

            await SaveNowAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task SaveNowAsync()
    {
        await _saveGate.WaitAsync().ConfigureAwait(true);
        try
        {
            // was das Fenster inzwischen gemerkt hat (nur diese Schlüssel), bleibt, solange die Seite es nicht selbst geändert hat
            var stored = await _service.LoadSettingsAsync().ConfigureAwait(true);
            var sphere = SphereBand ? MergeSphereForm.Band : MergeSphereForm.Full;
            var boost = Math.Clamp(ColorBoost, MergeLimits.ColorBoostOff, MergeLimits.ColorBoostMax);
            var saved = new MergeSettings(
                sphere == _loaded.SphereForm ? stored.SphereForm : sphere,
                UseSubfolder ? MergeSaveLocation.Subfolder : MergeSaveLocation.NextToFirst,
                SubfolderName,
                PanoramaSuffix,
                Math.Clamp(JpegQuality, 50, 100),
                CopyCommonTags,
                CopyRating,
                DroneFolderOneUp,
                boost == _loaded.ColorBoost ? stored.ColorBoost : boost,
                Source == _loaded.Source ? stored.Source : Source,
                Format == _loaded.Format ? stored.Format : Format,
                Size == _loaded.Size ? stored.Size : Size,
                Tool == _loaded.Tool ? stored.Tool : Tool);
            await _service.SaveSettingsAsync(saved).ConfigureAwait(true);
            // Vergleichsstand = was die Seite zeigt (eine spätere Änderung auf der Seite ist eine Änderung gegenüber diesem Stand)
            _loaded = saved with { SphereForm = sphere, ColorBoost = boost, Source = Source, Format = Format, Size = Size, Tool = Tool };
        }
        finally
        {
            _saveGate.Release();
        }
    }

    public void Dispose()
    {
        _saveCts?.Cancel();
        _saveCts?.Dispose();
    }

    internal static string Percent(int value) => value.ToString(CultureInfo.InvariantCulture) + " %";
}
