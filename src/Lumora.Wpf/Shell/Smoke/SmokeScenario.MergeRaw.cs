using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using Wpf.Ui.Appearance;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Lightbox;
using Lumora.Merge;
using Lumora.Services.Messaging;
using Lumora.Services.Scanning;
using Lumora.Settings;

namespace Lumora.Shell.Smoke;

/// <summary>
/// Rauchtest-Schritt „Zusammenfügen aus RAW“ (ADR-0078 Stufe 3 Teil B, Punkt 18): drei überlappende Ausschnitte der gezeichneten Szene als
/// DNG (<see cref="SmokeDngWriter"/>, zur Laufzeit, keine externen Assets) samt JPEG-Geschwistern einlesen → JPEG-Fassungen wählen → Fenster:
/// Quelle Automatisch → RAW (eigene 16-bit-Entwicklung), Wechsel auf JPEG und zurück (je eine neue Vorschau-Sitzung), Ausgabe TIFF 16 bit,
/// Größen Voll/16K/8K (Bildschirmfoto hell) → speichern → Fertig-Ansicht mit Format, Bit und Quelle (dunkel) → TIFF neben dem ersten
/// Einzelbild, im Katalog verknüpft, Rezept mit RAW-Quellen → Lightbox-Info „Quelle“ und „Format“ → Rückgängig räumt alles weg. Die
/// Einstellungen „merge.source/format/size“ stehen danach wieder wie vorher.
/// </summary>
internal sealed partial class SmokeScenario
{
    private int _mergeRawCataloged;

    private string MergeRawDir => Path.Combine(_root, "Smoke-Zusammenfuegen-RAW");

    private async Task MergeRawAsync()
    {
        Check(_mergeActions?.Service is not null && _mergeWindows is not null && _smokeBin is not null, "Zusammenfügen aus RAW: Dienst, Fenster und Test-Papierkorb registriert");
        if (Directory.Exists(MergeRawDir))
        {
            Directory.Delete(MergeRawDir, recursive: true); // Rückstand eines abgebrochenen Laufs
        }

        var themeBefore = _theme.Mode;
        var service = _mergeActions!.Service!;
        var settingsBefore = await service.LoadSettingsAsync().ConfigureAwait(true);
        _smokeBin!.TestMode = true;
        try
        {
            await MergeRawCoreAsync(service).ConfigureAwait(true);
        }
        finally
        {
            _mergeWindows!.Current?.Close();
            if (Application.Current.Windows.OfType<LightboxWindow>().FirstOrDefault() is { } open)
            {
                open.ViewModel.CloseCommand.Execute(null);
                await WaitUntilAsync(() => !_lightbox.IsOpen, ShortWait, "Lightbox geschlossen").ConfigureAwait(true);
            }

            await service.RememberChoicesAsync(settingsBefore.Source, settingsBefore.Format, settingsBefore.Size).ConfigureAwait(true);
            _messenger.Send(new FolderSelectedMessage(_libraryId, null, true));
            var folderId = await DbScalarAsync<long>("SELECT COALESCE((SELECT Id FROM Folders WHERE Path = $p), 0)", ("$p", MergeRawDir)).ConfigureAwait(true);
            if (folderId > 0)
            {
                await _fileOps.RecycleFolderAsync((int)folderId).ConfigureAwait(true);
            }

            _smokeBin.TestMode = false;
            _smokeBin.Clear();
            var left = await DbScalarAsync<long>("SELECT COUNT(*) FROM Files WHERE Name LIKE 'zusammen-raw-%'").ConfigureAwait(true);
            var restored = await service.LoadSettingsAsync().ConfigureAwait(true);
            Check(left == 0 && !Directory.Exists(MergeRawDir) && restored.Source == settingsBefore.Source && restored.Format == settingsBefore.Format && restored.Size == settingsBefore.Size,
                $"Aufgeräumt: Ordner weg, keine Katalogzeile mehr ({left}), Vorauswahl wie vorher ({restored.Source}/{restored.Format}/{restored.Size})");
            _mediaCount -= _mergeRawCataloged;
            _mergeRawCataloged = 0;
            await _theme.SetModeAsync(themeBefore).ConfigureAwait(true);
            _navigation.NavigateTo(NavigationTags.Gallery);
        }
    }

    private async Task MergeRawCoreAsync(IMergeService service)
    {
        // (1) Material: drei überlappende Ausschnitte als DNG (16 bit, Bayer RGGB) und als JPEG daneben (gleicher Namensstamm = ein Foto)
        Directory.CreateDirectory(MergeRawDir);
        var views = RenderOverlappingViews(3);
        var time = DateTime.Now.AddHours(-2);
        var dngs = new string[3];
        var jpegs = new string[3];
        for (var i = 0; i < 3; i++)
        {
            var taken = time.AddSeconds(i * 3);
            dngs[i] = Path.Combine(MergeRawDir, $"zusammen-raw-{i + 1}.dng");
            SmokeDngWriter.Write(dngs[i], views[i], taken.ToString("yyyy:MM:dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
            jpegs[i] = Path.Combine(MergeRawDir, $"zusammen-raw-{i + 1}.jpg");
            var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
            encoder.Frames.Add(BitmapFrame.Create(views[i]));
            using (var stream = File.Create(jpegs[i]))
            {
                encoder.Save(stream);
            }

            File.SetLastWriteTimeUtc(dngs[i], taken.ToUniversalTime());
            File.SetLastWriteTimeUtc(jpegs[i], taken.ToUniversalTime());
        }

        var hashes = dngs.Concat(jpegs).Select(p => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))).ToList();
        _lastScan = null;
        await _library.RunSmokeScanAsync(_root).ConfigureAwait(true);
        Check(_lastScan is { Mode: ScanMode.Incremental, Added: 6 }, $"Eingelesen: 3 DNG + 3 JPEG (Added={_lastScan?.Added})");
        _mediaCount += 6;
        _mergeRawCataloged = 6;
        var jpegIds = new int[3];
        var dngIds = new int[3];
        for (var i = 0; i < 3; i++)
        {
            jpegIds[i] = await DbScalarAsync<int>("SELECT Id FROM Files WHERE LibraryId = $lib AND Name = $n", ("$lib", _libraryId), ("$n", Path.GetFileName(jpegs[i]))).ConfigureAwait(true);
            dngIds[i] = await DbScalarAsync<int>("SELECT Id FROM Files WHERE LibraryId = $lib AND Name = $n", ("$lib", _libraryId), ("$n", Path.GetFileName(dngs[i]))).ConfigureAwait(true);
        }

        // (2) Galerie: die drei JPEG wählen und „Zusammenfügen“ — die Analyse findet die DNG-Geschwister
        var folderId = await FolderIdAsync(MergeRawDir).ConfigureAwait(true);
        _navigation.NavigateTo(NavigationTags.Gallery);
        _messenger.Send(new FolderSelectedMessage(_libraryId, folderId, false));
        await WaitUntilAsync(() => !_gallery.IsLoading && jpegIds.All(id => PageItem(id) is not null), ShortWait, "drei JPEG in der Galerie").ConfigureAwait(true);
        await _theme.SetModeAsync(AppThemeMode.Light).ConfigureAwait(true);
        await WaitUntilAsync(() => ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Light, ShortWait, "Theme Hell").ConfigureAwait(true);
        await _gallery.MergeFromMenuAsync(PageItem(jpegIds[0])!, jpegIds).ConfigureAwait(true);
        await WaitUntilAsync(() => _mergeWindows!.Current is { IsLoaded: true }, ShortWait, "Fenster „Zusammenfügen“ offen").ConfigureAwait(true);
        var window = _mergeWindows!.Current!;
        var vm = window.ViewModel;

        // (3) Quelle Automatisch → RAW: alle drei Fotos haben ein unterstütztes DNG (eigene 16-bit-Entwicklung)
        await WaitForMergePreviewAsync(vm, "Vorschau aus RAW").ConfigureAwait(true);
        Check(vm.IsSourceAuto && vm.SourceChoiceMatters && vm.ResolvedRaw && vm.SourceSentence.StartsWith("Automatisch: RAW", StringComparison.Ordinal),
            $"Quelle: Automatisch → RAW („{vm.SourceSentence}“, Wahl {(vm.SourceChoiceMatters ? "frei" : "gesperrt")})");
        Check(vm.Preview is { RenderBits: 16, CanSave: true } && vm.Sources.Select(s => s.FileId).OrderBy(i => i).SequenceEqual(dngIds.OrderBy(i => i)),
            $"Vorschau speichert mit 16 bit, Filmstreifen = die DNG ({string.Join(",", vm.Sources.Select(s => s.Mark))}) · {vm.StageLabel}");
        Check(vm.SourceHints.Any(h => h.StartsWith("Gelesen: 3 × DNG", StringComparison.Ordinal)), $"Leseweg: {string.Join(" | ", vm.SourceHints)}");

        // (4) Wechsel auf JPEG und zurück: je eine neue Analyse und Vorschau-Sitzung
        vm.IsSourceJpeg = true;
        await WaitUntilAsync(() => vm.Sources.Count > 0 && vm.Sources.All(s => jpegIds.Contains(s.FileId)), ShortWait, "Filmstreifen mit den JPEG").ConfigureAwait(true);
        await WaitForMergePreviewAsync(vm, "Vorschau aus JPEG").ConfigureAwait(true);
        Check(vm.Preview is { RenderBits: 8 } && !vm.ResolvedRaw && vm.SourceSentence.StartsWith("JPEG gewählt", StringComparison.Ordinal),
            $"Quelle JPEG: 8 bit, „{vm.SourceSentence}“");
        vm.IsSourceRaw = true;
        await WaitUntilAsync(() => vm.Sources.Count > 0 && vm.Sources.All(s => dngIds.Contains(s.FileId)), ShortWait, "Filmstreifen wieder mit den DNG").ConfigureAwait(true);
        await WaitForMergePreviewAsync(vm, "Vorschau wieder aus RAW").ConfigureAwait(true);
        Check(vm.Preview is { RenderBits: 16 } && vm.ResolvedRaw && vm.IsSourceRaw, $"Quelle RAW: {vm.SourceSentence}");

        // (5) Ausgabe TIFF 16 bit, Größen Voll / 16K / 8K (das kleine Panorama: 16K und 8K = volle Auflösung, ausgegraut)
        vm.IsFormatTiff = true;
        await WaitUntilAsync(() => vm.TargetName.EndsWith(".tif", StringComparison.Ordinal) && vm.EstimateText.Contains("TIFF 16 bit", StringComparison.Ordinal), ShortWait, "Ausgabe TIFF").ConfigureAwait(true);
        Check(vm.Sizes.Count == 3 && vm.Sizes.Single(s => s.IsSelected).Size == MergeSize.Full && vm.Sizes.Where(s => s.Size != MergeSize.Full).All(s => !s.IsAvailable),
            $"Größen: {string.Join(" | ", vm.Sizes.Select(s => $"{s.Title}{(s.IsSelected ? "*" : string.Empty)}{(s.IsAvailable ? string.Empty : " (aus)")}: {s.Detail}"))}");
        Check(vm.TargetName == "zusammen-raw-1_panorama.tif", $"Ziel „{vm.TargetName}“, Schätzung {vm.EstimateText}");
        await Task.Delay(300).ConfigureAwait(true);
        await SnapshotAsync("38-zusammenfuegen-raw-tiff-hell", window).ConfigureAwait(true);

        // (6) Speichern → Fertig-Ansicht nennt Format, Bit und Quelle
        await vm.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
        Check(vm.IsDone && vm.ResultFileId > 0, $"Gespeichert: {string.Join(" | ", vm.Notes.Select(n => n.Text))}");
        Check(vm.DoneRows.Any(r => r.Label == "Format" && r.Value == "TIFF · 16 bit") && vm.DoneRows.Any(r => r.Label == "Quelle" && r.Value.StartsWith("RAW · 3 × DNG", StringComparison.Ordinal)),
            $"Fertig-Ansicht: {string.Join(", ", vm.DoneRows.Select(r => r.Label + "=" + r.Value))}");
        await _theme.SetModeAsync(AppThemeMode.Dark).ConfigureAwait(true);
        await WaitUntilAsync(() => ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark, ShortWait, "Theme Dunkel").ConfigureAwait(true);
        await SnapshotAsync("39-zusammenfuegen-raw-fertig-dunkel", window).ConfigureAwait(true);
        var resultId = vm.ResultFileId;
        var resultPath = Path.Combine(MergeRawDir, "zusammen-raw-1_panorama.tif");
        Check(File.Exists(resultPath) && IsTiff16(resultPath), "TIFF 16 bit neben dem ersten Einzelbild");
        Check(dngs.Concat(jpegs).Select(p => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))).SequenceEqual(hashes), "Einzelbilder (DNG und JPEG) Byte für Byte unverändert");
        var sources = await DbScalarAsync<long>("SELECT COUNT(*) FROM MergedPhotoSources WHERE ResultFileId = $r AND SourceFileId IN (" + string.Join(",", dngIds) + ")", ("$r", resultId)).ConfigureAwait(true);
        var batchId = await DbScalarAsync<int>("SELECT COALESCE((SELECT BatchId FROM MergedPhotos WHERE FileId = $r), 0)", ("$r", resultId)).ConfigureAwait(true);
        var extension = await DbScalarAsync<string>("SELECT Extension FROM Files WHERE Id = $r", ("$r", resultId)).ConfigureAwait(true);
        var recipeJson = await DbScalarAsync<string>("SELECT RecipeJson FROM MergedPhotos WHERE FileId = $r", ("$r", resultId)).ConfigureAwait(true);
        var recipe = MergeRecipe.FromJson(recipeJson);
        Check(sources == 3 && string.Equals(extension, ".tif", StringComparison.OrdinalIgnoreCase) && recipe is { Format: MergeOutputFormat.Tiff16, RawSources: 3, Bits: 16, Development: not null },
            $"Katalog: Ergebnis {resultId} ({extension}) mit {sources} DNG-Quellen verknüpft, Rezept {recipe?.Format}/{recipe?.RawSources} RAW/{recipe?.Bits} bit");
        window.Close();
        await WaitUntilAsync(() => _mergeWindows.Current is null, ShortWait, "Fenster geschlossen").ConfigureAwait(true);

        // (7) Lightbox-Info „Zusammengefügt“: Quelle RAW, Format und Bit
        await _theme.SetModeAsync(AppThemeMode.Light).ConfigureAwait(true);
        _messenger.Send(new FolderSelectedMessage(_libraryId, folderId, false));
        await WaitUntilAsync(() => !_gallery.IsLoading && PageItem(resultId) is { IsMergeResult: true }, ShortWait, "Ergebnis-Marke in der Galerie").ConfigureAwait(true);
        _gallery.OpenMergeResultCommand.Execute(PageItem(resultId));
        await WaitUntilAsync(() => _lightbox.IsOpen, ShortWait, "Lightbox offen").ConfigureAwait(true);
        var lightboxWindow = Application.Current.Windows.OfType<LightboxWindow>().First();
        var lightbox = lightboxWindow.ViewModel;
        await WaitUntilAsync(() => lightbox.CurrentItem?.FileId == resultId && lightbox.HasMergeInfo && lightbox.MergeInfoRows.Any(r => r.Label == "Format"), ShortWait, "Info-Abschnitt „Zusammengefügt“").ConfigureAwait(true);
        Check(lightbox.MergeInfoRows.Any(r => r.Label == "Quelle" && r.Value.StartsWith("RAW · 3 Fotos als DNG", StringComparison.Ordinal))
              && lightbox.MergeInfoRows.Any(r => r.Label == "Format" && r.Value == "TIFF · 16 bit"),
            $"Lightbox-Info: {string.Join(", ", lightbox.MergeInfoRows.Select(r => r.Label + "=" + r.Value))}");
        if (!lightbox.IsInfoVisible)
        {
            lightbox.ToggleInfoCommand.Execute(null);
        }

        await SnapshotAsync("40-zusammenfuegen-raw-lightbox", lightboxWindow).ConfigureAwait(true);
        lightbox.CloseCommand.Execute(null);
        await WaitUntilAsync(() => !_lightbox.IsOpen, ShortWait, "Lightbox geschlossen").ConfigureAwait(true);

        // (8) Rückgängig: TIFF in den (Test-)Papierkorb, Verknüpfungen weg, DNG und JPEG bleiben
        var undo = await _fileOps.UndoBatchAsync(batchId).ConfigureAwait(true);
        var merged = await DbScalarAsync<long>("SELECT COUNT(*) FROM MergedPhotos WHERE FileId = $r", ("$r", resultId)).ConfigureAwait(true);
        var rows = await DbScalarAsync<long>("SELECT COUNT(*) FROM Files WHERE Id = $r", ("$r", resultId)).ConfigureAwait(true);
        Check(undo is { Succeeded: 1 } && !File.Exists(resultPath) && dngs.Concat(jpegs).All(File.Exists) && merged == 0 && rows == 0,
            $"Rückgängig: TIFF im Papierkorb, Katalog sauber ({merged} Ergebnis, {rows} Zeilen)");
        _logger.LogInformation("Rauchtest   Zusammenfügen aus RAW: TIFF {Result} angelegt, verknüpft, rückgängig", resultId);
    }

    private static Task WaitForMergePreviewAsync(MergeViewModel vm, string what)
        => WaitUntilAsync(() => !vm.IsComputing && (vm.Preview is not null || vm.IsLocked || vm.Notes.Any(n => n.Kind == MergeNoteKind.Error)) && vm.SaveCommand.CanExecute(null) == (vm.Preview is { CanSave: true }),
            TimeSpan.FromSeconds(120), what);

    /// <summary>TIFF mit 16 bit je Kanal (Kopf und Tag 258 des ersten Verzeichnisses).</summary>
    private static bool IsTiff16(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var decoder = new TiffBitmapDecoder(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            return decoder.Frames.Count > 0 && decoder.Frames[0].Format.BitsPerPixel >= 48;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException or InvalidOperationException)
        {
            return false;
        }
    }
}
