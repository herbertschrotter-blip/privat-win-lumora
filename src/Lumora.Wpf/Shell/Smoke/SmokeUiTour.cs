using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wpf.Ui.Appearance;
using Lumora.Gallery.Controls;
using Lumora.Gallery.ViewModels;
using Lumora.Gallery.Views;
using Lumora.Imaging.Series;
using Lumora.SeriesUi;
using Lumora.Services.Database;
using Lumora.Services.Messaging;
using Lumora.Settings;

namespace Lumora.Shell.Smoke;

/// <summary>
/// Bildschirmfotos und Scroll-Messung der Serien-Oberfläche an einem VORHANDENEN Katalog (ADR-0078 Stufe 2 Teil B; nur für die
/// Abnahme, ohne Umgebungsvariable passiert nichts): <c>LUMORA_UI_TOUR=series</c> zusammen mit <c>LUMORA_APPDATA</c> (eigener
/// Datenordner mit einer KOPIE des Katalogs), <c>LUMORA_SMOKE_SHOTS</c> (Ablage der Bilder und der Messung, nie im Repo) und
/// optional <c>LUMORA_SMOKE_EXIT=1</c>. Liest nur — außer „gesehen“ beim Öffnen einer Serie im kopierten Katalog; keine
/// Datei-Operation, kein Download. Protokoll und Messdatei nennen nur Zahlen, nie Ordner- oder Dateinamen.
/// </summary>
internal static partial class SmokeUiTour
{
    public const string Variable = "LUMORA_UI_TOUR";

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(300);

    /// <summary><c>series</c> (Stufe 2 Teil B) oder <c>stage3</c> (Stufe 3 Teil B: Fenster mit DNG-Serie, Probe-Vorschau, Einstellungen, Stapel).</summary>
    public static bool IsRequested => IsSeriesTour || IsStage3Tour;

    private static bool IsSeriesTour => string.Equals(Environment.GetEnvironmentVariable(Variable), "series", StringComparison.OrdinalIgnoreCase);

    private static bool IsStage3Tour => string.Equals(Environment.GetEnvironmentVariable(Variable), "stage3", StringComparison.OrdinalIgnoreCase);

    public static Task RunAsync(IServiceProvider services, INavigationService navigation, ILogger logger, string shots)
        => IsStage3Tour ? RunStage3Async(services, navigation, logger, shots) : RunSeriesAsync(services, navigation, logger, shots);

    private static async Task RunSeriesAsync(IServiceProvider services, INavigationService navigation, ILogger logger, string shots)
    {
        Directory.CreateDirectory(shots);
        var report = new StringBuilder();
        var gallery = services.GetRequiredService<GalleryViewModel>();
        var theme = services.GetRequiredService<IThemeService>();
        var series = services.GetRequiredService<ISeriesService>();
        var factory = services.GetRequiredService<ILibraryContextFactory>();
        var main = Application.Current.MainWindow!;
        main.WindowState = WindowState.Normal;
        main.Width = 1440;
        main.Height = 920;

        await theme.SetModeAsync(AppThemeMode.Light).ConfigureAwait(true);
        navigation.NavigateTo(NavigationTags.Gallery);
        await UntilAsync(() => gallery.HasLibrary && !gallery.HasPendingWork && gallery.Series is not null, "Galerie geladen").ConfigureAwait(true);
        gallery.ViewMode = Gallery.ListView.GalleryViewMode.Grid; // Kacheln (die Kopie kann eine andere Ansicht gemerkt haben)
        gallery.TileSize = 170; // mehrere Kacheln je Zeile für die Bilder
        await SettleAsync(gallery).ConfigureAwait(true);
        var view = gallery.Series!;

        // Erkennung einmal durchlaufen lassen (eine ältere Katalog-Kopie hat noch keine Serien) — nur Zahlen ins Protokoll
        var detect = Stopwatch.StartNew();
        var pass = await services.GetRequiredService<ISeriesIndexService>().RunPassAsync().ConfigureAwait(true);
        report.AppendLine(Inv($"Erkennung: {pass.Folders} Ordner, {pass.Photos} Fotos, {pass.SeriesChanged} Serien geändert, {pass.ExistingResults} vorhandene Ergebnisse in {detect.Elapsed.TotalSeconds:0} s"));
        await gallery.ReloadCommand.ExecuteAsync(null).ConfigureAwait(true);
        var libraryId = gallery.ScopeLibraryIdsForSmoke[0];

        // ---- Messung: Seitenabfrage mit/ohne „Quellen einklappen“, Marken je Seite, Scrollen mit/ohne Rahmen ----------------
        gallery.PageSize = 500;
        await SettleAsync(gallery).ConfigureAwait(true);
        var pageLoad = new Dictionary<bool, List<double>> { [false] = [], [true] = [] };
        foreach (var collapse in new[] { false, true, false, true, false, true })
        {
            view.CollapseSources = collapse;
            await gallery.ReloadCommand.ExecuteAsync(null).ConfigureAwait(true);
            await SettleAsync(gallery).ConfigureAwait(true);
            pageLoad[collapse].Add(gallery.LastPageLoadMs);
        }

        view.CollapseSources = true;
        var ids = gallery.CurrentPage.Select(i => i.Id).ToList();
        var marksMs = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            var sw = Stopwatch.StartNew();
            await series.GetMarksAsync(ids).ConfigureAwait(true);
            marksMs.Add(sw.Elapsed.TotalMilliseconds);
        }

        report.AppendLine(Inv($"Seite 1 der ganzen Bibliothek ({ids.Count} Dateien): Seitenabfrage ohne Einklappen Median {Median(pageLoad[false]):0.0} ms, mit Einklappen {Median(pageLoad[true]):0.0} ms"));
        report.AppendLine(Inv($"Serien je Seite (GetMarksAsync, 500 Dateien): Median {Median(marksMs):0.0} ms, max {marksMs.Max():0.0} ms"));

        // Scrollen: nur Serien-Fotos auf der Seite (jede Kachel mit Rahmen = ungünstigster Fall)
        view.SetFilter(new Gallery.Data.GallerySeriesFilter(null, SeriesStateFilter.All, OneTilePerSeries: false));
        await gallery.ReloadCommand.ExecuteAsync(null).ConfigureAwait(true);
        await SettleAsync(gallery).ConfigureAwait(true);
        await UntilAsync(() => gallery.CurrentPage.Count(i => i.Thumbnail is not null) >= gallery.CurrentPage.Count * 0.95, "Vorschaubilder der Seite").ConfigureAwait(true);
        var framed = gallery.CurrentPage.Count(i => i.SeriesFrame != SeriesFrameKind.None);
        var withFrames = new List<(double Total, double Max)>();
        var without = new List<(double Total, double Max)>();
        var planner = services.GetService<Lumora.Services.Background.IBackgroundPlanner>();
        var wasPaused = planner?.AllPaused ?? true;
        planner?.SetAllPaused(true); // Hintergrund (Prüfsummen, Vorrat …) ruht während der Messung — weniger Rauschen
        await Task.Delay(2000).ConfigureAwait(true);
        await ScrollPassAsync(main).ConfigureAwait(true); // Aufwärmen
        for (var round = 0; round < 6; round++)
        {
            // abwechselnd zuerst mit bzw. ohne Rahmen
            foreach (var frames in round % 2 == 0 ? new[] { true, false } : new[] { false, true })
            {
                if (frames)
                {
                    await gallery.RefreshSeriesMarksAsync().ConfigureAwait(true);
                }
                else
                {
                    foreach (var item in gallery.CurrentPage)
                    {
                        item.ApplySeries(null, false, false);
                    }
                }

                await Idle().ConfigureAwait(true);
                (frames ? withFrames : without).Add(await ScrollPassAsync(main).ConfigureAwait(true));
            }
        }

        planner?.SetAllPaused(wasPaused);
        await gallery.RefreshSeriesMarksAsync().ConfigureAwait(true);
        report.AppendLine(Inv($"Scrollen durch {gallery.CurrentPage.Count} Kacheln ({framed} mit Rahmen), je Schritt eine halbe Fensterhöhe bis zum Rendern: ohne Rahmen Median {Median(without.Select(w => w.Total)):0} ms (längster Schritt {Median(without.Select(w => w.Max)):0.0} ms), mit Rahmen {Median(withFrames.Select(w => w.Total)):0} ms ({Median(withFrames.Select(w => w.Max)):0.0} ms)"));
        logger.LogInformation("UI-Rundgang Serien: {Report}", report.ToString().Replace(Environment.NewLine, " | ", StringComparison.Ordinal));

        // ---- Bildschirmfotos --------------------------------------------------------------------------------------------
        view.Reset();
        var folder = await BestFolderAsync(factory, gallery).ConfigureAwait(true);
        if (folder is { } f)
        {
            CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.Send(new FolderSelectedMessage(f.LibraryId, f.FolderId, false));
            await SettleAsync(gallery).ConfigureAwait(true);
            await UntilAsync(() => gallery.CurrentPage.Count(i => i.Thumbnail is not null) >= gallery.CurrentPage.Count * 0.9, "Vorschaubilder des Ordners").ConfigureAwait(true);
            await gallery.RefreshSeriesMarksAsync().ConfigureAwait(true);
            await Idle().ConfigureAwait(true);
            if (gallery.CurrentPage.FirstOrDefault(i => i.SeriesFrame != SeriesFrameKind.None) is { } framedItem && Find<GalleryListBox>(FindGallery(main)) is { } list)
            {
                list.ScrollIntoView(framedItem); // erste Serie dieses Ordners ins Bild
            }

            await Shot(main, Path.Combine(shots, "01-galerie-rahmen-hell.png"), toTop: false).ConfigureAwait(true);
            await theme.SetModeAsync(AppThemeMode.Dark).ConfigureAwait(true);
            await UntilAsync(() => ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark, "Dunkel").ConfigureAwait(true);
            await Shot(main, Path.Combine(shots, "02-galerie-rahmen-dunkel.png"), toTop: false).ConfigureAwait(true);
            await theme.SetModeAsync(AppThemeMode.Light).ConfigureAwait(true);
            await UntilAsync(() => ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Light, "Hell").ConfigureAwait(true);
        }

        // Flyout: hell und dunkel, 1440 px und schmaler (1100 px) — mit Lage im Fenster (Nachtrag 0.5.54)
        var dropDown = Find<SeriesFilterDropDown>(FindGallery(main));
        if (dropDown is not null)
        {
            foreach (var width in new[] { 1440.0, 1100.0 })
            {
                main.WindowState = WindowState.Normal; // ein maximiertes Fenster änderte seine Breite nicht
                main.Width = width;
                await SettleAsync(gallery).ConfigureAwait(true);
                foreach (var dark in new[] { false, true })
                {
                    await SetThemeAsync(theme, dark).ConfigureAwait(true);
                    dropDown.IsFlyoutOpen = true;
                    await Task.Delay(1500).ConfigureAwait(true);
                    await Idle().ConfigureAwait(true);
                    var name = Inv($"03-flyout-{(dark ? "dunkel" : "hell")}-{width:0}.png");
                    WindowCapture.TrySaveWithPopups(main, Path.Combine(shots, name), [dropDown.FlyoutContent!]);
                    report.AppendLine(Inv($"Flyout bei {main.ActualWidth:0} px {(dark ? "dunkel" : "hell")}: ") + FlyoutPlacement(main, dropDown.FlyoutContent!));
                    dropDown.IsFlyoutOpen = false;
                    await Idle().ConfigureAwait(true);
                }
            }

            main.Width = 1440;
            await SetThemeAsync(theme, dark: false).ConfigureAwait(true);
            await SettleAsync(gallery).ConfigureAwait(true);
        }

        // Eine Kachel je Serie (ganze Bibliothek, offen)
        CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.Send(new FolderSelectedMessage(libraryId, null, true));
        await SettleAsync(gallery).ConfigureAwait(true);
        view.SetFilter(new Gallery.Data.GallerySeriesFilter(null, SeriesStateFilter.Open, OneTilePerSeries: true));
        await gallery.ReloadCommand.ExecuteAsync(null).ConfigureAwait(true);
        await SettleAsync(gallery).ConfigureAwait(true);
        await UntilAsync(() => gallery.CurrentPage.Count(i => i.Thumbnail is not null) >= gallery.CurrentPage.Count * 0.9, "Vorschaubilder der Titelkacheln").ConfigureAwait(true);
        await gallery.RefreshSeriesMarksAsync().ConfigureAwait(true);
        await view.RefreshAsync().ConfigureAwait(true); // SetFilter lädt die Zahlen nicht — sonst bliebe „sichtbar für den Stapel“ auf dem alten Stand
        await Shot(main, Path.Combine(shots, "04-eine-kachel-je-serie-hell.png")).ConfigureAwait(true);
        var forStack = (await series.ListAsync(new SeriesQuery(new SeriesScope(libraryId), State: SeriesStateFilter.Open)).ConfigureAwait(true))
            .Count(s => s.CanQuickMerge && !s.IsMerged);
        report.AppendLine(Inv($"Eine Kachel je Serie (offen): {gallery.TotalCount} Titelkacheln; sichtbar für den Stapel: {view.VisibleCount} (Gegenprobe über die Liste: {forStack})"));

        // Serien-Leiste: erste Serie mit Ein-Klick
        var cover = gallery.CurrentPage.FirstOrDefault(i => i.CanQuickMergeSeries) ?? gallery.CurrentPage.FirstOrDefault(i => i.SeriesMark is not null);
        if (cover?.SeriesMark is { } mark)
        {
            await view.OpenSeriesAsync(mark.SeriesId).ConfigureAwait(true);
            await SettleAsync(gallery).ConfigureAwait(true);
            await UntilAsync(() => gallery.CurrentPage.Count(i => i.Thumbnail is not null) >= gallery.CurrentPage.Count * 0.9, "Vorschaubilder der Serie").ConfigureAwait(true);
            await gallery.RefreshSeriesMarksAsync().ConfigureAwait(true);
            await Shot(main, Path.Combine(shots, "05-serien-leiste-hell.png")).ConfigureAwait(true);
            await theme.SetModeAsync(AppThemeMode.Dark).ConfigureAwait(true);
            await UntilAsync(() => ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark, "Dunkel").ConfigureAwait(true);
            await Shot(main, Path.Combine(shots, "06-serien-leiste-dunkel.png")).ConfigureAwait(true);
            await theme.SetModeAsync(AppThemeMode.Light).ConfigureAwait(true);
            await view.CloseSeriesCommand.ExecuteAsync(null).ConfigureAwait(true);
            await SettleAsync(gallery).ConfigureAwait(true);
        }

        // Stapel-Dialog (nur geplant, nicht gerechnet)
        var visible = (await series.ListAsync(new SeriesQuery(new SeriesScope(libraryId), State: SeriesStateFilter.Open)).ConfigureAwait(true))
            .Where(s => s.CanQuickMerge).Select(s => s.Id).ToList();
        if (visible.Count > 0)
        {
            var batchVm = new SeriesBatchDialogViewModel(services.GetRequiredService<ISeriesBatchMerge>(), visible);
            var window = new SeriesBatchDialogWindow(batchVm) { Owner = main };
            window.Show();
            await UntilAsync(() => batchVm.IsLoaded, "Stapel geplant").ConfigureAwait(true);
            await Shot(window, Path.Combine(shots, "07-stapel-hell.png")).ConfigureAwait(true);
            report.AppendLine(Inv($"Stapel: {batchVm.Title} · {batchVm.Groups.Count} Gruppen · {batchVm.EstimateText}"));
            batchVm.CancelCommand.Execute(null);
            window.Close();
        }

        // Einstellungen › Zusammenfügen › Serien
        view.Reset();
        navigation.NavigateTo(NavigationTags.SettingsMerge);
        var settings = services.GetRequiredService<SeriesSettingsViewModel>();
        await UntilAsync(() => settings.IsLoaded && !settings.StateText.StartsWith("wird", StringComparison.Ordinal), "Einstellungen › Serien").ConfigureAwait(true);
        await Task.Delay(800).ConfigureAwait(true);
        if (FindByAutomationId(main, "SettingsSeriesCard") is { } card)
        {
            card.BringIntoView();
        }

        await Shot(main, Path.Combine(shots, "08-einstellungen-serien-hell.png")).ConfigureAwait(true);
        report.AppendLine("Einstellungen › Serien: " + settings.StateText);
        navigation.NavigateTo(NavigationTags.Gallery);

        await File.WriteAllTextAsync(Path.Combine(shots, "messung.txt"), report.ToString()).ConfigureAwait(true);
        logger.LogInformation("UI-Rundgang Serien: fertig ({Count} Zeilen Messung)", report.ToString().Split(Environment.NewLine).Length);
    }

    /// <summary>Ordner mit den meisten verschiedenen Arten und Serien (für das Bild mit Rahmen) — nur Ids, keine Namen.</summary>
    private static Task<(int LibraryId, int FolderId)?> BestFolderAsync(ILibraryContextFactory factory, GalleryViewModel gallery) => Task.Run<(int, int)?>(() =>
    {
        using var connection = factory.OpenSqliteConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT s.LibraryId, s.FolderId FROM PhotoSeries s
            WHERE {SeriesSql.Offered("s")} AND s.ItemCount BETWEEN 3 AND 40
            GROUP BY s.LibraryId, s.FolderId
            HAVING (SELECT COUNT(*) FROM Files f WHERE f.FolderId = s.FolderId) BETWEEN 30 AND 300
            ORDER BY COUNT(DISTINCT s.Kind) DESC, COUNT(*) DESC LIMIT 1;
            """;
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetInt32(0), r.GetInt32(1)) : null;
    });

    /// <summary>Ein Durchgang von oben nach unten: je halbe Fensterhöhe scrollen und bis zum Rendern warten.</summary>
    private static async Task<(double Total, double Max)> ScrollPassAsync(Window main)
    {
        var list = Find<GalleryListBox>(FindGallery(main));
        var viewer = Find<ScrollViewer>(list);
        if (viewer is null)
        {
            return (0, 0);
        }

        viewer.ScrollToTop();
        await Idle().ConfigureAwait(true);
        var total = Stopwatch.StartNew();
        var max = 0.0;
        var step = Math.Max(50, viewer.ViewportHeight / 2);
        for (var offset = step; offset <= viewer.ScrollableHeight + step; offset += step)
        {
            var sw = Stopwatch.StartNew();
            viewer.ScrollToVerticalOffset(offset);
            await Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            max = Math.Max(max, sw.Elapsed.TotalMilliseconds);
        }

        return (total.Elapsed.TotalMilliseconds, max);
    }

    private static async Task Shot(Window window, string path, bool toTop = true)
    {
        if (toTop && Find<ScrollViewer>(Find<GalleryListBox>(FindGallery(window))) is { } viewer)
        {
            viewer.ScrollToTop(); // Bilder immer vom Anfang der Seite
        }

        await Task.Delay(700).ConfigureAwait(true);
        await Idle().ConfigureAwait(true);
        WindowCapture.TrySave(window, path);
    }

    private static async Task SetThemeAsync(IThemeService theme, bool dark)
    {
        await theme.SetModeAsync(dark ? AppThemeMode.Dark : AppThemeMode.Light).ConfigureAwait(true);
        var wanted = dark ? ApplicationTheme.Dark : ApplicationTheme.Light;
        await UntilAsync(() => ApplicationThemeManager.GetAppTheme() == wanted, dark ? "Dunkel" : "Hell").ConfigureAwait(true);
    }

    /// <summary>Lage des Flyouts im Fenster (nur Zahlen): linker und rechter Rand in DIP, ganz im Fenster ja/nein.</summary>
    private static string FlyoutPlacement(Window main, FrameworkElement content)
    {
        if (PresentationSource.FromVisual(content)?.RootVisual is not FrameworkElement root || !root.IsVisible)
        {
            return "nicht offen";
        }

        var dpi = VisualTreeHelper.GetDpi(main);
        var origin = main.PointToScreen(new Point(0, 0));
        var left = (root.PointToScreen(new Point(0, 0)).X - origin.X) / dpi.DpiScaleX;
        var right = left + root.ActualWidth;
        var inside = left >= 0 && right <= main.ActualWidth;
        return Inv($"links {left:0} · rechts {right:0} von {main.ActualWidth:0} DIP · ganz im Fenster: {(inside ? "ja" : "nein")}");
    }

    private static async Task SettleAsync(GalleryViewModel gallery)
    {
        await Task.Delay(500).ConfigureAwait(true);
        await UntilAsync(() => !gallery.HasPendingWork, "Galerie ruhig").ConfigureAwait(true);
        await Task.Delay(300).ConfigureAwait(true);
    }

    private static Task Idle() => Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle).Task;

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("UI-Rundgang: " + what);
            }

            await Task.Delay(150).ConfigureAwait(true);
        }
    }

    private static GalleryView? FindGallery(DependencyObject root)
        => Enumerate(root).OfType<GalleryView>().FirstOrDefault(v => v.IsVisible);

    private static T? Find<T>(DependencyObject? root)
        where T : DependencyObject
        => root is null ? null : Enumerate(root).OfType<T>().FirstOrDefault();

    private static FrameworkElement? FindByAutomationId(DependencyObject root, string id)
        => Enumerate(root).OfType<FrameworkElement>().FirstOrDefault(e => AutomationProperties.GetAutomationId(e) == id);

    private static IEnumerable<DependencyObject> Enumerate(DependencyObject root)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            yield return current;
            for (var i = VisualTreeHelper.GetChildrenCount(current) - 1; i >= 0; i--)
            {
                stack.Push(VisualTreeHelper.GetChild(current, i));
            }
        }
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted.Count == 0 ? 0 : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
    }

    private static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
