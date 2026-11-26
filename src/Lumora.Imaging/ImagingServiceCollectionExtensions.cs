using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Merge.Panorama;
using Lumora.Imaging.Series;
using Lumora.Imaging.Worker;
using Lumora.Services.Activity;
using Lumora.Services.Albums;
using Lumora.Services.Background;
using Lumora.Services.Database;
using Lumora.Services.Infrastructure;
using Lumora.Services.Metadata;
using Lumora.Services.Operations;
using Lumora.Services.Scanning;
using Lumora.Services.Thumbnails;

namespace Lumora.Imaging;

/// <summary>
/// DI von <c>Lumora.Imaging</c> (ADR-0078 Punkt 2): eine Zeile <c>services.AddImaging()</c> in App.xaml.cs NACH
/// <c>AddLumoraServices</c> (Services kennt Imaging nicht). Stufe 1 registriert das Zusammenfügen (<see cref="AddMerge"/>), Stufe 2
/// die Serien-Erkennung (<see cref="AddSeries"/>). Nichts startet hier einen Hilfsprozess.
/// </summary>
public static class ImagingServiceCollectionExtensions
{
    public static IServiceCollection AddImaging(this IServiceCollection services)
    {
        services.AddMerge();
        services.AddSeries();
        return services;
    }

    /// <summary>
    /// Serien-Erkennung (ADR-0078 Stufe 2): Hintergrund-Dienst (Datei-Spur, Vorrang 3), Abfragen und Benutzeraktionen für die
    /// Oberfläche, Stapel, Einstellungen <c>series.*</c>, Bildprüfung über den Hilfsprozess. Gestartet wird der Hintergrund-Dienst
    /// mit den übrigen in App.xaml.cs (<see cref="ISeriesIndexService.StartAsync"/>).
    /// </summary>
    public static IServiceCollection AddSeries(this IServiceCollection services)
    {
        services.AddMerge(); // Hilfsprozess und Merge-Dienst (Ein-Klick, Stapel)
        services.TryAddSingleton<ISeriesSettingsStore>(sp => new SeriesSettingsStore(sp.GetRequiredService<ILibraryContextFactory>()));
        services.TryAddSingleton<IThumbnailOverlapProbe>(sp => new WorkerThumbnailOverlapProbe(
            sp.GetRequiredService<IImagingWorkerHost>(),
            sp.GetService<ILogger<WorkerThumbnailOverlapProbe>>()));
        services.TryAddSingleton<ISeriesIndexService>(sp => new SeriesIndexService(
            sp.GetRequiredService<ILibraryContextFactory>(),
            sp.GetRequiredService<ISeriesSettingsStore>(),
            sp.GetService<ILogger<SeriesIndexService>>(),
            sp.GetService<IBackgroundPlanner>(),
            sp.GetService<IFileMetadataProbe>(),
            sp.GetRequiredService<IThumbnailOverlapProbe>(),
            sp.GetService<IThumbnailService>(),
            sp.GetService<IMessenger>(),
            sp.GetService<IScanGate>()));
        services.TryAddSingleton<ISeriesService>(sp => new SeriesService(
            sp.GetRequiredService<ILibraryContextFactory>(),
            sp.GetRequiredService<ISeriesSettingsStore>(),
            sp.GetRequiredService<ISeriesIndexService>(),
            sp.GetService<IMessenger>()));
        services.TryAddSingleton<ISeriesBatchMerge>(sp => new SeriesBatchMerge(
            sp.GetRequiredService<ISeriesService>(),
            sp.GetRequiredService<IMergeService>(),
            sp.GetRequiredService<ISeriesSettingsStore>(),
            sp.GetRequiredService<IFileOperationService>(),
            sp.GetService<IActivityCenter>(),
            sp.GetService<IForegroundWork>(),
            sp.GetService<ILogger<SeriesBatchMerge>>()));
        return services;
    }

    public static IServiceCollection AddMerge(this IServiceCollection services)
    {
        services.TryAddSingleton(new ImagingWorkerOptions());
        services.TryAddSingleton<IImagingWorkerHost>(sp => new ImagingWorkerHost(
            sp.GetRequiredService<ICatalogStoragePaths>(),
            sp.GetRequiredService<ImagingWorkerOptions>(),
            sp.GetService<ILogger<ImagingWorkerHost>>()));
        services.TryAddSingleton<IPanoramaStitcher>(sp => new WorkerPanoramaStitcher(sp.GetRequiredService<IImagingWorkerHost>()));
        services.TryAddSingleton<IMergeSettingsStore>(sp => new MergeSettingsStore(sp.GetRequiredService<ILibraryContextFactory>()));
        services.TryAddSingleton<IMergeService>(sp => new MergeService(
            sp.GetRequiredService<ILibraryContextFactory>(),
            sp.GetRequiredService<IImagingWorkerHost>(),
            sp.GetRequiredService<IPanoramaStitcher>(),
            sp.GetRequiredService<IFileOperationService>(),
            sp.GetRequiredService<IMergeSettingsStore>(),
            sp.GetRequiredService<ICatalogStoragePaths>(),
            sp.GetService<IAlbumService>(),
            sp.GetService<IActivityCenter>(),
            sp.GetService<IForegroundWork>(),
            sp.GetService<IMessenger>(),
            sp.GetService<ILogger<MergeService>>()));
        return services;
    }
}
