using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using Lumora.Gallery.Data;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Series;
using Lumora.Merge;
using Lumora.SeriesUi;
using Lumora.Services.Messaging;

namespace Lumora.Gallery.ViewModels;

/// <summary>
/// Serien in der Galerie (ADR-0078 Punkt 9, Abnahme Nr. 13/14/20, Stufe 2 Teil B 0.5.53): farbiger Rahmen je Art auf allen Kacheln
/// einer Serie (je Seite gebündelt über <see cref="ISeriesService.GetMarksAsync"/>, mit Background-Priorität an den UI-Thread),
/// Chip „Serien · n neu“ mit Flyout und Serien-Leiste (<see cref="GallerySeriesViewModel"/>), „Quellen einklappen“ in der
/// Seitenabfrage, Menü-Einträge (Serie zeigen, Serie mit n Fotos zusammenfügen…, Keine Serie / wieder als Serie, Zur Serie
/// hinzufügen ▸), Stapel aus gewählten Serien-Kacheln. Ohne Serien-Dienst (Tests) wirkungslos.
/// </summary>
public sealed partial class GalleryViewModel
{
    /// <summary>Nachrichten der Erkennung bündeln (Zähler am Chip, Rahmen der Seite).</summary>
    private static readonly TimeSpan SeriesRefreshDelay = TimeSpan.FromMilliseconds(600);

    private ISeriesService? _seriesService;
    private SeriesBatchStarter? _seriesBatch;
    private long _seriesMarksSequence;
    private int _seriesRefreshScheduled;
    private readonly Lock _seriesRefreshLock = new();
    private readonly HashSet<int> _seriesRefreshDetected = [];
    private bool _seriesRefreshDetectedAll;

    /// <summary>Chip, Flyout und Serien-Leiste (null ohne Serien-Dienst).</summary>
    public GallerySeriesViewModel? Series { get; private set; }

    public bool HasSeries => Series is not null;

    private void InitSeries(ISeriesService? series, SeriesBatchStarter? batch, ISeriesProbePreviewService? probe = null)
    {
        _seriesService = series;
        _seriesBatch = batch;
        if (series is null)
        {
            return;
        }

        Series = new GallerySeriesViewModel(series, new SeriesHost(this),
            startMerge: _merge is null ? null : request => StartSeriesMergeAsync(request),
            startBatch: batch is null ? null : ids => batch.StartAsync(ids, OwnerWindowResolver?.Invoke() ?? Application.Current?.MainWindow),
            logger: _logger,
            probe: probe); // Stufe 3 Teil B: Probe-Vorschau in der Serien-Leiste
        Series.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(GallerySeriesViewModel.FilterCondition) or nameof(GallerySeriesViewModel.IsChipActive))
            {
                RefreshFilterIndicators();
            }
            else if (e.PropertyName is nameof(GallerySeriesViewModel.ShowsSeriesTiles))
            {
                OnPropertyChanged(nameof(ShowSeriesBatchAction));
            }
        };

        _messenger.Register<GalleryViewModel, SeriesChangedMessage>(this, static (r, m) =>
        {
            if (r.InScope(m.LibraryId))
            {
                // nur eine neue Erkennung kann die Fotos der offenen Serie ändern; Zustand und Anpassen lädt die Leiste selbst neu
                r.ScheduleSeriesRefresh(m.Kind == SeriesChangeKind.Detected ? m.SeriesIds : null);
            }
        });
        _messenger.Register<GalleryViewModel, SeriesIndexStatusMessage>(this, static (r, m) => r.RunOnUi(() =>
        {
            r.Series?.ApplyStatus(m.Status);
            return Task.CompletedTask;
        }));
        _messenger.Register<GalleryViewModel, SeriesSettingsChangedMessage>(this, static (r, _) => r.RunOnUi(r.OnSeriesSettingsChangedAsync));
        // zusammengefügt (abgeleitet): Rahmen gedämpft, Zähler „neu“ sinkt — über MergeSavedMessage in GalleryViewModel.Merge.cs
    }

    /// <summary>Ein Ergebnis wurde gespeichert (GalleryViewModel.Merge.cs): „zusammengefügt“ ist abgeleitet — Rahmen und Zähler neu.</summary>
    private void OnMergeSavedForSeries()
    {
        if (Series is not null)
        {
            ScheduleSeriesRefresh(null);
        }
    }

    /// <summary>Nach dem Bibliothekswechsel: Einstellungen und Zähler der neuen Bibliothek.</summary>
    private async Task LoadSeriesAsync()
    {
        if (Series is null)
        {
            return;
        }

        await Series.LoadSettingsAsync();
        Series.OnScopeChanged();
    }

    private async Task OnSeriesSettingsChangedAsync()
    {
        if (Series is null)
        {
            return;
        }

        var collapse = Series.CollapseSources;
        await Series.LoadSettingsAsync();
        if (collapse != Series.CollapseSources && HasLibrary)
        {
            await ReloadTotalAndPageAsync(restoreSelection: true);
            return;
        }

        await ApplySeriesMarksAsync(_currentItems.Keys.ToList(), CancellationToken.None); // „Verworfene zeigen“
        RefreshRowSeriesMarks();
    }

    /// <summary>Serien-Teil der Abfrage: Filter steht in <see cref="FilterState"/>, „Quellen einklappen“ im Ordnerteil.</summary>
    private GalleryQuery WithSeries(GalleryQuery query) => Series is { CollapseSources: true } ? query with { CollapseMergedSources = true } : query;

    /// <summary>Filter „Serien“ bzw. geöffnete Serie für <see cref="FilterState"/>.</summary>
    private GallerySeriesFilter? SeriesFilter => Series?.Filter;

    /// <summary>Bedingung in „Es gilt“ (null ohne).</summary>
    private string? SeriesConditionLabel => Series?.FilterCondition;

    private Task ClearSeriesConditionAsync()
        => Series is null ? Task.CompletedTask
            : Series.IsSeriesOpen ? Series.CloseSeriesCommand.ExecuteAsync(null)
            : Series.ClearFilterCommand.ExecuteAsync(null);

    /// <summary>
    /// Nachrichten gebündelt (600 ms): Zähler am Chip und Rahmen der Seite; hat eine neue Erkennung die offene Serie geändert
    /// (<paramref name="detected"/> leer = unbekannt welche), auch Leiste und Seite. <paramref name="detected"/> null = keine Erkennung.
    /// </summary>
    private void ScheduleSeriesRefresh(IReadOnlyList<int>? detected)
    {
        lock (_seriesRefreshLock)
        {
            if (detected is not null)
            {
                _seriesRefreshDetectedAll |= detected.Count == 0;
                _seriesRefreshDetected.UnionWith(detected);
            }
        }

        if (Interlocked.Exchange(ref _seriesRefreshScheduled, 1) == 1)
        {
            return;
        }

        RunOnUi(async () =>
        {
            try
            {
                await Task.Delay(SeriesRefreshDelay);
            }
            finally
            {
                Interlocked.Exchange(ref _seriesRefreshScheduled, 0);
            }

            bool all;
            HashSet<int> ids;
            lock (_seriesRefreshLock)
            {
                (all, ids) = (_seriesRefreshDetectedAll, [.. _seriesRefreshDetected]);
                _seriesRefreshDetectedAll = false;
                _seriesRefreshDetected.Clear();
            }

            if (Series is null || !HasLibrary)
            {
                return;
            }

            await Series.RefreshChipAsync();
            if (Series.OpenSeries is { } open && (all || ids.Contains(open.Id)))
            {
                await Series.ReloadOpenAsync(open.Id); // lädt Leiste und Seite neu
                return;
            }

            await ApplySeriesMarksAsync(_currentItems.Keys.ToList(), CancellationToken.None);
            RefreshRowSeriesMarks();
        });
    }

    /// <summary>Ansicht „Ordner“: Rahmen aller geladenen Zeilen neu (eine Abfrage für alle Zeilen-Fotos).</summary>
    private void RefreshRowSeriesMarks()
    {
        if (_rowItems.Count > 0)
        {
            ApplySeriesMarksToRow(_rowItems.Values.SelectMany(items => items).ToList());
        }
    }

    /// <summary>Nach dem Laden einer Seite: Serien der Kacheln gebündelt (eine Abfrage je Seite), dann mit Background-Priorität setzen.</summary>
    private async Task ApplySeriesMarksAsync(IReadOnlyCollection<int> fileIds, CancellationToken ct)
    {
        if (_seriesService is null || Series is null || fileIds.Count == 0)
        {
            return;
        }

        var sequence = Interlocked.Increment(ref _seriesMarksSequence);
        try
        {
            var marks = await _seriesService.GetMarksAsync(fileIds, ct);
            IReadOnlySet<int>? excluded = null;
            if (Series is { IsSeriesOpen: true, IsAdjusting: true, OpenSeries: { } open })
            {
                excluded = (await _seriesService.GetItemsAsync(open.Id, includeExcluded: true, ct))
                    .Where(i => i.Origin == Domain.Enums.SeriesItemOrigin.Excluded).Select(i => i.FileId).ToHashSet();
            }

            if (ct.IsCancellationRequested || sequence != Interlocked.Read(ref _seriesMarksSequence))
            {
                return;
            }

            var showDismissed = Series.ShowDismissed;
            var tiles = Series.ShowsSeriesTiles;
            await DispatchBackgroundAsync(() =>
            {
                foreach (var id in fileIds)
                {
                    if (_currentItems.TryGetValue(id, out var item))
                    {
                        item.IsSeriesExcluded = excluded?.Contains(id) == true;
                        item.ApplySeries(marks.GetValueOrDefault(id), showDismissed, tiles);
                    }
                }

                OnSelectionChangedForSeries();
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Serien der Seite konnten nicht ermittelt werden");
        }
    }

    /// <summary>Ansicht „Ordner“: Rahmen der Fotos einer Zeile (eine Abfrage je Zeile, Background-Priorität).</summary>
    private void ApplySeriesMarksToRow(IReadOnlyList<GalleryItem> items)
    {
        if (_seriesService is null || Series is null || items.Count == 0)
        {
            return;
        }

        var service = _seriesService;
        var showDismissed = Series.ShowDismissed;
        FireAndForget(async () =>
        {
            var marks = await service.GetMarksAsync(items.Select(i => i.Id).Distinct().ToList());
            await DispatchBackgroundAsync(() =>
            {
                foreach (var item in items)
                {
                    item.ApplySeries(marks.GetValueOrDefault(item.Id), showDismissed, oneTilePerSeries: false);
                }
            });
        });
    }

    /// <summary>Rahmen der Seite neu lesen (Rauchtest, Messung mit/ohne Rahmen).</summary>
    internal Task RefreshSeriesMarksAsync() => ApplySeriesMarksAsync(_currentItems.Keys.ToList(), CancellationToken.None);

    /// <summary>Viele Kacheln auf einmal: mit Background-Priorität an den UI-Thread (Eingabe und Rendern gehen vor).</summary>
    private static Task DispatchBackgroundAsync(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            action();
            return Task.CompletedTask;
        }

        return dispatcher.InvokeAsync(action, DispatcherPriority.Background).Task;
    }

    private async Task StartSeriesMergeAsync(MergeRequest request)
    {
        if (_merge is null)
        {
            return;
        }

        var album = CurrentAlbum;
        await _merge.StartAsync(new MergeStart(request.FileIds, album.Id, album.Name, request.Options, request.SeriesId), OwnerWindowResolver?.Invoke());
    }

    // ---- Kachel: Titelkachel „eine Kachel je Serie“ ------------------------------------------------------------------

    /// <summary>Marke der Titelkachel bzw. Doppelklick/Enter auf sie: Serie zeigen (Bedingung + Serien-Leiste, Abnahme Nr. 14).</summary>
    [RelayCommand]
    private Task OpenSeriesTileAsync(GalleryItem? item)
        => Series is not null && item?.SeriesMark is { } mark ? Series.OpenSeriesAsync(mark.SeriesId) : Task.CompletedTask;

    /// <summary>Ein-Klick-Knopf auf der Titelkachel.</summary>
    [RelayCommand]
    private Task QuickMergeTileAsync(GalleryItem? item)
        => Series is not null && item?.SeriesMark is { } mark ? Series.MergeSeriesAsync(mark.SeriesId) : Task.CompletedTask;

    /// <summary>Doppelklick/Enter: eine Titelkachel öffnet ihre Serie statt der Lightbox.</summary>
    public bool TryOpenSeriesTile(GalleryItem item)
    {
        if (Series is not { ShowsSeriesTiles: true } || !item.IsSeriesTile || item.SeriesMark is null)
        {
            return false;
        }

        OpenSeriesTileCommand.Execute(item);
        return true;
    }

    // ---- Aktionsleiste: gewählte Serien-Kacheln als Stapel -----------------------------------------------------------

    private IReadOnlyList<int> _selectedSeriesIds = [];

    /// <summary>„n Serien zusammenfügen…“ bei gewählten Titelkacheln (eine Kachel je Serie).</summary>
    public bool ShowSeriesBatchAction => _seriesBatch is not null && Series is { ShowsSeriesTiles: true } && _selectedSeriesIds.Count > 0;

    public string SeriesBatchActionText => SeriesTexts.BatchSelection(_selectedSeriesIds.Count);

    private void OnSelectionChangedForSeries()
    {
        if (Series is null)
        {
            return;
        }

        _selectedSeriesIds = Series.ShowsSeriesTiles
            ? _selectedIds.Select(id => _currentItems.GetValueOrDefault(id)?.SeriesMark).Where(m => m is { IsOffered: true }).Select(m => m!.SeriesId).Distinct().ToList()
            : [];
        OnPropertyChanged(nameof(ShowSeriesBatchAction));
        OnPropertyChanged(nameof(SeriesBatchActionText));
    }

    [RelayCommand]
    private Task MergeSelectedSeriesAsync() => Series?.StartBatchAsync(_selectedSeriesIds) ?? Task.CompletedTask;

    // ---- Rechtsklick (GalleryView.PhotoMenu.cs) -----------------------------------------------------------------------

    /// <summary>Serie der angeklickten Kachel (aus der Seite, ohne Abfrage).</summary>
    public SeriesMark? SeriesMarkOf(GalleryItem target) => _currentItems.GetValueOrDefault(target.Id)?.SeriesMark ?? target.SeriesMark;

    public Task ShowSeriesFromMenuAsync(SeriesMark mark) => Series?.OpenSeriesAsync(mark.SeriesId) ?? Task.CompletedTask;

    public Task MergeSeriesFromMenuAsync(SeriesMark mark) => Series?.MergeSeriesAsync(mark.SeriesId) ?? Task.CompletedTask;

    public Task DismissSeriesFromMenuAsync(SeriesMark mark) => Series?.DismissSeriesAsync(mark.SeriesId) ?? Task.CompletedTask;

    public Task RestoreSeriesFromMenuAsync(SeriesMark mark) => Series?.RestoreSeriesAsync(mark.SeriesId) ?? Task.CompletedTask;

    /// <summary>„Bearbeiten ▸ Zur Serie hinzufügen ▸“: Serien des Ordners der angeklickten Kachel (eine Serie bleibt in einem Ordner).</summary>
    public async Task FillAddToSeriesAsync(MenuItem menu, GalleryItem target, IReadOnlyList<int> ids)
    {
        menu.Items.Clear();
        if (_seriesService is null || Series is null)
        {
            return;
        }

        IReadOnlyList<SeriesSummary> list;
        try
        {
            list = await _seriesService.ListAsync(new SeriesQuery(new SeriesScope(target.LibraryId != 0 ? target.LibraryId : _libraryId, target.FolderId, IncludeSubfolders: false),
                State: SeriesStateFilter.All, MinConfidence: SeriesLimits.StoreThreshold, Limit: 50));
        }
        catch (Exception ex)
        {
            menu.Items.Add(new MenuItem { Header = $"Nicht lesbar: {ex.Message}", IsEnabled = false });
            return;
        }

        var own = SeriesMarkOf(target)?.SeriesId;
        foreach (var s in list.Where(s => ids.Count > 1 || s.Id != own))
        {
            var chosen = s;
            menu.Items.Add(new MenuItem
            {
                Header = $"{SeriesTexts.Title(s)} · {SeriesTexts.TimeSpanText(s)}",
                Icon = new Wpf.Ui.Controls.SymbolIcon { Symbol = SeriesTexts.Symbol(s.Kind) },
                Command = new RelayCommand(() => _ = Series.AddToSeriesAsync(chosen.Id, ids)),
            });
        }

        if (menu.Items.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "Keine andere Serie in diesem Ordner", IsEnabled = false });
        }
    }

    /// <summary>Galerie-Seite der Serien-Oberfläche (Bereich, Auswahl, Neuladen).</summary>
    private sealed class SeriesHost(GalleryViewModel gallery) : ISeriesGalleryHost
    {
        public int LibraryId => gallery._libraryId;

        public int? FolderId => gallery.FolderId;

        public bool IncludeSubfolders => gallery.IncludeSubfolders;

        public IReadOnlyList<int> SelectedFileIds => gallery.SelectedIdsInPageOrder();

        public (int? Id, string? Name) Album => gallery.CurrentAlbum;

        public Task ReloadAsync() => gallery.ChangeQueryAsync();

        public void SelectAll() => gallery.SelectAllCommand.Execute(null);

        public void ShowStatus(string text) => gallery.SetResultStatus(text);
    }
}
