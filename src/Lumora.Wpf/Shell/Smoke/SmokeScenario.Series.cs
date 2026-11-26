using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wpf.Ui.Appearance;
using Lumora.Domain.Enums;
using Lumora.Imaging.Series;
using Lumora.Merge;
using Lumora.PhotoMenu;
using Lumora.SeriesUi;
using Lumora.Services.Messaging;
using Lumora.Settings;

namespace Lumora.Shell.Smoke;

/// <summary>
/// Rauchtest-Schritt „Serien“ (ADR-0078 Stufe 2 Teil B): eine synthetische Serie aus drei zur Laufzeit gezeichneten Fotos in einem
/// Ordner mit DJI-Namensmuster (100_0001, ohne EXIF — der Ordnername reicht, Bildzahl 3 → Vertikal, keine externen Bilder) →
/// Erkennung (ein Durchgang) → Chip „Serien · n neu“, Flyout mit Zahlen (Bildschirmfoto) → Filter „eine Kachel je Serie“ mit Rahmen →
/// Serie zeigen: Serien-Leiste, Rahmen auf allen Kacheln (hell/dunkel), gesehen → Rechtsklick „Serie mit 3 Fotos zusammenfügen…“,
/// „Serie zeigen“, „Keine Serie“, Suchen ▸ „Gleiche Serie“ → Ein-Klick öffnet das Fenster mit der Serie und der Aufnahmeart →
/// Anpassen (herausnehmen, wieder aufnehmen), Keine Serie, wieder herstellen → Stapel-Dialog (Plan) → Einstellungen › Serien →
/// aufgeräumt.
/// </summary>
internal sealed partial class SmokeScenario
{
    private ISeriesService? _seriesService;
    private ISeriesIndexService? _seriesIndex;
    private ISeriesBatchMerge? _seriesBatch;
    private SeriesSettingsViewModel? _seriesSettings;
    private PhotoActions? _seriesPhotoActions;
    private int _seriesSmokeCataloged;

    private string SeriesDir => Path.Combine(_root, "Smoke-Serien", "100_0001");

    private void InitSeriesSmoke(IServiceProvider services)
    {
        _seriesService = services.GetService<ISeriesService>();
        _seriesIndex = services.GetService<ISeriesIndexService>();
        _seriesBatch = services.GetService<ISeriesBatchMerge>();
        _seriesSettings = services.GetService<SeriesSettingsViewModel>();
        _seriesPhotoActions = services.GetService<PhotoActions>();
    }

    private async Task SeriesAsync()
    {
        Check(_seriesService is not null && _seriesIndex is not null && _seriesBatch is not null && _seriesSettings is not null && _gallery.Series is not null,
            "Serien: Dienst, Erkennung, Stapel, Einstellungen und Galerie-Anbindung registriert");
        var parent = Path.GetDirectoryName(SeriesDir)!;
        if (Directory.Exists(parent))
        {
            Directory.Delete(parent, recursive: true); // Rückstand eines abgebrochenen Laufs
        }

        var themeBefore = _theme.Mode;
        try
        {
            await SeriesCoreAsync().ConfigureAwait(true);
        }
        finally
        {
            _mergeWindows?.Current?.Close();
            if (_gallery.Series is { } series)
            {
                series.Reset();
            }

            _messenger.Send(new FolderSelectedMessage(_libraryId, null, true));
            var folderId = await DbScalarAsync<long>("SELECT COALESCE((SELECT Id FROM Folders WHERE Path = $p), 0)", ("$p", SeriesDir)).ConfigureAwait(true);
            if (folderId > 0)
            {
                _smokeBin!.TestMode = true;
                await _fileOps.RecycleFolderAsync((int)folderId).ConfigureAwait(true);
                _smokeBin.TestMode = false;
                _smokeBin.Clear();
            }

            if (Directory.Exists(parent))
            {
                Directory.Delete(parent, recursive: true);
            }

            var left = await DbScalarAsync<long>("SELECT COUNT(*) FROM Files WHERE Name LIKE 'serie-%'").ConfigureAwait(true);
            var seriesLeft = await DbScalarAsync<long>("SELECT COUNT(*) FROM PhotoSeries WHERE FolderId = $f", ("$f", folderId)).ConfigureAwait(true);
            Check(left == 0 && seriesLeft == 0 && !Directory.Exists(parent), $"Aufgeräumt: Ordner weg, keine Katalogzeile, keine Serie mehr ({left}/{seriesLeft})");
            _mediaCount -= _seriesSmokeCataloged;
            _seriesSmokeCataloged = 0;
            await _theme.SetModeAsync(themeBefore).ConfigureAwait(true);
            _navigation.NavigateTo(NavigationTags.Gallery);
        }
    }

    private async Task SeriesCoreAsync()
    {
        // (1) Material: drei Fotos im Ordner „100_0001“ (DJI-Namensmuster), eingelesen, ein Durchgang der Erkennung
        Directory.CreateDirectory(SeriesDir);
        var paths = WriteOverlappingViews(SeriesDir, 3).Select((p, i) =>
        {
            var target = Path.Combine(SeriesDir, $"serie-{i + 1}.jpg");
            File.Move(p, target);
            return target;
        }).ToList();
        _lastScan = null;
        await _library.RunSmokeScanAsync(_root).ConfigureAwait(true);
        Check(_lastScan is { Added: 3 }, $"Eingelesen: 3 neue Dateien (Added={_lastScan?.Added})");
        _mediaCount += 3;
        _seriesSmokeCataloged = 3;
        var ids = new int[3];
        for (var i = 0; i < 3; i++)
        {
            ids[i] = await DbScalarAsync<int>("SELECT Id FROM Files WHERE LibraryId = $lib AND Name = $n", ("$lib", _libraryId), ("$n", Path.GetFileName(paths[i]))).ConfigureAwait(true);
        }

        var report = await _seriesIndex!.RunPassAsync().ConfigureAwait(true);
        var folderId = await FolderIdAsync(SeriesDir).ConfigureAwait(true);
        var list = await _seriesService!.ListAsync(new SeriesQuery(new SeriesScope(_libraryId, folderId, IncludeSubfolders: false), State: SeriesStateFilter.All)).ConfigureAwait(true);
        Check(list.Count == 1 && list[0] is { Kind: SeriesKind.Panorama, ItemCount: 3, SuggestedProjection: PanoramaProjection.Vertical, CanQuickMerge: true, State: SeriesState.New },
            $"Erkannt: {string.Join(" | ", list.Select(s => $"{s.Kind} {s.SuggestedProjection} {s.ItemCount} Fotos {s.Confidence:0.00} {s.State}"))} (Durchgang: {report.Folders} Ordner)");
        var seriesId = list[0].Id;
        var series = _gallery.Series!;

        // (2) Galerie: Chip „Serien · n neu“, Flyout mit Zahlen (hell)
        await _theme.SetModeAsync(AppThemeMode.Light).ConfigureAwait(true);
        await WaitUntilAsync(() => ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Light, ShortWait, "Theme Hell").ConfigureAwait(true);
        _navigation.NavigateTo(NavigationTags.Gallery);
        _messenger.Send(new FolderSelectedMessage(_libraryId, folderId, false));
        await WaitUntilAsync(() => !_gallery.IsLoading && ids.All(id => PageItem(id) is not null), ShortWait, "drei Fotos in der Galerie").ConfigureAwait(true);
        await WaitUntilAsync(() => ids.All(id => PageItem(id)!.SeriesFrame == SeriesFrameKind.Panorama), ShortWait, "Rahmen „Panorama“ auf allen drei Kacheln").ConfigureAwait(true);
        Check(PageItem(ids[0])!.SeriesToolTip == "Panorama · 3 Fotos · neu", $"Tooltip „{PageItem(ids[0])!.SeriesToolTip}“");
        await series.RefreshAsync().ConfigureAwait(true);
        Check(series.NewCount >= 1 && series.ChipText.StartsWith("Serien · ", StringComparison.Ordinal) && series.KindEntries.First(k => k.Kind == SeriesKind.Panorama).Count >= 1,
            $"Chip „{series.ChipText}“, Panoramen {series.KindEntries.First(k => k.Kind == SeriesKind.Panorama).Count}, {series.DetectionText}");
        var dropDown = FindVisualChild<SeriesFilterDropDown>(FindVisibleGalleryView(Application.Current.MainWindow));
        Check(dropDown is not null, "Chip „Serien“ in der Filterkarte");
        dropDown!.IsFlyoutOpen = true;
        try
        {
            await Task.Delay(500).ConfigureAwait(true);
            await Application.Current.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            Check(dropDown.IsFlyoutOpen && dropDown.FlyoutContent is { IsVisible: true }, "Flyout „Serien“ offen");
            Check(series.StateOptions.First(o => o.State == SeriesStateFilter.New).Label.StartsWith("Neu · ", StringComparison.Ordinal), $"Zustand {string.Join(" | ", series.StateOptions.Select(o => o.Label))}");
            if (_shotsDir is not null)
            {
                var path = Path.Combine(_shotsDir, "38-serien-flyout-hell.png");
                var method = WindowCapture.TrySaveWithPopups(Application.Current.MainWindow!, path, [dropDown.FlyoutContent!]);
                _logger.LogInformation("Rauchtest   Screenshot {State}: {Path}", method ?? "FEHLGESCHLAGEN", path);
            }
        }
        finally
        {
            dropDown.IsFlyoutOpen = false;
        }

        // (3) Filter „eine Kachel je Serie“: nur das Titelbild, mit Marke
        await series.ActivateCommand.ExecuteAsync(null).ConfigureAwait(true);
        await WaitForGalleryAsync("Filter „Serien“").ConfigureAwait(true);
        await WaitUntilAsync(() => _gallery.CurrentPage.Count == 1 && _gallery.CurrentPage[0].IsSeriesTile, ShortWait, "eine Kachel je Serie").ConfigureAwait(true);
        Check(_gallery.CurrentPage[0].Id == ids[0] && _gallery.ActiveConditions.Any(c => c.Kind == Gallery.ViewModels.GalleryFilterConditionKind.Series),
            $"Titelkachel = erstes Foto, „Es gilt“: {string.Join(" UND ", _gallery.ActiveConditions.Select(c => c.Label))}");
        Check(_gallery.CurrentPage[0].CanQuickMergeSeries && _gallery.CurrentPage[0].QuickMergeText == "Panorama zusammenfügen", $"Ein-Klick „{_gallery.CurrentPage[0].QuickMergeText}“");

        // (4) Serie zeigen (Klick auf die Titelkachel): Serien-Leiste, alle drei mit Rahmen, gesehen
        Check(_gallery.TryOpenSeriesTile(_gallery.CurrentPage[0]), "Titelkachel öffnet die Serie");
        await WaitUntilAsync(() => series.IsSeriesOpen && series.OpenSeries?.Id == seriesId, ShortWait, "Serie geöffnet").ConfigureAwait(true);
        await WaitForGalleryAsync("Serie zeigen").ConfigureAwait(true);
        await WaitUntilAsync(() => ids.All(id => PageItem(id) is { SeriesFrame: SeriesFrameKind.Panorama }), ShortWait, "drei Kacheln mit Rahmen in der Serie").ConfigureAwait(true);
        Check(series.Title == "Panorama · Vertikal · 3 Fotos" && series.Reasons.Contains("DJI-Panorama-Ordner") && series.CanQuickMerge,
            $"Serien-Leiste „{series.Title}“ · {series.TimeText} · {string.Join(", ", series.Reasons)}");
        var state = await DbScalarAsync<long>("SELECT State FROM PhotoSeries WHERE Id = $s", ("$s", seriesId)).ConfigureAwait(true);
        Check(state == (long)SeriesState.Seen, $"Beim Öffnen „gesehen“ (State {state})");
        _gallery.ClearSelectionCommand.Execute(null);
        await SnapshotAsync("39-serien-leiste-hell").ConfigureAwait(true);
        await _theme.SetModeAsync(AppThemeMode.Dark).ConfigureAwait(true);
        await WaitUntilAsync(() => ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark, ShortWait, "Theme Dunkel").ConfigureAwait(true);
        await SnapshotAsync("40-serien-rahmen-dunkel").ConfigureAwait(true);
        await _theme.SetModeAsync(AppThemeMode.Light).ConfigureAwait(true);

        // (5) Rechtsklick: „Serie mit 3 Fotos zusammenfügen…“, „Serie zeigen“, „Keine Serie“, Suchen ▸ „Gleiche Serie“
        await CheckSeriesMenuAsync(ids[1]).ConfigureAwait(true);

        // (6) Ein-Klick: Fenster mit der Serie und der Aufnahmeart aus dem Vorschlag
        await series.QuickMergeCommand.ExecuteAsync(null).ConfigureAwait(true);
        await WaitUntilAsync(() => _mergeWindows!.Current is { IsLoaded: true }, ShortWait, "Fenster „Zusammenfügen“ offen").ConfigureAwait(true);
        var vm = _mergeWindows!.Current!.ViewModel;
        await WaitUntilAsync(() => vm.Sources.Count == 3, ShortWait, "drei Quellen im Filmstreifen").ConfigureAwait(true);
        Check(vm.CurrentOptions.Projection == PanoramaProjection.Vertical && vm.CheckedIds.Count == 3, $"Ein-Klick: {vm.CheckedIds.Count} angehakt, Aufnahmeart {vm.CurrentOptions.Projection}");
        _mergeWindows.Current!.Close();
        await WaitUntilAsync(() => _mergeWindows.Current is null, ShortWait, "Fenster geschlossen").ConfigureAwait(true);

        // (7) Serie anpassen: ein Foto herausnehmen (gedimmt), wieder aufnehmen
        await series.ToggleAdjustCommand.ExecuteAsync(null).ConfigureAwait(true);
        await WaitForGalleryAsync("Serie anpassen").ConfigureAwait(true);
        _gallery.ClearSelectionCommand.Execute(null);
        PageItem(ids[2])!.IsSelected = true;
        await series.ExcludeSelectedCommand.ExecuteAsync(null).ConfigureAwait(true);
        await WaitForGalleryAsync("herausgenommen").ConfigureAwait(true);
        await WaitUntilAsync(() => PageItem(ids[2]) is { IsSeriesExcluded: true } && series.OpenSeries?.ItemCount == 2, ShortWait, "herausgenommen und gedimmt").ConfigureAwait(true);
        _gallery.ClearSelectionCommand.Execute(null);
        PageItem(ids[2])!.IsSelected = true;
        await series.IncludeSelectedCommand.ExecuteAsync(null).ConfigureAwait(true);
        await WaitForGalleryAsync("wieder aufgenommen").ConfigureAwait(true);
        await WaitUntilAsync(() => series.OpenSeries?.ItemCount == 3 && PageItem(ids[2]) is { IsSeriesExcluded: false }, ShortWait, "wieder in der Serie").ConfigureAwait(true);
        await series.ToggleAdjustCommand.ExecuteAsync(null).ConfigureAwait(true);
        Check(true, "Serie anpassen: herausgenommen (2 Fotos), wieder aufgenommen (3 Fotos)");

        // (8) Keine Serie → verworfen (Leiste zeigt „Wieder als Serie zeigen“), wieder herstellen
        await series.DismissCommand.ExecuteAsync(null).ConfigureAwait(true);
        await WaitUntilAsync(() => series.IsDismissed, ShortWait, "verworfen").ConfigureAwait(true);
        var overview = await _seriesService.GetOverviewAsync(new SeriesScope(_libraryId, folderId, false)).ConfigureAwait(true);
        Check(overview.Dismissed == 1, $"Flyout „Verworfene · {overview.Dismissed}“");
        await series.RestoreCommand.ExecuteAsync(null).ConfigureAwait(true);
        await WaitUntilAsync(() => !series.IsDismissed, ShortWait, "wieder als Serie").ConfigureAwait(true);

        // (9) Stapel-Dialog (Plan, nicht gerechnet) — Bildschirmfoto
        var batchVm = new SeriesBatchDialogViewModel(_seriesBatch!, [seriesId]);
        var batchWindow = new SeriesBatchDialogWindow(batchVm) { Owner = Application.Current.MainWindow };
        batchWindow.Show();
        try
        {
            await WaitUntilAsync(() => batchVm.IsLoaded, ShortWait, "Stapel geplant").ConfigureAwait(true);
            Check(batchVm.Mergeable == 1 && batchVm.Title == "1 Panorama zusammenfügen" && batchVm.Groups.Single().Selected?.Projection == PanoramaProjection.Vertical,
                $"Stapel: „{batchVm.Title}“ · {batchVm.EstimateText}");
            await SnapshotAsync("41-serien-stapel-hell", batchWindow).ConfigureAwait(true);
        }
        finally
        {
            batchVm.CancelCommand.Execute(null);
            batchWindow.Close();
        }

        // (10) Einstellungen › Zusammenfügen › Serien
        await OpenSettingsSectionAsync(NavigationTags.SettingsMerge, "Reiter „Zusammenfügen“").ConfigureAwait(true);
        // der Reiter war schon im Schritt „Zusammenfügen“ offen (noch ohne Serie): auf den neuen Stand warten
        await WaitUntilAsync(() => _seriesSettings!.IsLoaded && _seriesSettings.StateText.Contains("Panorama", StringComparison.Ordinal), ShortWait, "Einstellungen › Serien geladen").ConfigureAwait(true);
        Check(_seriesSettings!.Enabled && _seriesSettings.CollapseSources && _seriesSettings.Kinds.All(k => k.IsChecked) && _seriesSettings.StateText.Contains("Panorama", StringComparison.Ordinal),
            $"Einstellungen › Serien: {_seriesSettings.StateText}");
        await SnapshotAsync("42-serien-einstellungen-hell").ConfigureAwait(true);
        _navigation.NavigateTo(NavigationTags.Gallery);
        await series.CloseSeriesCommand.ExecuteAsync(null).ConfigureAwait(true);
        _logger.LogInformation("Rauchtest   Serien: Serie {Series} erkannt, gezeigt, angepasst, verworfen und wieder hergestellt", seriesId);
    }

    /// <summary>Rechtsklick-Menü einer Kachel der Serie bauen und prüfen (Bearbeiten ▸ und Suchen ▸).</summary>
    private async Task CheckSeriesMenuAsync(int fileId)
    {
        var item = PageItem(fileId)!;
        var context = new PhotoMenuContext(PhotoMenuSource.Gallery,
            new PhotoMenuTarget(item.Id, item.Name, item.SourcePath, item.Extension, item.MediaType, item.Missing), [item.Id]);
        var actions = _seriesPhotoActions!;
        var mark = _gallery.SeriesMarkOf(item);
        Check(mark is { IsOffered: true, ItemCount: 3 }, "Serie der Kachel bekannt");
        var host = new PhotoMenuHost
        {
            Owner = () => Application.Current.MainWindow,
            ShowStatus = _ => { },
            Merge = () => { },
            Series = mark,
            MergeSeries = () => { },
            ShowSeries = () => { },
            DismissSeries = () => { },
            RestoreSeries = () => { },
            FillAddToSeries = menu => _gallery.FillAddToSeriesAsync(menu, item, [item.Id]),
            ApplySearch = _ => Task.CompletedTask,
        };
        var menu = new ContextMenu();
        PhotoContextMenuBuilder.Build(menu.Items, context, host, actions);
        var edit = menu.Items.OfType<MenuItem>().First(i => (string)i.Header == "Bearbeiten");
        var headers = edit.Items.OfType<MenuItem>().Select(i => (string)i.Header).ToList();
        Check(headers.Contains("Serie mit 3 Fotos zusammenfügen…") && headers.Contains(SeriesTexts.MenuShow) && headers.Contains(SeriesTexts.MenuDismiss) && headers.Contains(SeriesTexts.MenuAddTo),
            $"Bearbeiten ▸ {string.Join(" · ", headers)}");
        var search = menu.Items.OfType<MenuItem>().First(i => (string)i.Header == "Suchen");
        await PhotoContextMenuBuilder.FillSubmenuAsync(search).ConfigureAwait(true);
        var searchHeaders = search.Items.OfType<MenuItem>().Select(i => (string)i.Header).ToList();
        Check(searchHeaders.Contains(SeriesTexts.SearchSameSeries), $"Suchen ▸ {string.Join(" · ", searchHeaders)}");
        var same = await actions.SameSeriesAsync(fileId, item.Name).ConfigureAwait(true);
        Check(same is { FileIds.Count: 3 }, $"Gleiche Serie: {same?.FileIds.Count} Fotos");
    }
}
