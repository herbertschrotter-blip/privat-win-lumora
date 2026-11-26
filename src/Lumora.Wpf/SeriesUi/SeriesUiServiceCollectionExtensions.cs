using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Lumora.Imaging.Series;
using Lumora.Services.Library;

namespace Lumora.SeriesUi;

/// <summary>
/// Oberfläche der Serien (ADR-0078 Stufe 2 Teil B, 0.5.53): Stapel-Dialog und -Start, Einstellungen › Zusammenfügen › Serien. Der
/// Galerie-Teil (Rahmen, Chip, Serien-Leiste, Menüs) hängt an <c>GalleryViewModel.Series.cs</c>. Eine Zeile in
/// <c>App.ConfigureServices</c> nach <c>AddMergeUi()</c>.
/// </summary>
public static class SeriesUiServiceCollectionExtensions
{
    public static IServiceCollection AddSeriesUi(this IServiceCollection services)
    {
        services.TryAddSingleton<ISeriesBatchDialogService>(sp => new SeriesBatchDialogService(
            sp.GetRequiredService<ISeriesBatchMerge>(), sp.GetService<ILogger<SeriesBatchDialogService>>()));
        services.TryAddSingleton(sp => new SeriesBatchStarter(
            sp.GetRequiredService<ISeriesBatchMerge>(), sp.GetRequiredService<ISeriesBatchDialogService>(), sp.GetService<ILogger<SeriesBatchStarter>>()));
        services.TryAddSingleton(sp => new SeriesSettingsViewModel(
            sp.GetRequiredService<ISeriesService>(), sp.GetService<ILibraryScope>(), sp.GetService<IMessenger>(), sp.GetService<ILogger<SeriesSettingsViewModel>>()));
        return services;
    }
}
