using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Lightbox;
using Lumora.Services.Database;
using Lumora.Services.Merge;
using Lumora.Services.Operations;
using Lumora.Shell;
using Lumora.Shell.HiddenLibraries;

namespace Lumora.Merge;

/// <summary>
/// Was Galerie, Lightbox, Aktivitäts-Anzeige und Fenster für „Zusammenfügen“ brauchen (ADR-0078, Stufe 1 Teil B): Start des
/// Fensters mit Sperre bei gemischten Bibliotheken, Ergebnis und Quellen in der Lightbox (Ergebnis zuerst), „Neu berechnen…“
/// aus dem Rezept, Rückgängig, „Danach verbessern…“, „In der Galerie zeigen“. Eine Instanz je Katalog-Sitzung.
/// </summary>
public sealed class MergeGalleryActions : IMergeResultActions
{
    private readonly IServiceProvider _services;
    private readonly ILibraryContextFactory _factory;
    private readonly IMergeWindowService _windows;
    private readonly IFileOperationService? _fileOps;
    private readonly ILogger _logger;
    private MergeAvailability? _availability;

    public MergeGalleryActions(
        IServiceProvider services,
        IMergedPhotoStore store,
        ILibraryContextFactory factory,
        IMergeWindowService windows,
        IMergeService? merge = null,
        IFileOperationService? fileOps = null,
        ILogger<MergeGalleryActions>? logger = null)
    {
        _services = services;
        Store = store;
        _factory = factory;
        _windows = windows;
        Service = merge;
        _fileOps = fileOps;
        _logger = logger ?? (ILogger)NullLogger.Instance;
    }

    public IMergedPhotoStore Store { get; }

    public IMergeService? Service { get; }

    /// <summary>Bekannte Verfügbarkeit (null = noch nicht geprüft; geprüft wird beim ersten Start).</summary>
    public MergeAvailability? KnownAvailability => _availability;

    /// <summary>Grund, warum „Zusammenfügen…“ gesperrt ist (Menü-Tooltip); null = frei.</summary>
    public string? BlockReason(IReadOnlyCollection<(int LibraryId, MediaType MediaType, bool Missing)> selection)
    {
        if (_availability is { Available: false } a)
        {
            return a.Reason ?? "„Zusammenfügen“ ist nicht verfügbar.";
        }

        if (_windows.IsSaving)
        {
            return MergeTexts.BlockedBusy;
        }

        var photos = selection.Where(s => s.MediaType == MediaType.Image && !s.Missing).ToList();
        if (photos.Count == 0)
        {
            return MergeTexts.BlockedNoPhotos;
        }

        if (photos.Select(p => p.LibraryId).Distinct().Count() > 1)
        {
            return MergeTexts.BlockedMixedLibraries;
        }

        // mehr, als ein Panorama aufnimmt: gar nicht erst ein Fenster mit Tausenden Zeilen öffnen (0.5.48)
        return photos.Count > MergeLimits.MaxPanoramaSources ? MergeTexts.BlockedTooMany : null;
    }

    /// <summary>Fenster öffnen (prüft beim ersten Mal, ob der Rechen-Prozess da ist).</summary>
    public async Task StartAsync(MergeStart start, Window? owner = null)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (Service is not null && _availability is null)
        {
            try
            {
                // ein nur vorübergehender Startfehler sperrt das Menü nicht für die Sitzung — das Fenster zeigt den Grund (0.5.48)
                var availability = await Service.GetAvailabilityAsync().ConfigureAwait(true);
                _availability = availability.Transient ? null : availability;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Zusammenfügen: Verfügbarkeit nicht geprüft");
            }
        }

        _windows.Show(start, owner);
    }

    /// <summary>Lightbox-Einträge der Dateien in dieser Reihenfolge.</summary>
    public Task<IReadOnlyList<LightboxEntry>> LoadEntriesAsync(IReadOnlyList<int> fileIds, CancellationToken ct = default)
        => LightboxEntryLoader.LoadAsync(_factory, fileIds, ct);

    /// <summary>Ergebnis und noch vorhandene Quellen in Positionsreihenfolge (Ergebnis zuerst).</summary>
    public async Task<IReadOnlyList<int>> ResultAndSourcesAsync(int resultFileId, CancellationToken ct = default)
    {
        var sources = await Store.GetSourcesAsync(resultFileId, ct).ConfigureAwait(true);
        return [resultFileId, .. sources.Where(s => s != resultFileId)];
    }

    /// <summary>Ergebnis-Marke bzw. „Öffnen“: Ergebnis und Quellen in der Lightbox, Ergebnis zuerst.</summary>
    public Task OpenResultAsync(int resultFileId, Window? owner) => OpenResultCoreAsync(resultFileId, startAtSources: false, owner);

    /// <summary>„Modelle &amp; Daten…“ (Hugin laden): Einstellungen im Hauptfenster auf diesem Reiter.</summary>
    public void OpenModelPackages()
    {
        _services.GetService<INavigationService>()?.NavigateTo(NavigationTags.SettingsModels);
        Application.Current?.MainWindow?.Activate();
    }

    /// <summary>Lightbox-Zeile „Quellen zeigen“: dieselbe Folge, Start beim ersten Einzelbild.</summary>
    public Task ShowSourcesAsync(int resultFileId, Window? owner) => OpenResultCoreAsync(resultFileId, startAtSources: true, owner);

    private async Task OpenResultCoreAsync(int resultFileId, bool startAtSources, Window? owner)
    {
        try
        {
            var ids = await ResultAndSourcesAsync(resultFileId).ConfigureAwait(true);
            var entries = await LoadEntriesAsync(ids).ConfigureAwait(true);
            if (entries.Count == 0)
            {
                return;
            }

            var start = startAtSources && entries.Count > 1 ? 1 : 0;
            _services.GetRequiredService<ILightboxService>().Open(entries, start, LightboxOwner(owner));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Zusammenfügen: Ergebnis {FileId} nicht geöffnet", resultFileId);
        }
    }

    /// <summary>„Neu berechnen…“: Fenster mit den noch vorhandenen Quellen und den Optionen aus dem Rezept (speichert als weitere Datei).</summary>
    public async Task RecomputeAsync(int resultFileId, Window? owner, int? albumId = null, string? albumName = null)
    {
        var info = await Store.GetInfoAsync(resultFileId).ConfigureAwait(true);
        if (info is null)
        {
            return;
        }

        var recipe = MergeRecipe.FromJson(info.RecipeJson);
        var sources = info.Sources.Where(s => !s.Missing).OrderBy(s => s.Position).Select(s => s.FileId).ToList();
        var options = recipe?.Options is { } o ? o with { ColorBoost = recipe.ColorBoost, SphereForm = recipe.SphereForm } : null;
        // Werkzeug aus dem Rezept: null heißt dort „eigene Kette“ (W1: bis 0.5.58 las das Fenster null als „Einstellung“ und rechnete ein
        // Lumora-Panorama mit Hugin neu, sobald Hugin vorgewählt war); ohne Rezept gilt die Einstellung
        var tool = recipe is null ? (MergeTool?)null : recipe.Tool ?? MergeTool.Lumora;
        await StartAsync(new MergeStart(sources, albumId, albumName, options, info.SeriesId, resultFileId, recipe?.Format, recipe?.Size, tool), owner).ConfigureAwait(true);
    }

    // ------------------------------------------------------------------ Serien aus der Lightbox (Stufe 3 Teil B, Rest aus Stufe 2)

    private Lumora.Imaging.Series.ISeriesService? SeriesService => _services.GetService<Lumora.Imaging.Series.ISeriesService>();

    public bool HasSeries => SeriesService is not null;

    /// <summary>Serie einer Datei (Rahmen-Marke wie in der Galerie), null ohne Serie bzw. ohne Serien-Dienst.</summary>
    public async Task<Lumora.Imaging.Series.SeriesMark?> SeriesMarkAsync(int fileId, CancellationToken ct = default)
    {
        if (SeriesService is not { } series)
        {
            return null;
        }

        var marks = await series.GetMarksAsync([fileId], ct).ConfigureAwait(true);
        return marks.GetValueOrDefault(fileId);
    }

    /// <summary>„Serie mit n Fotos zusammenfügen…“: Ein-Klick wie in der Galerie (Verfahren und Aufnahmeart aus dem Vorschlag).</summary>
    public async Task MergeSeriesAsync(int seriesId, int? albumId, string? albumName, Window? owner)
    {
        if (SeriesService is not { } series)
        {
            return;
        }

        var request = await series.CreateMergeRequestAsync(seriesId).ConfigureAwait(true);
        if (request is null)
        {
            return;
        }

        await StartAsync(new MergeStart(request.FileIds, albumId, albumName, request.Options, request.SeriesId), owner).ConfigureAwait(true);
    }

    /// <summary>„Serie zeigen“ aus der Lightbox: Galerie mit Bedingung „Serie: …“ und Serien-Leiste.</summary>
    public async Task ShowSeriesInGalleryAsync(int seriesId)
    {
        var gallery = _services.GetService<Gallery.ViewModels.GalleryViewModel>();
        if (gallery?.Series is not { } view)
        {
            return;
        }

        _services.GetService<INavigationService>()?.NavigateTo(NavigationTags.Gallery);
        await view.OpenSeriesAsync(seriesId).ConfigureAwait(true);
        Application.Current?.MainWindow?.Activate();
    }

    public Task DismissSeriesAsync(int seriesId) => SeriesService?.DismissAsync(seriesId) ?? Task.CompletedTask;

    public Task RestoreSeriesAsync(int seriesId) => SeriesService?.RestoreAsync(seriesId) ?? Task.CompletedTask;

    /// <summary>
    /// Falsch zugeordnete eigene Ergebnis-Datei lösen (Nachtrag 0.5.53 Nr. 11): das breite Bild ist wieder ein gewöhnliches Foto, die Serie
    /// wieder offen; die Erkennung ordnet es nie wieder zu.
    /// </summary>
    public async Task<bool> DetachExternalAsync(int resultFileId)
    {
        if (SeriesService is not { } series)
        {
            return false;
        }

        var done = await series.DetachExternalResultAsync(resultFileId).ConfigureAwait(true);
        if (done)
        {
            (_services.GetService<IMessenger>() ?? WeakReferenceMessenger.Default).Send(new Lumora.Services.Messaging.MergeResultDetachedMessage(resultFileId));
        }

        return done;
    }

    public async Task ShowInGalleryAsync(int resultFileId, string name)
    {
        var gallery = _services.GetService<Gallery.ViewModels.GalleryViewModel>();
        if (gallery is null)
        {
            return;
        }

        _services.GetService<INavigationService>()?.NavigateTo(NavigationTags.Gallery);
        await gallery.ApplyRelatedSearchAsync($"zusammengefügt: {name}", [resultFileId]).ConfigureAwait(true);
        Application.Current?.MainWindow?.Activate();
    }

    public async Task<MergeUndoOutcome> UndoAsync(int batchId)
    {
        if (_fileOps is null)
        {
            return new MergeUndoOutcome(false, "Rückgängig nicht verfügbar.");
        }

        return await MergeUndo.UndoAsync(_fileOps, batchId, MergeTexts.Method(MergeMethod.Panorama)).ConfigureAwait(true);
    }

    public async Task EnhanceAsync(int resultFileId, Window? owner)
    {
        var entries = await LoadEntriesAsync([resultFileId]).ConfigureAwait(true);
        if (entries.Count == 0)
        {
            return;
        }

        var lightbox = _services.GetRequiredService<ILightboxService>();
        lightbox.Open(entries, 0, LightboxOwner(owner));
        lightbox.ShowEnhancePanel();
    }

    /// <summary>
    /// Owner der Lightbox: nie das Fenster „Zusammenfügen“ — es schließt gleich danach („Danach verbessern…“) bzw. wird durch
    /// „Neu berechnen…“ ersetzt und nähme die Lightbox mit (0.5.48). Dann das Hauptfenster.
    /// </summary>
    internal static Window? LightboxOwner(Window? owner)
    {
        var candidate = owner is null or MergeWindow ? Application.Current?.MainWindow : owner;
        return candidate is MergeWindow ? null : candidate;
    }

    public bool IsExplorerBlocked => HiddenSessionPrivacy.IsHiddenSessionActive;

    public string? ShowInExplorer(string path)
    {
        try
        {
            HiddenSessionPrivacy.ThrowIfShellBlocked(); // versteckte Sitzung: keine Shell-Spuren (ADR-0049, ADR-0078 Punkt 13)
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return ex.Message;
        }
    }
}
