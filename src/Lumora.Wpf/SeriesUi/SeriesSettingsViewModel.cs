using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Lumora.Domain.Enums;
using Lumora.Imaging.Series;
using Lumora.Services.Library;
using Lumora.Services.Messaging;

namespace Lumora.SeriesUi;

/// <summary>Eine Art in Einstellungen › Zusammenfügen › Serien erkennen.</summary>
public sealed partial class SeriesSettingsKind(SeriesSettingsViewModel owner, SeriesKind kind) : ObservableObject
{
    public SeriesKind Kind { get; } = kind;

    public string Name => SeriesTexts.Kind(Kind);

    public Wpf.Ui.Controls.SymbolRegular Symbol => SeriesTexts.Symbol(Kind);

    public SeriesFrameKind Frame => SeriesFrame.For(Kind);

    [ObservableProperty] private bool _isChecked = true;

    partial void OnIsCheckedChanged(bool value) => owner.OnKindChanged();
}

/// <summary>
/// Einstellungen › Zusammenfügen › Serien (ADR-0078 Punkt 17 Teil Serien, Mockup 28 Ansicht 15, Teil B 0.5.53): an/aus, Arten,
/// Zeitlücke Serienbild und Panorama, mindestens n Fotos, Verworfene zeigen, Quellen einklappen, Stapel nebenbei ab n Serien, Stand
/// der Erkennung und „Serien neu erkennen“ (der Benutzerzustand bleibt). Änderungen werden nach kurzer Pause gespeichert
/// (<c>series.*</c> im Katalog, also je Sitzung — die versteckte Bibliothek hat ihre eigenen); eine Änderung der Regeln erkennt neu.
/// </summary>
public sealed partial class SeriesSettingsViewModel : ObservableObject, IDisposable
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    private readonly ISeriesService _service;
    private readonly ILibraryScope? _scope;
    private readonly IMessenger _messenger;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private CancellationTokenSource? _saveCts;
    private bool _loading = true;

    public SeriesSettingsViewModel(ISeriesService service, ILibraryScope? scope = null, IMessenger? messenger = null, ILogger<SeriesSettingsViewModel>? logger = null)
    {
        _service = service;
        _scope = scope;
        _messenger = messenger ?? WeakReferenceMessenger.Default;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        Kinds = new ObservableCollection<SeriesSettingsKind>(SeriesTexts.Kinds.Select(k => new SeriesSettingsKind(this, k)));
    }

    public ObservableCollection<SeriesSettingsKind> Kinds { get; }

    [ObservableProperty] private bool _isLoaded;

    [ObservableProperty] private bool _enabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BurstGapText))]
    private double _burstGapSeconds = SeriesSettings.Default.BurstGapSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PanoramaGapText))]
    private double _panoramaGapSeconds = SeriesSettings.Default.PanoramaGapSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MinPhotosText))]
    private int _minPhotos = SeriesSettings.Default.MinPhotos;

    [ObservableProperty] private bool _showDismissed;

    [ObservableProperty] private bool _collapseSources = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StackText))]
    private int _stackBackgroundFrom = SeriesSettings.Default.StackBackgroundFrom;

    public string BurstGapText => string.Create(De, $"{BurstGapSeconds:0.#} s");

    public string PanoramaGapText => string.Create(De, $"{PanoramaGapSeconds:0} s");

    public string MinPhotosText => SeriesTexts.Photos(MinPhotos);

    public string StackText => StackBackgroundFrom == 1 ? "immer nebenbei" : string.Create(De, $"ab {StackBackgroundFrom:N0} Serien");

    /// <summary>„aktuell · 97 Panoramen, 7 Belichtungsreihen … · 3 Ordner nur in OneDrive“.</summary>
    [ObservableProperty] private string _stateText = "wird gelesen…";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RedetectCommand))]
    private bool _isRedetecting;

    public async Task RefreshAsync()
    {
        _loading = true;
        try
        {
            var s = await _service.LoadSettingsAsync().ConfigureAwait(true);
            Apply(s);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Einstellungen › Serien nicht lesbar");
        }
        finally
        {
            _loading = false;
        }

        IsLoaded = true;
        await RefreshStateAsync().ConfigureAwait(true);
    }

    internal void Apply(SeriesSettings s)
    {
        var loading = _loading;
        _loading = true;
        try
        {
            Enabled = s.Enabled;
            foreach (var kind in Kinds)
            {
                kind.IsChecked = s.Detects(kind.Kind);
            }

            BurstGapSeconds = s.BurstGapSeconds;
            PanoramaGapSeconds = s.PanoramaGapSeconds;
            MinPhotos = s.MinPhotos;
            ShowDismissed = s.ShowDismissed;
            CollapseSources = s.CollapseSources;
            StackBackgroundFrom = s.StackBackgroundFrom;
        }
        finally
        {
            _loading = loading;
        }
    }

    /// <summary>Gewählte Werte als Einstellung (alle Arten = null, keine = leere Menge).</summary>
    public SeriesSettings ToSettings()
    {
        var kinds = Kinds.Where(k => k.IsChecked).Select(k => k.Kind).ToHashSet();
        return new SeriesSettings(
            Enabled,
            kinds.Count == Kinds.Count ? null : kinds,
            Math.Clamp(BurstGapSeconds, 0.5, 10),
            Math.Clamp(PanoramaGapSeconds, SeriesLimits.TightMinGapSeconds, 120),
            Math.Clamp(MinPhotos, 2, 50),
            ShowDismissed,
            CollapseSources,
            Math.Clamp(StackBackgroundFrom, 1, 1000));
    }

    private async Task RefreshStateAsync()
    {
        try
        {
            var library = _scope is null ? 0 : (await _scope.GetCurrentAsync().ConfigureAwait(true)).LibraryId;
            if (library <= 0)
            {
                StateText = "noch keine Bibliothek";
                return;
            }

            var overview = await _service.GetOverviewAsync(new SeriesScope(library)).ConfigureAwait(true);
            var kinds = SeriesTexts.Kinds.Where(k => overview.ByKind.GetValueOrDefault(k) > 0)
                .Select(k => string.Create(De, $"{overview.ByKind[k]:N0} {(overview.ByKind[k] == 1 ? SeriesTexts.Kind(k) : SeriesTexts.KindPlural(k))}"))
                .ToList();
            var parts = new List<string> { SeriesTexts.Detection(SeriesIndexStatusText.From(overview.Detection)) };
            parts.Add(kinds.Count == 0 ? "noch keine Serien erkannt" : string.Join(", ", kinds));
            if (overview.Merged > 0)
            {
                parts.Add(string.Create(De, $"{overview.Merged:N0} zusammengefügt"));
            }

            if (overview.FoldersNotLocal > 0)
            {
                parts.Add(string.Create(De, $"{overview.FoldersNotLocal:N0} Ordner nur in OneDrive bzw. nicht erreichbar"));
            }

            StateText = string.Join(" · ", parts);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Einstellungen › Serien: Stand nicht lesbar");
            StateText = "Stand nicht lesbar";
        }
    }

    /// <summary>„Serien neu erkennen“ — Benutzerzustand (verworfen, angepasst) bleibt über den Abgleich.</summary>
    [RelayCommand(CanExecute = nameof(CanRedetect))]
    private async Task RedetectAsync()
    {
        IsRedetecting = true;
        try
        {
            await _service.RedetectAsync().ConfigureAwait(true);
            StateText = "wird neu erkannt — im Hintergrund, die Aktivitäts-Anzeige zeigt den Stand";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Serien neu erkennen fehlgeschlagen");
            StateText = $"Nicht gestartet: {ex.Message}";
        }
        finally
        {
            IsRedetecting = false;
        }
    }

    private bool CanRedetect() => !IsRedetecting;

    internal void OnKindChanged() => ScheduleSave(0);

    partial void OnEnabledChanged(bool value) => ScheduleSave(0);

    partial void OnBurstGapSecondsChanged(double value) => ScheduleSave(400);

    partial void OnPanoramaGapSecondsChanged(double value) => ScheduleSave(400);

    partial void OnMinPhotosChanged(int value) => ScheduleSave(400);

    partial void OnShowDismissedChanged(bool value) => ScheduleSave(0);

    partial void OnCollapseSourcesChanged(bool value) => ScheduleSave(0);

    partial void OnStackBackgroundFromChanged(int value) => ScheduleSave(400);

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
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Einstellungen › Serien nicht gespeichert");
        }
    }

    /// <summary>Speichert sofort (ein Speichervorgang zur Zeit, der letzte Stand gewinnt) und meldet es der Galerie.</summary>
    public async Task SaveNowAsync()
    {
        await _saveGate.WaitAsync().ConfigureAwait(true);
        try
        {
            await _service.SaveSettingsAsync(ToSettings()).ConfigureAwait(true);
        }
        finally
        {
            _saveGate.Release();
        }

        _messenger.Send(new SeriesSettingsChangedMessage());
    }

    public void Dispose()
    {
        _saveCts?.Cancel();
        _saveCts?.Dispose();
    }
}
