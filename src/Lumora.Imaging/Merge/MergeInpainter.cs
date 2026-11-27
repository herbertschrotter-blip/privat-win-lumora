using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Lumora.Imaging.Protocol;
using Lumora.Services.Enhance;

namespace Lumora.Imaging.Merge;

/// <summary>
/// Lücken mit einem Modell füllen (ADR-0078 Stufe 3, Punkt 6 „Boden: Inpainting mit dem LaMa-Modell aus Foto verbessern, wenn geladen“):
/// Der Hilfsprozess legt verkleinerte Ausschnitte der Lücken (Bild + Maske, ≤ 1 024 px) in den Temp-Ordner des Katalogs; Lumora füllt
/// sie über den vorhandenen ONNX-Weg — so hält Lumora nie das Ergebnis in voller Auflösung im Speicher; der Hilfsprozess setzt die
/// Ausschnitte weich ein.
/// </summary>
public interface IMergeInpainter
{
    /// <summary>true, wenn das Modell geladen ist (Modelle &amp; Daten); ohne Modell bleibt es beim OpenCV-Füllen des Hilfsprozesses.</summary>
    Task<bool> IsAvailableAsync(CancellationToken ct = default);

    /// <summary>Füllt die Ausschnitte (Ausgabe an <see cref="FillPatch.OutputPath"/>, gleiche Maße) und nennt die gefüllten.</summary>
    Task<IReadOnlyList<int>> FillAsync(IReadOnlyList<FillPatch> patches, CancellationToken ct = default);
}

/// <summary>
/// Umsetzung über „Foto verbessern“ (ADR-0071): Modell <c>enhance.inpaint</c> (LaMa big-lama, Werkzeug „Entfernen“), Lesen und Schreiben
/// über <see cref="IEnhanceImageCodec"/> (WIC im Wpf-Projekt). Ein Lauf je Speichern: Modell laden, alle Ausschnitte, freigeben.
/// Grafikkarte nach der Einstellung von „Foto verbessern“ (<c>enhance.useGpu</c>). Nichts wird heruntergeladen.
/// </summary>
public sealed class EnhanceMergeInpainter(IEnhanceModelAccess models, IEnhanceEngineFactory engines, IEnhanceImageCodec codec, ILogger<EnhanceMergeInpainter>? logger = null,
    IEnhanceSettingsStore? settings = null) : IMergeInpainter
{
    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        try
        {
            return await models.GetStateAsync(EnhanceTool.Erase, ct).ConfigureAwait(false) == EnhanceModelState.Ready
                   && models.GetModelPath(EnhanceTool.Erase) is { } path && File.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<int>> FillAsync(IReadOnlyList<FillPatch> patches, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(patches);
        if (patches.Count == 0 || models.GetModelPath(EnhanceTool.Erase) is not { } modelPath || !File.Exists(modelPath))
        {
            return [];
        }

        var useGpu = true;
        try
        {
            useGpu = settings is null || (await settings.LoadAsync(ct).ConfigureAwait(false)).UseGpu;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            _logger.LogDebug(ex, "Zusammenfügen: Einstellung Grafikkarte nicht lesbar — Standard");
        }

        return await Task.Factory.StartNew(() =>
        {
            var done = new List<int>();
            using var engine = engines.Create(EnhanceTool.Erase, modelPath, useGpu);
            foreach (var patch in patches)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var image = codec.Load(patch.ImagePath, 4096);
                    var maskImage = codec.Load(patch.MaskPath, 4096);
                    if (image.Width != maskImage.Width || image.Height != maskImage.Height)
                    {
                        continue;
                    }

                    var mask = new byte[image.PixelCount];
                    for (long i = 0; i < mask.LongLength; i++)
                    {
                        mask[i] = maskImage.Pixels[i * 3] > 127 ? (byte)255 : (byte)0;
                    }

                    var filled = engine.Process(new EnhanceStepInput(image, Mask: mask), null, ct);
                    codec.SaveJpeg(filled, patch.OutputPath, 95);
                    done.Add(patch.Id);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EnhanceException or ArgumentException or InvalidOperationException or NotSupportedException)
                {
                    // dieser Ausschnitt bleibt bei der eigenen Füllung
                    _logger.LogDebug("Zusammenfügen: Ausschnitt {Id} nicht mit dem Modell gefüllt ({Error})", patch.Id, ex.GetType().Name);
                }
            }

            return (IReadOnlyList<int>)done;
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
    }
}

/// <summary>Ohne „Foto verbessern“ (z. B. Tests): nie verfügbar — der Hilfsprozess füllt selbst.</summary>
public sealed class NoMergeInpainter : IMergeInpainter
{
    public static NoMergeInpainter Instance { get; } = new();

    public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(false);

    public Task<IReadOnlyList<int>> FillAsync(IReadOnlyList<FillPatch> patches, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<int>>([]);
}
