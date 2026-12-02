using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Merge.Panorama;
using Lumora.Imaging.Merge.Panorama.Hugin;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Worker;
using Lumora.Services.Infrastructure;
using Lumora.Services.ModelPackages;

namespace Lumora.PerfTests.Spikes.Merge;

/// <summary>
/// Messung Stufe 3 Teil C (ADR-0078, Nachtrag 0.5.58): Hugin gegen die eigene Kette in voller Auflösung an echten Sätzen — Zeit, Speicherspitze
/// (alle Prozesse des Laufs: Hilfsprozess und Hugin-Werkzeuge, alle 250 ms abgetastet), Größe, Prüfung, dazu ein Vergleichsbild (lange Kante
/// 2 400 px, eigene Kette und Hugin untereinander, beschriftet). Nur lesend: Fotos werden nie verändert, Platzhalter (Offline/Recall) nie
/// geöffnet, Ergebnisse nur in den Ausgabeordner. Keine Pfade im Repo: Katalog-Kopie (LUMORA_STAGE3_CATALOG), Ausgabe (LUMORA_STAGE3_OUT),
/// Hugin (LUMORA_HUGIN_DIR), weitere Sätze (LUMORA_STAGE3_EXTRA, JSON in werkzeuge: Bezeichnung, Ordner, erste und letzte Datei, Aufnahmeart,
/// Vergleichsfassung).
/// </summary>
internal static class Stage3HuginMeasurement
{
    private static readonly string[] Watched =
        ["Lumora.Imaging.Worker", "cpfind", "cpclean", "linefind", "autooptimiser", "pano_modify", "checkpto", "nona", "enblend"];

    public static async Task<int> RunAsync(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        var catalog = Environment.GetEnvironmentVariable("LUMORA_STAGE3_CATALOG") ?? throw new InvalidOperationException("LUMORA_STAGE3_CATALOG fehlt.");
        var outRoot = Environment.GetEnvironmentVariable("LUMORA_STAGE3_OUT") ?? throw new InvalidOperationException("LUMORA_STAGE3_OUT fehlt.");
        Directory.CreateDirectory(outRoot);
        var sets = Stage3Measurement.LoadSets(catalog).Concat(LoadExtra()).ToList();
        var command = args.Length > 0 ? args[0] : "list";
        switch (command)
        {
            case "list":
                foreach (var s in sets)
                {
                    Console.WriteLine($"{s.Label}: {s.Files.Count} Fotos, Aufnahmeart {s.Projection}");
                }

                return 0;
            case "run":
            {
                var set = sets.Single(s => s.Label == args[1]);
                var mode = args.Length > 2 ? args[2] : "both";
                if (mode is "own" or "both")
                {
                    var own = await Stage3Measurement.RenderSetAsync(set, Path.Combine(outRoot, "eigene"), WireOutputFormat.Jpeg, false, Environment.ProcessorCount, false, CancellationToken.None);
                    Console.WriteLine("eigene Kette: " + JsonSerializer.Serialize(own));
                }

                if (mode is "hugin" or "both")
                {
                    var hugin = await RenderHuginAsync(set, Path.Combine(outRoot, "hugin"), CancellationToken.None);
                    Console.WriteLine("Hugin: " + JsonSerializer.Serialize(hugin));
                }

                Compare(set, outRoot);
                return 0;
            }

            case "compare":
                Compare(sets.Single(s => s.Label == args[1]), outRoot);
                return 0;
            default:
                Console.Error.WriteLine("list | run <Satz> [own|hugin|both] | compare <Satz>");
                return 1;
        }
    }

    private sealed record Extra(string Label, string Folder, string From, string To, int Projection, string? Reference);

    /// <summary>Weitere Sätze aus einer JSON-Datei in werkzeuge (z. B. der Handy-Satz aus Spike 20).</summary>
    private static IEnumerable<Stage3Measurement.Set> LoadExtra()
    {
        var path = Environment.GetEnvironmentVariable("LUMORA_STAGE3_EXTRA");
        if (path is null || !File.Exists(path))
        {
            yield break;
        }

        foreach (var e in JsonSerializer.Deserialize<List<Extra>>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [])
        {
            var files = Directory.GetFiles(e.Folder, "*.jpg")
                .Where(f => string.CompareOrdinal(Path.GetFileNameWithoutExtension(f), e.From) >= 0 && string.CompareOrdinal(Path.GetFileNameWithoutExtension(f), e.To) <= 0)
                .OrderBy(f => f, StringComparer.Ordinal)
                .Select((f, i) => new SourceSpec { Path = f, Index = i })
                .ToList();
            yield return new Stage3Measurement.Set(e.Label, e.Projection, files, e.Reference);
        }
    }

    private sealed class Paths(string root) : ICatalogStoragePaths
    {
        public bool IsHidden => false;

        public string CacheRoot { get; } = Path.Combine(root, "cache");

        public string TempRoot { get; } = Path.Combine(root, "temp");
    }

    private sealed class NoDownloads : IModelDownloader
    {
        public Task DownloadAsync(Uri source, string target, long expectedSize, IProgress<long>? progress, CancellationToken ct) => throw new InvalidOperationException();
    }

    private sealed class NoExtractor : IMsiExtractor
    {
        public Task ExtractAsync(string msiPath, string targetDir, CancellationToken ct) => throw new InvalidOperationException();
    }

    private sealed class FileLog(string path) : ILogger<HuginPanoramaStitcher>, ILogger<HuginRuntime>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, exception);
            if (text.Contains("meldet", StringComparison.Ordinal))
            {
                return; // Fehlerausgabe der Werkzeuge kann Pfade enthalten
            }

            lock (this)
            {
                File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss} {text}{Environment.NewLine}");
            }
        }
    }

    public sealed class HuginResult
    {
        public string Label { get; set; } = string.Empty;

        public string? Error { get; set; }

        public int Sources { get; set; }

        public int Used { get; set; }

        public double EstimateSeconds { get; set; }

        public double PreviewSeconds { get; set; }

        public bool PreviewPassed { get; set; }

        public double RenderSeconds { get; set; }

        public double PeakTotalGb { get; set; }

        public string PeakByProcess { get; set; } = string.Empty;

        public int Width { get; set; }

        public int Height { get; set; }

        public long FileBytes { get; set; }

        public bool Passed { get; set; }

        public string Problems { get; set; } = string.Empty;

        public string Notes { get; set; } = string.Empty;

        public double ResidualMedianPx { get; set; }

        public double MaxErrorPx { get; set; }

        public int ControlPoints { get; set; }

        public string Projection { get; set; } = string.Empty;

        public Dictionary<string, double>? Stats { get; set; }

        public double? DeltaEToReference { get; set; }
    }

    private static async Task<HuginResult> RenderHuginAsync(Stage3Measurement.Set set, string outRoot, CancellationToken ct)
    {
        var result = new HuginResult { Label = set.Label, Sources = set.Files.Count };
        var dir = Path.Combine(outRoot, set.Label);
        Directory.CreateDirectory(dir);
        if (set.Files.Any(f => !Stage3Measurement.IsLocal(f.Path)))
        {
            result.Error = "Platzhalter oder fehlend — nicht geöffnet";
            return result;
        }

        var bin = Environment.GetEnvironmentVariable(HuginPackage.OverrideVariable) ?? throw new InvalidOperationException("LUMORA_HUGIN_DIR fehlt.");
        var storage = new Paths(dir);
        var log = new FileLog(Path.Combine(dir, "ablauf.txt"));
        var host = new ImagingWorkerHost(storage, new ImagingWorkerOptions { SilenceTimeout = TimeSpan.FromMinutes(30) });
        var package = new HuginPackageSource(new ModelStorage(Path.Combine(dir, "models")), new NoDownloads(), new NoExtractor(), overrideDirectory: bin);
        var runtime = new HuginRuntime(package, storage, log);
        var stitcher = new HuginPanoramaStitcher(host, runtime, log);
        var projection = (WireProjection)set.Projection;
        using var sampler = new PeakSampler();
        var total = Stopwatch.StartNew();
        try
        {
            EstimateResult estimate;
            await using (var session = await stitcher.OpenSessionAsync(Environment.ProcessorCount, ct))
            {
                var sw = Stopwatch.StartNew();
                estimate = await session.EstimateAsync(set.Files, 1600, 0, null, ct);
                result.EstimateSeconds = sw.Elapsed.TotalSeconds;
                result.Used = estimate.Alignment.Hugin!.Sources.Count;
                result.ControlPoints = estimate.Alignment.Hugin.ControlPoints;
                result.MaxErrorPx = estimate.Alignment.Hugin.MaxErrorPx;
                sw.Restart();
                var preview = await session.ComposeAsync(new ComposeSpec { Projection = projection, MaxOutputPixels = 5_000_000 }, Path.Combine(dir, "vorschau.jpg"), 85, null, ct);
                result.PreviewSeconds = sw.Elapsed.TotalSeconds;
                result.PreviewPassed = preview.Check.Passed;
            }

            var output = Path.Combine(dir, "ergebnis.jpg");
            var swRender = Stopwatch.StartNew();
            var rendered = await stitcher.RenderAsync(
                new RenderRequestData(set.Files, estimate.Alignment, new ComposeSpec { Projection = projection, Scale = 1 }, output, 92, MergeMemoryBudget.Budget(), WireOutputFormat.Jpeg, estimate.Development),
                null, Environment.ProcessorCount, null, ct);
            result.RenderSeconds = swRender.Elapsed.TotalSeconds;
            result.Width = rendered.Width;
            result.Height = rendered.Height;
            result.Passed = rendered.Check.Passed;
            result.Problems = string.Join(",", rendered.Check.Problems);
            result.Notes = string.Join(",", rendered.Notes);
            result.ResidualMedianPx = rendered.Check.ResidualMedianPx;
            result.Projection = rendered.Projection.ToString();
            result.FileBytes = new FileInfo(output).Length;
            using (var full = Stage3Measurement.Load(output))
            {
                result.Stats = ColorStats.Of(full);
                using var shrunk = ColorStats.Shrink(full, 3000);
                Cv2.ImEncode(".jpg", shrunk, out var jpeg, [(int)ImwriteFlags.JpegQuality, 90]);
                File.WriteAllBytes(Path.Combine(dir, "klein-3000.jpg"), jpeg);
            }

            if (set.Reference is { } reference && Stage3Measurement.IsLocal(reference))
            {
                using var refImage = Stage3Measurement.Load(reference);
                result.DeltaEToReference = ColorStats.DeltaE(result.Stats!, ColorStats.Of(refImage));
            }

            File.Delete(output);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            result.Error = ex.GetType().Name + ": " + ex.Message;
        }
        finally
        {
            sampler.Stop();
            result.PeakTotalGb = sampler.PeakTotal / 1e9;
            result.PeakByProcess = string.Join(", ", sampler.PeakByName.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value / 1e9:F2} GB"));
            try
            {
                if (Directory.Exists(storage.TempRoot))
                {
                    Directory.Delete(storage.TempRoot, true);
                }
            }
            catch (IOException)
            {
            }

            File.WriteAllText(Path.Combine(dir, "kennzahlen.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"gesamt {total.Elapsed.TotalSeconds:F0} s");
        }

        return result;
    }

    /// <summary>Vergleichsbild: eigene Kette oben, Hugin unten, je auf 2 400 px Breite (lange Kante), beschriftet.</summary>
    private static void Compare(Stage3Measurement.Set set, string outRoot)
    {
        var own = Path.Combine(outRoot, "eigene", set.Label, "klein-3000.jpg");
        var hugin = Path.Combine(outRoot, "hugin", set.Label, "klein-3000.jpg");
        if (!File.Exists(own) || !File.Exists(hugin))
        {
            Console.WriteLine("Vergleich fehlt: " + (!File.Exists(own) ? "eigene Kette " : string.Empty) + (!File.Exists(hugin) ? "Hugin" : string.Empty));
            return;
        }

        using var a = Labeled(own, "Lumora (eigene Kette)");
        using var b = Labeled(hugin, "Hugin " + HuginPackage.Version);
        using var both = new Mat();
        Cv2.VConcat([a, b], both);
        using var final = Fit(both, 2400);
        Cv2.ImEncode(".jpg", final, out var jpeg, [(int)ImwriteFlags.JpegQuality, 90]);
        var path = Path.Combine(outRoot, $"vergleich-{set.Label}.jpg");
        File.WriteAllBytes(path, jpeg);
        Console.WriteLine($"Vergleichsbild {final.Width} × {final.Height}: {path}");
    }

    private static Mat Labeled(string path, string label)
    {
        using var image = Stage3Measurement.Load(path);
        using var scaled = new Mat();
        var f = 2400.0 / image.Width;
        Cv2.Resize(image, scaled, new Size(2400, Math.Max(1, (int)Math.Round(image.Height * f))), 0, 0, InterpolationFlags.Area);
        var result = new Mat(scaled.Rows + 56, 2400, MatType.CV_8UC3, new Scalar(32, 32, 32));
        using (var target = new Mat(result, new Rect(0, 56, 2400, scaled.Rows)))
        {
            scaled.CopyTo(target);
        }

        Cv2.PutText(result, label, new Point(16, 40), HersheyFonts.HersheySimplex, 1.2, new Scalar(255, 255, 255), 2, LineTypes.AntiAlias);
        return result;
    }

    /// <summary>Lange Kante höchstens <paramref name="edge"/> px.</summary>
    private static Mat Fit(Mat image, int edge)
    {
        var f = Math.Min(1.0, edge / (double)Math.Max(image.Width, image.Height));
        var result = new Mat();
        Cv2.Resize(image, result, new Size(Math.Max(1, (int)Math.Round(image.Width * f)), Math.Max(1, (int)Math.Round(image.Height * f))), 0, 0, InterpolationFlags.Area);
        return result;
    }

    /// <summary>Arbeitsspeicher aller Prozesse eines Laufs (Hilfsprozess und Hugin-Werkzeuge), alle 250 ms.</summary>
    private sealed class PeakSampler : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _task;

        public PeakSampler()
        {
            _task = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    long sum = 0;
                    foreach (var name in Watched)
                    {
                        foreach (var p in Process.GetProcessesByName(name))
                        {
                            try
                            {
                                var ws = p.WorkingSet64;
                                sum += ws;
                                lock (PeakByName)
                                {
                                    PeakByName[name] = Math.Max(PeakByName.GetValueOrDefault(name), ws);
                                }
                            }
                            catch (InvalidOperationException)
                            {
                            }
                            finally
                            {
                                p.Dispose();
                            }
                        }
                    }

                    PeakTotal = Math.Max(PeakTotal, sum);
                    try
                    {
                        await Task.Delay(250, _stop.Token);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            });
        }

        public long PeakTotal { get; private set; }

        public Dictionary<string, long> PeakByName { get; } = [];

        public void Stop()
        {
            _stop.Cancel();
            _task.Wait(2000);
        }

        public void Dispose()
        {
            Stop();
            _stop.Dispose();
        }
    }
}
