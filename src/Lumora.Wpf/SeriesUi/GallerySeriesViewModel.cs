using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Lumora.Domain.Enums;
using Lumora.Gallery.Data;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Series;
using Lumora.Services.Messaging;

namespace Lumora.SeriesUi;

/// <summary>Was die Serien-Oberfläche von der Galerie braucht (Bereich, Auswahl, Neuladen, Meldungen).</summary>
public interface ISeriesGalleryHost
{
    int LibraryId { get; }

    int? FolderId { get; }

    bool IncludeSubfolders { get; }

    /// <summary>Gewählte Dateien in Seitenreihenfolge.</summary>
    IReadOnlyList<int> SelectedFileIds { get; }

    /// <summary>Album, aus dem gestartet wird („auch ins Album …“).</summary>
    (int? Id, string? Name) Album { get; }

    /// <summary>Filter geändert: erste Seite neu laden.</summary>
    Task ReloadAsync();

    void SelectAll();

    void ShowStatus(string text);
}

/// <summary>
/// Serien in der Galerie (ADR-0078 Punkt 9, Abnahme Nr. 13/14/20, Teil B 0.5.53): Chip „Serien · 12 neu“ mit Flyout (Arten mit Zahl
/// und Legende, Zustand, „Eine Kachel je Serie“, Stand der Erkennung, Stapel „Alle n sichtbaren zusammenfügen…“), geöffnete Serie
/// mit Serien-Leiste (Gründe, Ein-Klick, Alle auswählen, Serie anpassen, Keine Serie / wieder als Serie) und die Einstellungen, die
/// die Galerie braucht (Quellen einklappen, Verworfene zeigen). Arbeitet nur über <see cref="ISeriesService"/>; Fenster und Stapel
/// über Rückrufe — ohne Dienste (Tests) wirkungslos.
/// </summary>
public sealed partial class GallerySeriesViewModel : ObservableObject
{
    private static readonly System.Globalization.CultureInfo De = System.Globalization.CultureInfo.GetCultureInfo("de-DE");

    private readonly ISeriesService _series;
    private readonly ISeriesProbePreviewService? _probe;
    private readonly ISeriesGalleryHost _host;
    private readonly Func<MergeRequest, Task>? _startMerge;
    private readonly Func<IReadOnlyList<int>, Task>? _startBatch;
    private readonly ILogger _logger;
    private bool _suppress;

    /// <summary>Filter vor dem Öffnen einer Serie (× an „Serie: …“ führt dorthin zurück).</summary>
    private GallerySeriesFilter? _filterBeforeOpen;

    private CancellationTokenSource? _refreshCts;

    public GallerySeriesViewModel(
        ISeriesService series,
        ISeriesGalleryHost host,
        Func<MergeRequest, Task>? startMerge = null,
        Func<IReadOnlyList<int>, Task>? startBatch = null,
        ILogger? logger = null,
        ISeriesProbePreviewService? probe = null)
    {
        _series = series;
        _probe = probe;
        _host = host;
        if (probe is not null)
        {
            probe.Changed += OnProbeChanged; // rechnet / bereit / geht nicht — von beliebigen Threads
        }

        _startMerge = startMerge;
        _startBatch = startBatch;
        _logger = logger ?? NullLogger.Instance;
        KindEntries = new ObservableCollection<SeriesKindEntry>(SeriesTexts.Kinds.Select(k => new SeriesKindEntry(k)));
        foreach (var entry in KindEntries)
        {
            entry.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SeriesKindEntry.IsChecked) && !_suppress)
                {
                    _ = ActivateAsync();
                }
            };
        }

        StateOptions = new ObservableCollection<SeriesStateOption>(
            new[] { SeriesStateFilter.New, SeriesStateFilter.Open, SeriesStateFilter.All, SeriesStateFilter.Merged, SeriesStateFilter.Dismissed }
                .Select(s => new SeriesStateOption(s) { Label = Capitalize(SeriesTexts.State(s)), IsSelected = s == SeriesStateFilter.Open }));
    }

    // ---- Einstellungen, die die Galerie braucht ------------------------------------------------------------------------

    /// <summary>„Quellen zusammengefügter Serien einklappen“ (Standard an, Abnahme Nr. 13).</summary>
    [ObservableProperty] private bool _collapseSources = true;

    /// <summary>„Verworfene Serien zeigen“: verworfene tragen einen grau gepunkteten Rahmen.</summary>
    [ObservableProperty] private bool _showDismissed;

    public async Task LoadSettingsAsync(CancellationToken ct = default)
    {
        try
        {
            var settings = await _series.LoadSettingsAsync(ct).ConfigureAwait(true);
            CollapseSources = settings.CollapseSources;
            ShowDismissed = settings.ShowDismissed;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Serien: Einstellungen nicht lesbar");
        }
    }

    // ---- Chip und Filter ----------------------------------------------------------------------------------------------

    /// <summary>Neue, noch nicht zusammengefügte, angebotene Serien der Bibliothek.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChipText), nameof(HasNew))]
    private int _newCount;

    public string ChipText => SeriesTexts.Chip(NewCount);

    public bool HasNew => NewCount > 0;

    /// <summary>Filter „Serien“ wirkt (Arten/Zustand) — nicht die geöffnete Serie.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChipActive), nameof(IsInactive), nameof(FilterCondition))]
    private bool _isFilterActive;

    /// <summary>Weder Filter noch geöffnete Serie (Flyout: „Serien zeigen“).</summary>
    public bool IsInactive => !IsChipActive;

    /// <summary>„Eine Kachel je Serie“ (Standard an).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilterCondition))]
    private bool _oneTilePerSeries = true;

    public ObservableCollection<SeriesKindEntry> KindEntries { get; }

    public ObservableCollection<SeriesStateOption> StateOptions { get; }

    /// <summary>Panoramen je Aufnahmeart (Unterzeilen im Flyout).</summary>
    public ObservableCollection<SeriesProjectionEntry> ProjectionEntries { get; } = new();

    public SeriesStateFilter State => StateOptions.FirstOrDefault(o => o.IsSelected)?.State ?? SeriesStateFilter.Open;

    public bool IsChipActive => IsFilterActive || IsSeriesOpen;

    /// <summary>„Serien: Panoramen, offen“ (Zeile „Es gilt“), null ohne Filter.</summary>
    public string? FilterCondition => IsSeriesOpen && OpenSeries is { } open ? SeriesTexts.OpenCondition(open)
        : IsFilterActive ? SeriesTexts.FilterCondition(CheckedKinds, State) + (OneTilePerSeries ? " · " + SeriesTexts.OneTileCondition : string.Empty)
        : null;

    private IReadOnlyList<SeriesKind> CheckedKinds => KindEntries.Where(k => k.IsChecked).Select(k => k.Kind).ToList();

    /// <summary>Filter der Galerie-Abfrage (null = keiner).</summary>
    public GallerySeriesFilter? Filter
    {
        get
        {
            if (OpenSeries is { } open && IsSeriesOpen)
            {
                return new GallerySeriesFilter(SeriesId: open.Id, IncludeExcluded: IsAdjusting);
            }

            if (!IsFilterActive)
            {
                return null;
            }

            var kinds = CheckedKinds;
            return new GallerySeriesFilter(kinds.Count == KindEntries.Count ? null : kinds, State, OneTilePerSeries);
        }
    }

    /// <summary>„Eine Kachel je Serie“ wirkt gerade (Titelkacheln mit Marke und Ein-Klick).</summary>
    public bool ShowsSeriesTiles => IsFilterActive && OneTilePerSeries && !IsSeriesOpen;

    [RelayCommand]
    private void SelectState(SeriesStateOption? option)
    {
        if (option is null)
        {
            return;
        }

        foreach (var o in StateOptions)
        {
            o.IsSelected = ReferenceEquals(o, option);
        }

        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(FilterCondition));
        _ = ActivateAsync();
    }

    partial void OnOneTilePerSeriesChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowsSeriesTiles));
        if (!_suppress && IsFilterActive)
        {
            _ = ReloadAsync();
        }
    }

    /// <summary>Flyout „Serien zeigen“ bzw. jede Änderung darin: Filter an, Seite 1.</summary>
    [RelayCommand]
    private Task ActivateAsync()
    {
        IsFilterActive = true;
        CloseSeriesCore();
        OnPropertyChanged(nameof(ShowsSeriesTiles));
        return ReloadAsync();
    }

    /// <summary>× an „Serien: …“ bzw. „Filter aufheben“ im Flyout.</summary>
    [RelayCommand]
    private Task ClearFilterAsync()
    {
        Reset();
        return ReloadAsync();
    }

    /// <summary>„Filter zurücksetzen“ der Galerie (ohne Neuladen; der Aufrufer lädt).</summary>
    public void Reset()
    {
        IsFilterActive = false;
        _filterBeforeOpen = null;
        CloseSeriesCore();
        OnPropertyChanged(nameof(ShowsSeriesTiles));
    }

    private async Task ReloadAsync()
    {
        OnPropertyChanged(nameof(Filter));
        OnPropertyChanged(nameof(FilterCondition));
        try
        {
            await _host.ReloadAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Serien: Galerie nicht neu geladen");
        }

        await RefreshVisibleAsync().ConfigureAwait(true);
    }

    // ---- Flyout: Zahlen, Stand, Stapel --------------------------------------------------------------------------------

    [ObservableProperty] private string _detectionText = "Erkennung aktuell";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotLocal))]
    private string _notLocalText = string.Empty;

    public bool HasNotLocal => NotLocalText.Length > 0;

    /// <summary>Sichtbare Serien, die sich mit dem Stapel zusammenfügen lassen (Zahl folgt dem Filter).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BatchText))]
    [NotifyCanExecuteChangedFor(nameof(StartVisibleBatchCommand))]
    private int _visibleCount;

    public string BatchText => SeriesTexts.BatchAll(VisibleCount);

    private IReadOnlyList<int> _visibleIds = [];

    private SeriesScope Scope => new(_host.LibraryId, _host.FolderId, _host.IncludeSubfolders);

    /// <summary>Beim Öffnen des Flyouts und nach Änderungen: Zahlen je Art und Zustand, Stand der Erkennung, Chip.</summary>
    public async Task RefreshAsync()
    {
        if (_host.LibraryId <= 0)
        {
            return;
        }

        _refreshCts?.Cancel();
        var cts = _refreshCts = new CancellationTokenSource();
        try
        {
            var overview = await _series.GetOverviewAsync(Scope, cts.Token).ConfigureAwait(true);
            var fresh = await _series.CountNewAsync(_host.LibraryId, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            ApplyOverview(overview);
            NewCount = fresh;
            await RefreshVisibleAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Serien: Übersicht nicht lesbar");
        }
    }

    /// <summary>Nur der Zähler am Chip (nach Nachrichten, gebündelt vom Aufrufer).</summary>
    public async Task RefreshChipAsync()
    {
        if (_host.LibraryId <= 0)
        {
            NewCount = 0;
            return;
        }

        try
        {
            NewCount = await _series.CountNewAsync(_host.LibraryId).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Serien: Zähler nicht lesbar");
        }
    }

    internal void ApplyOverview(SeriesOverview overview)
    {
        foreach (var entry in KindEntries)
        {
            entry.Count = overview.ByKind.GetValueOrDefault(entry.Kind);
        }

        ProjectionEntries.Clear();
        foreach (var projection in new[] { PanoramaProjection.Spherical360, PanoramaProjection.Cylindrical, PanoramaProjection.Perspective, PanoramaProjection.Vertical, PanoramaProjection.ShiftOnly, PanoramaProjection.Auto })
        {
            if (overview.PanoramaByProjection.GetValueOrDefault(projection) is > 0 and var n)
            {
                ProjectionEntries.Add(new SeriesProjectionEntry(projection == PanoramaProjection.Auto ? "Aufnahmeart unsicher" : MergeTexts.Projection(projection), n));
            }
        }

        foreach (var option in StateOptions)
        {
            var name = Capitalize(SeriesTexts.State(option.State));
            option.Label = option.State switch
            {
                SeriesStateFilter.New => string.Create(De, $"{name} · {overview.New:N0}"),
                SeriesStateFilter.Open => string.Create(De, $"{name} · {overview.Open:N0}"),
                SeriesStateFilter.Merged => string.Create(De, $"{name} · {overview.Merged:N0}"),
                SeriesStateFilter.Dismissed => string.Create(De, $"Verworfene · {overview.Dismissed:N0}"),
                _ => name,
            };
        }

        DetectionText = SeriesTexts.Detection(SeriesIndexStatusText.From(overview.Detection));
        NotLocalText = SeriesTexts.NotLocal(overview.FoldersNotLocal);
    }

    /// <summary>Fortschritt der Erkennung (Nachricht, schon auf dem UI-Thread).</summary>
    public void ApplyStatus(SeriesIndexStatus status) => DetectionText = SeriesTexts.Detection(SeriesIndexStatusText.From(status));

    private async Task RefreshVisibleAsync()
    {
        if (!IsFilterActive || IsSeriesOpen || _host.LibraryId <= 0)
        {
            _visibleIds = [];
            VisibleCount = 0;
            return;
        }

        try
        {
            var kinds = CheckedKinds.ToHashSet();
            if (kinds.Count == 0)
            {
                _visibleIds = []; // keine Art gewählt → nichts sichtbar (ListAsync nähme leer als „alle“)
                VisibleCount = 0;
                return;
            }

            var list = await _series.ListAsync(new SeriesQuery(Scope, kinds.Count == KindEntries.Count ? null : kinds, State)).ConfigureAwait(true);
            _visibleIds = list.Where(s => s.CanQuickMerge && !s.IsMerged).Select(s => s.Id).ToList();
            VisibleCount = _visibleIds.Count;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Serien: sichtbare Serien nicht lesbar");
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartVisibleBatch))]
    private Task StartVisibleBatchAsync() => StartBatchAsync(_visibleIds);

    private bool CanStartVisibleBatch() => VisibleCount > 0 && _startBatch is not null;

    /// <summary>Stapel für diese Serien (Aktionsleiste bei gewählten Serien-Kacheln bzw. Flyout).</summary>
    public async Task StartBatchAsync(IReadOnlyList<int> seriesIds)
    {
        if (_startBatch is null || seriesIds.Count == 0)
        {
            return;
        }

        try
        {
            await _startBatch(seriesIds).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Serien: Stapel nicht gestartet");
            _host.ShowStatus($"Stapel nicht gestartet: {ex.Message}");
        }
    }

    // ---- Geöffnete Serie (Serien-Leiste) ------------------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(TimeText), nameof(FactsText), nameof(OneClickText), nameof(CanQuickMerge), nameof(IsDismissed), nameof(IsMerged),
        nameof(OnlineOnlyHint), nameof(HasOnlineOnly), nameof(Symbol), nameof(Frame), nameof(MergedText), nameof(FilterCondition), nameof(Filter))]
    private SeriesSummary? _openSeries;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChipActive), nameof(IsInactive), nameof(FilterCondition), nameof(Filter), nameof(ShowsSeriesTiles))]
    private bool _isSeriesOpen;

    /// <summary>„Serie anpassen“: herausgenommene Fotos mit zeigen, Auswahl herausnehmen bzw. wieder aufnehmen.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Filter))]
    private bool _isAdjusting;

    public ObservableCollection<string> Reasons { get; } = new();

    public ObservableCollection<SeriesMethodChoice> MethodChoices { get; } = new();

    public string Title => OpenSeries is { } s ? SeriesTexts.Title(s) : string.Empty;

    public string TimeText => OpenSeries is { } s ? SeriesTexts.TimeSpanText(s) : string.Empty;

    public string FactsText => OpenSeries is { } s
        ? string.Join(" · ", new[] { s.Camera, SeriesTexts.Confidence(s.Confidence) }.Where(t => !string.IsNullOrWhiteSpace(t)))
        : string.Empty;

    public string OneClickText => OpenSeries is { } s ? SeriesTexts.OneClick(s) : string.Empty;

    public bool CanQuickMerge => OpenSeries is { CanQuickMerge: true } && _startMerge is not null;

    public bool IsDismissed => OpenSeries is { State: SeriesState.Dismissed };

    public bool IsMerged => OpenSeries is { IsMerged: true };

    public string MergedText => OpenSeries is { IsMerged: true } s
        ? (s.ResultFileIds.Count == 1 ? "schon zusammengefügt" : string.Create(De, $"schon zusammengefügt ({s.ResultFileIds.Count:N0} Ergebnisse)"))
        : string.Empty;

    public bool HasOnlineOnly => OpenSeries is { OnlineOnlyCount: > 0 };

    public string OnlineOnlyHint => OpenSeries is { OnlineOnlyCount: > 0 } s ? SeriesTexts.OnlineOnlyHint(s.OnlineOnlyCount, s.ItemCount) : string.Empty;

    public Wpf.Ui.Controls.SymbolRegular Symbol => OpenSeries is { } s ? SeriesTexts.Symbol(s.Kind) : Wpf.Ui.Controls.SymbolRegular.Stack24;

    public SeriesFrameKind Frame => OpenSeries is { } s ? SeriesFrame.For(s.Kind) : SeriesFrameKind.None;

    /// <summary>„Serie zeigen“ (Rechtsklick, Titelkachel, Enter): Bedingung „Serie: …“ + Serien-Leiste; die Serie gilt als gesehen.</summary>
    public async Task OpenSeriesAsync(int seriesId)
    {
        SeriesSummary? summary;
        try
        {
            summary = await _series.GetAsync(seriesId).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Serien: Serie {Id} nicht lesbar", seriesId);
            return;
        }

        if (summary is null)
        {
            _host.ShowStatus("Diese Serie gibt es nicht mehr.");
            return;
        }

        if (!IsSeriesOpen)
        {
            _filterBeforeOpen = IsFilterActive ? Filter : null;
        }

        SetOpen(summary);
        IsAdjusting = false;
        IsSeriesOpen = true;
        await ReloadAsync().ConfigureAwait(true);
        if (summary.State == SeriesState.New)
        {
            try
            {
                await _series.MarkSeenAsync(summary.Id).ConfigureAwait(true); // Zähler am Chip sinkt (Nachricht)
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug(ex, "Serien: „gesehen“ nicht gespeichert");
            }
        }
    }

    private void SetOpen(SeriesSummary summary)
    {
        OpenSeries = summary;
        Reasons.Clear();
        foreach (var reason in SeriesTexts.Reasons(summary.Reasons))
        {
            Reasons.Add(reason);
        }

        MethodChoices.Clear();
        foreach (var choice in Choices(summary))
        {
            MethodChoices.Add(choice);
        }

        OnPropertyChanged(nameof(CanQuickMerge));
        RequestProbe(summary);
    }

    /// <summary>Der Pfeil am Ein-Klick-Knopf: Vorschlag, die übrigen Aufnahmearten, „Alle Verfahren im Fenster…“.</summary>
    internal static IEnumerable<SeriesMethodChoice> Choices(SeriesSummary s)
    {
        var panorama = s.Kind is SeriesKind.Panorama or SeriesKind.PanoramaBracket || s.SuggestedMethod == MergeMethod.Panorama;
        if (panorama)
        {
            foreach (var p in new[] { PanoramaProjection.Spherical360, PanoramaProjection.Cylindrical, PanoramaProjection.Perspective, PanoramaProjection.Vertical, PanoramaProjection.ShiftOnly })
            {
                var suggested = s.SuggestedMethod == MergeMethod.Panorama && s.SuggestedProjection == p;
                yield return new SeriesMethodChoice($"Panorama · {MergeTexts.Projection(p)}", suggested ? "Vorschlag" : "passt", MergeMethod.Panorama, p, true, suggested);
            }
        }

        if (!SeriesService.IsBuilt(s.SuggestedMethod))
        {
            yield return new SeriesMethodChoice(MergeTexts.Method(s.SuggestedMethod), "kommt später", s.SuggestedMethod, null, false, true);
        }

        yield return new SeriesMethodChoice("Alle Verfahren im Fenster…", string.Empty, MergeMethod.Panorama, PanoramaProjection.Auto, true, false);
    }

    /// <summary>Serien-Leiste schließen (× an „Serie: …“): zurück zum Filter davor.</summary>
    [RelayCommand]
    private Task CloseSeriesAsync()
    {
        var before = _filterBeforeOpen;
        CloseSeriesCore();
        if (before is not null)
        {
            IsFilterActive = true;
            OneTilePerSeries = before.OneTilePerSeries;
        }

        OnPropertyChanged(nameof(ShowsSeriesTiles));
        return ReloadAsync();
    }

    private void CloseSeriesCore()
    {
        IsSeriesOpen = false;
        IsAdjusting = false;
        OpenSeries = null;
        Reasons.Clear();
        MethodChoices.Clear();
        ResetProbe();
    }

    /// <summary>Ein-Klick: Fenster „Zusammenfügen“ mit Verfahren und Aufnahmeart aus dem Vorschlag, die Vorschau startet sofort.</summary>
    [RelayCommand]
    private Task QuickMergeAsync() => OpenSeries is { } s ? MergeSeriesAsync(s.Id) : Task.CompletedTask;

    /// <summary>Eintrag im Pfeil des Ein-Klick-Knopfs.</summary>
    [RelayCommand]
    private Task MergeWithAsync(SeriesMethodChoice? choice)
        => OpenSeries is { } s && choice is { IsEnabled: true } ? MergeSeriesAsync(s.Id, choice.Projection) : Task.CompletedTask;

    /// <summary>Ein-Klick für eine Serie (Leiste, Titelkachel, Rechtsklick); <paramref name="projection"/> überschreibt den Vorschlag.</summary>
    public async Task MergeSeriesAsync(int seriesId, PanoramaProjection? projection = null)
    {
        if (_startMerge is null)
        {
            return;
        }

        try
        {
            var request = await _series.CreateMergeRequestAsync(seriesId).ConfigureAwait(true);
            if (request is null)
            {
                _host.ShowStatus("Diese Serie lässt sich noch nicht zusammenfügen (Verfahren kommt später oder zu wenige Fotos).");
                return;
            }

            if (projection is { } p)
            {
                request = request with { Options = (request.Options ?? new MergeOptions()) with { Projection = p } };
            }

            await _startMerge(request).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Serien: Ein-Klick für Serie {Id} fehlgeschlagen", seriesId);
            _host.ShowStatus($"Zusammenfügen nicht geöffnet: {ex.Message}");
        }
    }

    [RelayCommand]
    private void SelectAllPhotos() => _host.SelectAll();

    [RelayCommand]
    private Task ToggleAdjustAsync()
    {
        IsAdjusting = !IsAdjusting;
        return ReloadAsync();
    }

    /// <summary>„Serie anpassen“: gewählte Fotos herausnehmen (Origin 2).</summary>
    [RelayCommand]
    private Task ExcludeSelectedAsync() => ChangeItemsAsync(exclude: true);

    /// <summary>„Serie anpassen“: gewählte (herausgenommene) Fotos wieder aufnehmen (Origin 1).</summary>
    [RelayCommand]
    private Task IncludeSelectedAsync() => ChangeItemsAsync(exclude: false);

    private async Task ChangeItemsAsync(bool exclude)
    {
        if (OpenSeries is not { } s)
        {
            return;
        }

        var ids = _host.SelectedFileIds;
        if (ids.Count == 0)
        {
            _host.ShowStatus("Erst Fotos auswählen.");
            return;
        }

        try
        {
            var changed = exclude ? await _series.ExcludeItemsAsync(s.Id, ids).ConfigureAwait(true) : await _series.AddItemsAsync(s.Id, ids).ConfigureAwait(true);
            _host.ShowStatus(exclude ? SeriesTexts.Photos(changed) + " aus der Serie genommen." : SeriesTexts.Photos(changed) + " wieder in der Serie.");
            await ReloadOpenAsync(s.Id).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Serien: Fotos nicht geändert");
            _host.ShowStatus($"Nicht geändert: {ex.Message}");
        }
    }

    /// <summary>„Zur Serie hinzufügen ▸“ (Rechtsklick auf gewählte Fotos) — nur Fotos aus dem Ordner der Serie.</summary>
    public async Task AddToSeriesAsync(int seriesId, IReadOnlyList<int> fileIds)
    {
        try
        {
            var added = await _series.AddItemsAsync(seriesId, fileIds).ConfigureAwait(true);
            _host.ShowStatus(added == 0
                ? "Nichts hinzugefügt — eine Serie nimmt nur vorhandene Einzelbilder aus ihrem eigenen Ordner (keine Ergebnisse, keine Fassungen)."
                : SeriesTexts.Photos(added) + " zur Serie hinzugefügt.");
            if (OpenSeries?.Id == seriesId)
            {
                await ReloadOpenAsync(seriesId).ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _host.ShowStatus($"Nicht hinzugefügt: {ex.Message}");
        }
    }

    /// <summary>„Keine Serie“ — bleibt über jede neue Erkennung; im Flyout unter „Verworfene“ wieder herstellbar.</summary>
    [RelayCommand]
    private Task DismissAsync() => OpenSeries is { } s ? DismissSeriesAsync(s.Id) : Task.CompletedTask;

    [RelayCommand]
    private Task RestoreAsync() => OpenSeries is { } s ? RestoreSeriesAsync(s.Id) : Task.CompletedTask;

    public async Task DismissSeriesAsync(int seriesId)
    {
        try
        {
            await _series.DismissAsync(seriesId).ConfigureAwait(true);
            _host.ShowStatus("„Keine Serie“ — im Flyout „Serien“ unter „Verworfene“ wieder herstellbar.");
            if (OpenSeries?.Id == seriesId)
            {
                await ReloadOpenAsync(seriesId).ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _host.ShowStatus($"Nicht verworfen: {ex.Message}");
        }
    }

    public async Task RestoreSeriesAsync(int seriesId)
    {
        try
        {
            await _series.RestoreAsync(seriesId).ConfigureAwait(true);
            _host.ShowStatus("Wieder als Serie gezeigt.");
            if (OpenSeries?.Id == seriesId)
            {
                await ReloadOpenAsync(seriesId).ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _host.ShowStatus($"Nicht wieder hergestellt: {ex.Message}");
        }
    }

    /// <summary>Nach einer Änderung (Nachricht oder eigene Aktion): Leiste und Seite der geöffneten Serie auffrischen.</summary>
    public async Task ReloadOpenAsync(int seriesId)
    {
        if (OpenSeries?.Id != seriesId)
        {
            return;
        }

        try
        {
            var summary = await _series.GetAsync(seriesId).ConfigureAwait(true);
            if (summary is null)
            {
                await CloseSeriesAsync().ConfigureAwait(true);
                return;
            }

            SetOpen(summary);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Serien: geöffnete Serie nicht neu gelesen");
        }

        await ReloadAsync().ConfigureAwait(true);
    }

    /// <summary>Bereich gewechselt (andere Bibliothek): offene Serie schließen, Zähler neu.</summary>
    public void OnScopeChanged()
    {
        if (IsSeriesOpen && OpenSeries is { } s && s.LibraryId != _host.LibraryId)
        {
            CloseSeriesCore();
            _filterBeforeOpen = null;
        }

        _ = RefreshChipAsync();
    }

    /// <summary>Zustand ohne Neuladen setzen (Tests, Rauchtest, gemeinsamer Filter).</summary>
    public void SetFilter(GallerySeriesFilter? filter)
    {
        _suppress = true;
        try
        {
            if (filter is null || filter.IsOpenSeries)
            {
                // ein neuer Filter ohne Serie (Aktivität „Fehlende Dateien“, intelligentes Album …) schließt auch eine offene Serie;
                // eine offene Serie lässt sich nur über OpenSeriesAsync wieder öffnen (sie braucht ihre Leiste)
                IsFilterActive = false;
                if (filter is null || OpenSeries?.Id != filter.SeriesId)
                {
                    _filterBeforeOpen = null;
                    CloseSeriesCore();
                }

                return;
            }

            _filterBeforeOpen = null;
            CloseSeriesCore();

            foreach (var entry in KindEntries)
            {
                entry.IsChecked = filter.Kinds is null || filter.Kinds.Contains(entry.Kind);
            }

            foreach (var option in StateOptions)
            {
                option.IsSelected = option.State == filter.State;
            }

            OneTilePerSeries = filter.OneTilePerSeries;
            IsFilterActive = true;
        }
        finally
        {
            _suppress = false;
            OnPropertyChanged(nameof(State));
            OnPropertyChanged(nameof(Filter));
            OnPropertyChanged(nameof(FilterCondition));
            OnPropertyChanged(nameof(ShowsSeriesTiles));
        }
    }

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
