using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Lumora.Imaging.Worker;
using Lumora.Services.Infrastructure;
using Lumora.Services.ModelPackages;

namespace Lumora.Imaging.Merge.Panorama.Hugin;

/// <summary>Registrierung von „Mit Hugin rechnen“ (aufgerufen in <c>AddImaging</c>).</summary>
public static class HuginServiceCollectionExtensions
{
    /// <summary>
    /// „Mit Hugin rechnen“ (Stufe 3 Teil C): Zustand aus Modelle &amp; Daten (<see cref="IHuginPackage"/>, registriert in
    /// <c>AddModelPackages</c>) und die zweite Umsetzung von <see cref="IPanoramaStitcher"/>. Ohne Paket-Eintrag bleibt Hugin aus.
    /// </summary>
    public static IServiceCollection AddHugin(this IServiceCollection services)
    {
        services.TryAddSingleton<IHuginRuntime>(sp => sp.GetService<IHuginPackage>() is { } package
            ? new HuginRuntime(package, sp.GetRequiredService<ICatalogStoragePaths>(), sp.GetService<ILogger<HuginRuntime>>())
            : new NoHuginRuntime());
        services.TryAddSingleton(sp => new HuginPanoramaStitcher(
            sp.GetRequiredService<IImagingWorkerHost>(),
            sp.GetRequiredService<IHuginRuntime>(),
            sp.GetService<ILogger<HuginPanoramaStitcher>>()));
        return services;
    }
}
