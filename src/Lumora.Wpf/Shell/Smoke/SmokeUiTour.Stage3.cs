using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Lumora.Gallery.ViewModels;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Series;
using Lumora.Merge;
using Lumora.SeriesUi;
using Lumora.Services.Database;
using Lumora.Services.Messaging;
using Lumora.Settings;

namespace Lumora.Shell.Smoke;

/// <summary>
/// UI-Rundgang Stufe 3 Teil B (<c>LUMORA_UI_TOUR=stage3</c>, ADR-0078 Nachtrag 0.5.57): Bildschirmfotos an einer KOPIE des Katalogs — Serien-Leiste
/// mit Probe-Vorschau einer DNG-Drohnen-Serie, Fenster „Zusammenfügen“ mit derselben Serie (Quelle, Größe, Format; nur Vorschau, nie
/// gespeichert), Einstellungen › Zusammenfügen, Stapel-Dialog (nur geplant) — je hell und dunkel — und eine Scroll-Messung der geöffneten
/// Serie mit und ohne Probe-Vorschau. Liest die Fotos nur (Vorschau im Temp-Ordner des Kopie-Datenordners); keine Datei-Operation, kein
/// Speichern, kein Download. Protokoll und Messdatei nennen nur Zahlen.
/// </summary>
internal static partial class SmokeUiTour
{
    private static async Task RunStage3Async(IServiceProvider services, INavigationService navigation, ILogger logger, string shots)
    {
        Directory.CreateDirectory(shots);
        var report = new StringBuilder();
        var gallery = services.GetRequiredService<GalleryViewModel>();
        var theme = services.GetRequiredService<IThemeService>();
        var series = services.GetRequiredService<ISeriesService>();
        var factory = services.GetRequiredService<ILibraryContextFactory>();
        var windows = services.GetRequiredService<IMergeWindowService>();
        var merge = services.GetRequiredService<IMergeService>();
        var main = Application.Current.MainWindow!;
        main.WindowState = WindowState.Normal;
        main.Width = 1440;
        main.Height = 920;
        var settingsBefore = await merge.LoadSettingsAsync().ConfigureAwait(true);

        await SetThemeAsync(theme, dark: false).ConfigureAwait(true);
        navigation.NavigateTo(NavigationTags.Gallery);
        await UntilAsync(() => gallery.HasLibrary && !gallery.HasPendingWork && gallery.Series is not null, "Galerie geladen").ConfigureAwait(true);
        gallery.ViewMode = Gallery.ListView.GalleryViewMode.Grid;
        gallery.TileSize = 170;
        await SettleAsync(gallery).ConfigureAwait(true);
        var view = gallery.Series!;

        var detect = Stopwatch.StartNew();
        var pass = await services.GetRequiredService<ISeriesIndexService>().RunPassAsync().ConfigureAwait(true);
        report.AppendLine(Inv($"Erkennung: {pass.Folders} Ordner, {pass.Photos} Fotos, {pass.SeriesChanged} Serien geändert in {detect.Elapsed.TotalSeconds:0} s"));
        // Hintergrund (Prüfsummen, Vorrat …) ruht im Rundgang: er läse sonst stundenlang die Fotos der Kopie; die Probe-Vorschau braucht ihn nicht
        var planner = services.GetService<Lumora.Services.Background.IBackgroundPlanner>();
        var wasPaused = planner?.AllPaused ?? true;
        planner?.SetAllPaused(true);

        var target = await DngSeriesAsync(factory).ConfigureAwait(true);
        if (target is not { } chosen)
        {
            report.AppendLine("Keine offene Panorama-Serie nur aus lokalen DNG im Katalog — Rundgang ohne Fenster.");
            await File.WriteAllTextAsync(Path.Combine(shots, "messung.txt"), report.ToString()).ConfigureAwait(true);
            planner?.SetAllPaused(wasPaused);
            return;
        }

        var summary = await series.GetAsync(chosen.SeriesId).ConfigureAwait(true);
        report.AppendLine(Inv($"DNG-Serie: {chosen.Items} Fotos, Aufnahmeart {summary?.SuggestedProjection}, Sicherheit {summary?.Confidence:0.00}"));

        // ---- Serien-Leiste mit Probe-Vorschau --------------------------------------------------------------------------
        await view.OpenSeriesAsync(chosen.SeriesId).ConfigureAwait(true);
        await SettleAsync(gallery).ConfigureAwait(true);
        await UntilAsync(() => gallery.CurrentPage.Count(i => i.Thumbnail is not null) >= gallery.CurrentPage.Count * 0.95, "Vorschaubilder der Serie").ConfigureAwait(true);
        await gallery.RefreshSeriesMarksAsync().ConfigureAwait(true);
        var probeWatch = Stopwatch.StartNew();
        await UntilAsync(() => view.ProbeState is SeriesProbeState.Ready or SeriesProbeState.Failed, "Probe-Vorschau").ConfigureAwait(true);
        if (view.ProbeState == SeriesProbeState.Failed && view.RetryProbeCommand.CanExecute(null))
        {
            // beim ersten Abruf fehlten die Vorschaubilder noch (sie entstehen beim Ansehen) — einmal neu
            report.AppendLine("Probe-Vorschau beim ersten Abruf: " + view.ProbeText);
            await view.RetryProbeCommand.ExecuteAsync(null).ConfigureAwait(true);
            await UntilAsync(() => view.ProbeState is SeriesProbeState.Ready or SeriesProbeState.Failed, "Probe-Vorschau, zweiter Abruf").ConfigureAwait(true);
        }

        report.AppendLine(Inv($"Probe-Vorschau: {view.ProbeState} nach {probeWatch.Elapsed.TotalSeconds:0.0} s · {view.ProbeText} · Bild {view.ProbeImage?.PixelWidth ?? 0} × {view.ProbeImage?.PixelHeight ?? 0}"));
        await Shot(main, Path.Combine(shots, "01-serien-leiste-probe-hell.png")).ConfigureAwait(true);
        await SetThemeAsync(theme, dark: true).ConfigureAwait(true);
        await Shot(main, Path.Combine(shots, "02-serien-leiste-probe-dunkel.png")).ConfigureAwait(true);
        await SetThemeAsync(theme, dark: false).ConfigureAwait(true);

        // Scrollen der geöffneten Serie mit und ohne Probe-Vorschau in der Leiste (größere Kacheln, damit die Seite scrollt)
        gallery.TileSize = 320;
        await SettleAsync(gallery).ConfigureAwait(true);
        await Task.Delay(1500).ConfigureAwait(true);
        await ScrollPassAsync(main).ConfigureAwait(true);
        var withProbe = new List<(double Total, double Max)>();
        var withoutProbe = new List<(double Total, double Max)>();
        for (var round = 0; round < 6; round++)
        {
            foreach (var shown in round % 2 == 0 ? new[] { true, false } : new[] { false, true })
            {
                view.ShowsProbe = shown;
                await Idle().ConfigureAwait(true);
                (shown ? withProbe : withoutProbe).Add(await ScrollPassAsync(main).ConfigureAwait(true));
            }
        }

        view.ShowsProbe = true;
        report.AppendLine(Inv($"Scrollen der geöffneten Serie ({gallery.CurrentPage.Count} Kacheln à 320 px, je halbe Fensterhöhe bis zum Rendern, 6 Durchgänge abwechselnd): ohne Probe-Vorschau Median {Median(withoutProbe.Select(w => w.Total)):0} ms (längster Schritt {Median(withoutProbe.Select(w => w.Max)):0.0} ms), mit {Median(withProbe.Select(w => w.Total)):0} ms ({Median(withProbe.Select(w => w.Max)):0.0} ms)"));
        gallery.TileSize = 170;
        await SettleAsync(gallery).ConfigureAwait(true);

        // ---- Fenster „Zusammenfügen“ mit der DNG-Serie (Ein-Klick; nur Vorschau) ---------------------------------------
        if (view.CanQuickMerge)
        {
            await view.QuickMergeCommand.ExecuteAsync(null).ConfigureAwait(true);
            await UntilAsync(() => windows.Current is { IsLoaded: true }, "Fenster offen").ConfigureAwait(true);
            var window = windows.Current!;
            window.WindowState = WindowState.Normal;
            window.Width = 1440;
            window.Height = 900;
            var vm = window.ViewModel;
            var previewWatch = Stopwatch.StartNew();
            await UntilAsync(() => !vm.IsComputing && (vm.Preview is not null || vm.IsLocked || vm.Notes.Any(n => n.Kind == MergeNoteKind.Error)), "Vorschau der DNG-Serie").ConfigureAwait(true);
            report.AppendLine(Inv($"Fenster: Vorschau in {previewWatch.Elapsed.TotalSeconds:0} s · {vm.StageLabel} · Quelle „{vm.SourceSentence}“ · {string.Join(" | ", vm.SourceHints)}"));
            report.AppendLine("Größen: " + string.Join(" | ", vm.Sizes.Select(s => $"{s.Title}{(s.IsSelected ? "*" : string.Empty)}{(s.IsAvailable ? string.Empty : " (aus)")}: {s.Detail}")));
            report.AppendLine("Schätzung: " + vm.EstimateText + " · " + vm.EstimateDetail);
            await Shot(window, Path.Combine(shots, "03-fenster-dng-quelle-hell.png")).ConfigureAwait(true);
            ScrollToTop(FindByAutomationId(window, "MergeFormat")); // Ausgabe, Größe und Lücken ins Bild

            vm.IsFormatTiff = true;
            await UntilAsync(() => vm.EstimateText.Contains("TIFF", StringComparison.Ordinal), "TIFF gewählt").ConfigureAwait(true);
            await Shot(window, Path.Combine(shots, "04-fenster-dng-groesse-tiff-hell.png")).ConfigureAwait(true);
            report.AppendLine("Größen bei TIFF: " + string.Join(" | ", vm.Sizes.Select(s => $"{s.Title}{(s.IsSelected ? "*" : string.Empty)}{(s.IsAvailable ? string.Empty : " (aus)")}: {s.Detail}")));
            await SetThemeAsync(theme, dark: true).ConfigureAwait(true);
            await Shot(window, Path.Combine(shots, "05-fenster-dng-groesse-tiff-dunkel.png")).ConfigureAwait(true);
            ScrollToTop(FindByAutomationId(window, "MergeSource"));

            await Shot(window, Path.Combine(shots, "06-fenster-dng-quelle-dunkel.png")).ConfigureAwait(true);
            await SetThemeAsync(theme, dark: false).ConfigureAwait(true);
            vm.DiscardCommand.Execute(null); // nie speichern
            await UntilAsync(() => windows.Current is null, "Fenster zu").ConfigureAwait(true);
        }
        else
        {
            report.AppendLine("Serie ohne Ein-Klick — Fenster übersprungen.");
        }

        await view.CloseSeriesCommand.ExecuteAsync(null).ConfigureAwait(true);
        await SettleAsync(gallery).ConfigureAwait(true);

        // ---- Stapel-Dialog (nur geplant) -----------------------------------------------------------------------------------
        var libraryId = gallery.ScopeLibraryIdsForSmoke[0];
        var open = (await series.ListAsync(new SeriesQuery(new SeriesScope(libraryId), State: SeriesStateFilter.Open)).ConfigureAwait(true))
            .Where(s => s.CanQuickMerge && !s.IsMerged).Select(s => s.Id).ToList();
        if (open.Count > 0)
        {
            foreach (var dark in new[] { false, true })
            {
                await SetThemeAsync(theme, dark).ConfigureAwait(true);
                var batchVm = new SeriesBatchDialogViewModel(services.GetRequiredService<ISeriesBatchMerge>(), open);
                var dialog = new SeriesBatchDialogWindow(batchVm) { Owner = main };
                dialog.Show();
                var planWatch = Stopwatch.StartNew();
                await UntilAsync(() => batchVm.IsLoaded, "Stapel geplant").ConfigureAwait(true);
                if (!dark)
                {
                    report.AppendLine(Inv($"Stapel: {batchVm.Title} · geplant in {planWatch.Elapsed.TotalSeconds:0.0} s · {batchVm.SourceText} · {batchVm.EstimateText}"));
                }

                await Shot(dialog, Path.Combine(shots, dark ? "08-stapel-dunkel.png" : "07-stapel-hell.png")).ConfigureAwait(true);
                batchVm.CancelCommand.Execute(null);
                dialog.Close();
            }
        }

        // ---- Einstellungen › Zusammenfügen --------------------------------------------------------------------------------
        await SetThemeAsync(theme, dark: false).ConfigureAwait(true);
        navigation.NavigateTo(NavigationTags.SettingsMerge);
        var mergeSettings = services.GetRequiredService<MergeSettingsViewModel>();
        await UntilAsync(() => mergeSettings.IsLoaded && mergeSettings.ToolState != "wird geprüft…", "Einstellungen › Zusammenfügen").ConfigureAwait(true);
        await Task.Delay(800).ConfigureAwait(true);
        ScrollToTop(FindByAutomationId(main, "SettingsMergeSource"));

        await Shot(main, Path.Combine(shots, "09-einstellungen-vorauswahl-hell.png")).ConfigureAwait(true);
        await SetThemeAsync(theme, dark: true).ConfigureAwait(true);
        await Shot(main, Path.Combine(shots, "10-einstellungen-vorauswahl-dunkel.png")).ConfigureAwait(true);
        ScrollToTop(FindByAutomationId(main, "SettingsMergeTool"), 160); // Rechen-Prozess und Raw-Bilderweiterung ganz im Bild

        await Shot(main, Path.Combine(shots, "11-einstellungen-werkzeuge-dunkel.png")).ConfigureAwait(true);
        await SetThemeAsync(theme, dark: false).ConfigureAwait(true);
        await Shot(main, Path.Combine(shots, "12-einstellungen-werkzeuge-hell.png")).ConfigureAwait(true);
        report.AppendLine($"Einstellungen: Rechen-Prozess {mergeSettings.ToolState}, Raw-Bilderweiterung {mergeSettings.RawCodecState}, Vorauswahl {mergeSettings.Source}/{mergeSettings.Format}/{mergeSettings.Size}");
        navigation.NavigateTo(NavigationTags.Gallery);

        // die Kopie bekommt die Vorauswahl von vorher zurück (das Fenster merkte TIFF)
        await merge.RememberChoicesAsync(settingsBefore.Source, settingsBefore.Format, settingsBefore.Size).ConfigureAwait(true);
        planner?.SetAllPaused(wasPaused);
        await File.WriteAllTextAsync(Path.Combine(shots, "messung.txt"), report.ToString()).ConfigureAwait(true);
        logger.LogInformation("UI-Rundgang Stufe 3: {Report}", report.ToString().Replace(Environment.NewLine, " | ", StringComparison.Ordinal));
    }

    /// <summary>Den nächsten umgebenden ScrollViewer so stellen, dass <paramref name="element"/> oben steht (mit <paramref name="margin"/> DIP darüber).</summary>
    private static void ScrollToTop(FrameworkElement? element, double margin = 40)
    {
        DependencyObject? current = element;
        while (current is not null && current is not ScrollViewer)
        {
            current = VisualTreeHelper.GetParent(current);
        }

        if (element is null || current is not ScrollViewer viewer || viewer.Content is not Visual content)
        {
            return;
        }

        var top = element.TransformToAncestor(content).Transform(new Point(0, 0)).Y;
        viewer.ScrollToVerticalOffset(Math.Max(0, top - margin));
        viewer.UpdateLayout();
    }

    /// <summary>Eine offene, angebotene Panorama-Serie nur aus vorhandenen DNG (Kugel 360° bevorzugt) — nur Ids und Zahlen.</summary>
    private static Task<(int SeriesId, int Items)?> DngSeriesAsync(ILibraryContextFactory factory) => Task.Run<(int, int)?>(() =>
    {
        using var connection = factory.OpenSqliteConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT s.Id, s.ItemCount FROM PhotoSeries s
            WHERE s.Kind = 1 AND {SeriesSql.Offered("s")} AND NOT {SeriesSql.Merged("s")} AND s.ItemCount >= 3
              AND NOT EXISTS (SELECT 1 FROM PhotoSeriesItems i JOIN Files f ON f.Id = i.FileId
                              WHERE i.SeriesId = s.Id AND i.Origin <> 2 AND (f.Extension <> '.dng' COLLATE NOCASE OR f.Missing = 1))
            ORDER BY (s.SuggestedProjection = 1) DESC, s.ItemCount DESC, s.Id LIMIT 20;
            """;
        var candidates = new List<(int, int)>();
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                candidates.Add((r.GetInt32(0), r.GetInt32(1)));
            }
        }

        // nur Serien, deren erstes Foto wirklich lokal liegt (Kopie des Katalogs — die Fotos selbst werden nur gelesen)
        foreach (var (id, items) in candidates)
        {
            using var path = connection.CreateCommand();
            path.CommandText = "SELECT d.Path, f.Name FROM PhotoSeriesItems i JOIN Files f ON f.Id = i.FileId JOIN Folders d ON d.Id = f.FolderId WHERE i.SeriesId = $s AND i.Origin <> 2 LIMIT 1;";
            path.Parameters.AddWithValue("$s", id);
            using var r = path.ExecuteReader();
            if (r.Read() && File.Exists(Path.Combine(r.GetString(0), r.GetString(1))))
            {
                return (id, items);
            }
        }

        return null;
    });
}
