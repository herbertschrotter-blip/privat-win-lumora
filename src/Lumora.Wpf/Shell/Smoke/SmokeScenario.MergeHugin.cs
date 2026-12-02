using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using Wpf.Ui.Appearance;
using Lumora.Imaging.Merge;
using Lumora.Merge;
using Lumora.Services.Messaging;
using Lumora.Services.ModelPackages;
using Lumora.Services.Scanning;
using Lumora.Settings;

namespace Lumora.Shell.Smoke;

/// <summary>
/// Rauchtest-Schritt „Zusammenfügen mit Hugin“ (ADR-0078 Stufe 3 Teil C): drei überlappende Ausschnitte der gezeichneten Szene als JPEG mit
/// Brennweite KB im EXIF (schmaler Bildwinkel — die Ausschnitte sind eben verschoben) einlesen, Fenster öffnen. Ohne Hugin (Normalfall des
/// Rauchtests): „Mit Hugin rechnen“ ausgegraut mit Grund und Verweis auf Modelle &amp; Daten, Einstellungen › Zusammenfügen „nicht geladen“,
/// Modelle &amp; Daten führt Hugin unter „Programme“ (nicht geladen). Mit Hugin (<c>LUMORA_HUGIN_DIR</c> bzw. Paket im AppData des Laufs):
/// wählen → neue Vorschau-Sitzung mit Hugin → speichern → Fertig-Ansicht „Werkzeug Hugin 2026.0.0“, Rezept, Rückgängig. Danach aufgeräumt und
/// die Vorauswahl des Werkzeugs wie vorher.
/// </summary>
internal sealed partial class SmokeScenario
{
    private int _mergeHuginCataloged;

    private string MergeHuginDir => Path.Combine(_root, "Smoke-Zusammenfuegen-Hugin");

    private async Task MergeHuginAsync()
    {
        Check(_mergeActions?.Service is not null && _mergeWindows is not null && _smokeBin is not null && _mergeSettings is not null,
            "Zusammenfügen mit Hugin: Dienst, Fenster, Einstellungen und Test-Papierkorb registriert");
        if (Directory.Exists(MergeHuginDir))
        {
            Directory.Delete(MergeHuginDir, recursive: true);
        }

        var themeBefore = _theme.Mode;
        var service = _mergeActions!.Service!;
        var settingsBefore = await service.LoadSettingsAsync().ConfigureAwait(true);
        _smokeBin!.TestMode = true;
        try
        {
            await MergeHuginCoreAsync(service).ConfigureAwait(true);
        }
        finally
        {
            _mergeWindows!.Current?.Close();
            await service.RememberToolAsync(settingsBefore.Tool).ConfigureAwait(true);
            _messenger.Send(new FolderSelectedMessage(_libraryId, null, true));
            var folderId = await DbScalarAsync<long>("SELECT COALESCE((SELECT Id FROM Folders WHERE Path = $p), 0)", ("$p", MergeHuginDir)).ConfigureAwait(true);
            if (folderId > 0)
            {
                await _fileOps.RecycleFolderAsync((int)folderId).ConfigureAwait(true);
            }

            _smokeBin.TestMode = false;
            _smokeBin.Clear();
            var left = await DbScalarAsync<long>("SELECT COUNT(*) FROM Files WHERE Name LIKE 'zusammen-hugin-%'").ConfigureAwait(true);
            var restored = await service.LoadSettingsAsync().ConfigureAwait(true);
            Check(left == 0 && !Directory.Exists(MergeHuginDir) && restored.Tool == settingsBefore.Tool,
                $"Aufgeräumt: Ordner weg, keine Katalogzeile mehr ({left}), Werkzeug wie vorher ({restored.Tool})");
            _mediaCount -= _mergeHuginCataloged;
            _mergeHuginCataloged = 0;
            await _theme.SetModeAsync(themeBefore).ConfigureAwait(true);
            _navigation.NavigateTo(NavigationTags.Gallery);
        }
    }

    private async Task MergeHuginCoreAsync(IMergeService service)
    {
        // (1) Material: drei Ausschnitte als JPEG mit Brennweite KB 200 mm (≈ 10° Bildwinkel) im EXIF
        Directory.CreateDirectory(MergeHuginDir);
        var views = RenderOverlappingViews(3);
        var time = DateTime.Now.AddHours(-3);
        var paths = new string[3];
        for (var i = 0; i < 3; i++)
        {
            paths[i] = Path.Combine(MergeHuginDir, $"zusammen-hugin-{i + 1}.jpg");
            var metadata = new BitmapMetadata("jpg");
            metadata.SetQuery("/app1/ifd/exif/{ushort=41989}", (ushort)200);
            var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
            encoder.Frames.Add(BitmapFrame.Create(views[i], null, metadata, null));
            using (var stream = File.Create(paths[i]))
            {
                encoder.Save(stream);
            }

            File.SetLastWriteTimeUtc(paths[i], time.AddSeconds(i * 3).ToUniversalTime());
        }

        _lastScan = null;
        await _library.RunSmokeScanAsync(_root).ConfigureAwait(true);
        Check(_lastScan is { Mode: ScanMode.Incremental, Added: 3 }, $"Eingelesen: 3 JPEG (Added={_lastScan?.Added})");
        _mediaCount += 3;
        _mergeHuginCataloged = 3;
        var ids = new int[3];
        for (var i = 0; i < 3; i++)
        {
            ids[i] = await DbScalarAsync<int>("SELECT Id FROM Files WHERE LibraryId = $lib AND Name = $n", ("$lib", _libraryId), ("$n", Path.GetFileName(paths[i]))).ConfigureAwait(true);
        }

        // (2) Fenster aus der Galerie (hell)
        var folderId = await FolderIdAsync(MergeHuginDir).ConfigureAwait(true);
        _navigation.NavigateTo(NavigationTags.Gallery);
        _messenger.Send(new FolderSelectedMessage(_libraryId, folderId, false));
        await WaitUntilAsync(() => !_gallery.IsLoading && ids.All(id => PageItem(id) is not null), ShortWait, "drei JPEG in der Galerie").ConfigureAwait(true);
        await _theme.SetModeAsync(AppThemeMode.Light).ConfigureAwait(true);
        await WaitUntilAsync(() => ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Light, ShortWait, "Theme Hell").ConfigureAwait(true);
        await _gallery.MergeFromMenuAsync(PageItem(ids[0])!, ids).ConfigureAwait(true);
        await WaitUntilAsync(() => _mergeWindows!.Current is { IsLoaded: true }, ShortWait, "Fenster „Zusammenfügen“ offen").ConfigureAwait(true);
        var window = _mergeWindows!.Current!;
        var vm = window.ViewModel;
        await WaitForMergePreviewAsync(vm, "Vorschau der eigenen Kette").ConfigureAwait(true);
        var status = await service.GetHuginStatusAsync().ConfigureAwait(true);

        if (!status.IsReady)
        {
            // (3a) ohne Hugin: ausgegraut mit Grund und Verweis
            Check(!vm.CanUseHugin && !vm.UseHugin && vm.ShowHuginLink && vm.HuginHint.Contains("Modelle & Daten", StringComparison.Ordinal),
                $"„Mit Hugin rechnen“ ausgegraut: „{vm.HuginHint}“ (Verweis {(vm.ShowHuginLink ? "da" : "fehlt")})");
            Check(vm.Preview is { Tool: MergeTool.Lumora } && vm.Projections.All(p => p.IsAvailable), "Gerechnet hat die eigene Kette; alle Aufnahmearten wählbar");
            await Task.Delay(300).ConfigureAwait(true);
            await SnapshotAsync("41-zusammenfuegen-hugin-ausgegraut-hell", window).ConfigureAwait(true);
            window.Close();
            await WaitUntilAsync(() => _mergeWindows.Current is null, ShortWait, "Fenster geschlossen").ConfigureAwait(true);

            // Einstellungen › Zusammenfügen und Modelle & Daten
            await _mergeSettings!.RefreshAsync().ConfigureAwait(true);
            await WaitUntilAsync(() => _mergeSettings.HuginReady is not null, ShortWait, "Hugin-Zustand in den Einstellungen").ConfigureAwait(true);
            Check(_mergeSettings.HuginState == "nicht geladen" && _mergeSettings.HuginDetail.Contains("Modelle & Daten", StringComparison.Ordinal) && _mergeSettings.ToolLumora,
                $"Einstellungen › Zusammenfügen: Hugin „{_mergeSettings.HuginState}“ ({_mergeSettings.HuginDetail}), Werkzeug {(_mergeSettings.ToolLumora ? "Lumora" : "Hugin")}");
            if (_modelPackages is { } packages)
            {
                await packages.RefreshAsync().ConfigureAwait(true);
                var row = packages.ProgramItems.FirstOrDefault(i => i.Id == HuginPackage.Id);
                Check(row is { StateText: "nicht geladen", CanLoad: true } && row.LicenseText.Contains("GPL", StringComparison.Ordinal) && row.VersionText == "Version 2026.0.0",
                    $"Modelle & Daten › Programme: {row?.Name} {row?.VersionText} „{row?.StateText}“, Lizenz {row?.LicenseText}");
            }

            _logger.LogInformation("Rauchtest   Zusammenfügen mit Hugin: ohne Hugin ausgegraut, Einstellungen und Modelle & Daten zeigen den Zustand");
            return;
        }

        // (3b) mit Hugin: wählen → neue Vorschau-Sitzung mit Hugin
        Check(vm.CanUseHugin && vm.HuginText.EndsWith(status.DisplayName, StringComparison.Ordinal), $"„{vm.HuginText}“ wählbar");
        vm.UseHugin = true;
        await WaitUntilAsync(() => vm.Preview is { Tool: MergeTool.Hugin } || vm.Notes.Any(n => n.Kind == MergeNoteKind.Error), TimeSpan.FromMinutes(5), "Vorschau mit Hugin").ConfigureAwait(true);
        await WaitForMergePreviewAsync(vm, "Vorschau mit Hugin fertig").ConfigureAwait(true);
        Check(vm.Preview is { Tool: MergeTool.Hugin, CanSave: true }, $"Vorschau mit Hugin: {vm.StageLabel} · {string.Join(" ", vm.Preview?.Quality.Problems.Select(p => p.Text) ?? [])}{string.Join(" | ", vm.Notes.Select(n => n.Text))}");
        Check(!vm.Projections.Single(p => p.Projection == Lumora.Domain.Enums.PanoramaProjection.ShiftOnly).IsAvailable, "„Nur verschieben“ mit Hugin gesperrt");
        await Task.Delay(300).ConfigureAwait(true);
        await SnapshotAsync("41-zusammenfuegen-hugin-vorschau-hell", window).ConfigureAwait(true);

        await vm.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
        Check(vm.IsDone && vm.ResultFileId > 0 && vm.DoneRows.Any(r => r.Label == "Werkzeug" && r.Value == status.DisplayName),
            $"Gespeichert mit Hugin: {string.Join(", ", vm.DoneRows.Select(r => r.Label + "=" + r.Value))}");
        await _theme.SetModeAsync(AppThemeMode.Dark).ConfigureAwait(true);
        await WaitUntilAsync(() => ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark, ShortWait, "Theme Dunkel").ConfigureAwait(true);
        await SnapshotAsync("42-zusammenfuegen-hugin-fertig-dunkel", window).ConfigureAwait(true);
        var resultId = vm.ResultFileId;
        var tools = await DbScalarAsync<string>("SELECT Tools FROM MergedPhotos WHERE FileId = $r", ("$r", resultId)).ConfigureAwait(true);
        var recipe = MergeRecipe.FromJson(await DbScalarAsync<string>("SELECT RecipeJson FROM MergedPhotos WHERE FileId = $r", ("$r", resultId)).ConfigureAwait(true));
        var batchId = await DbScalarAsync<int>("SELECT COALESCE((SELECT BatchId FROM MergedPhotos WHERE FileId = $r), 0)", ("$r", resultId)).ConfigureAwait(true);
        Check(tools == "merge:panorama+hugin" && recipe is { Tool: MergeTool.Hugin, Alignment.Hugin: not null }, $"Katalog: {tools}, Rezept Werkzeug {recipe?.Tool} {recipe?.ToolVersion}");
        window.Close();
        await WaitUntilAsync(() => _mergeWindows.Current is null, ShortWait, "Fenster geschlossen").ConfigureAwait(true);
        var undo = await _fileOps.UndoBatchAsync(batchId).ConfigureAwait(true);
        Check(undo is { Succeeded: 1 } && paths.All(File.Exists), "Rückgängig: Ergebnis im Papierkorb, Einzelbilder bleiben");
        _logger.LogInformation("Rauchtest   Zusammenfügen mit Hugin: Ergebnis {Result} mit Hugin gerechnet und rückgängig gemacht", resultId);
    }
}
