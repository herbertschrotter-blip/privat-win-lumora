using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenCvSharp;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Worker;

namespace Lumora.PerfTests.Spikes.Merge;

/// <summary>
/// Messung Stufe 3 Teil A (ADR-0078, Nachtrag 0.5.56): Panoramen aus echten DNG-Serien über den Render-Weg des Hilfsprozesses
/// (Ausrichten wie im Fenster bei 1 600 px, volle Auflösung aus dem Rezept wie „Als neue Datei speichern“) — Laufzeit,
/// Speicherspitze des Hilfsprozesses, Größe, Prüfung, Farbkennzahlen gegen eine Vergleichsfassung. Nur lesend: Katalog-Kopie und
/// Fotos werden nie verändert, Platzhalter (Offline/Recall) nie geöffnet, Ergebnisse nur in den Ausgabeordner. Keine Pfade im Repo:
/// alles über Umgebungsvariablen (LUMORA_STAGE3_CATALOG, LUMORA_STAGE3_OUT, LUMORA_STAGE3_REFERENCES, LUMORA_IMAGING_WORKER).
/// Im Bericht nur „Kugel-1 …“, keine Ordner- oder Dateinamen.
/// </summary>
internal static class Stage3Measurement
{
    private const int RecallOnOpen = 0x40000;
    private const int RecallOnDataAccess = 0x400000;

    public static async Task<int> RunAsync(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        var catalog = Environment.GetEnvironmentVariable("LUMORA_STAGE3_CATALOG") ?? throw new InvalidOperationException("LUMORA_STAGE3_CATALOG fehlt.");
        var outRoot = Environment.GetEnvironmentVariable("LUMORA_STAGE3_OUT") ?? throw new InvalidOperationException("LUMORA_STAGE3_OUT fehlt.");
        Directory.CreateDirectory(outRoot);
        var command = args.Length > 0 ? args[0] : "list";
        var sets = LoadSets(catalog);
        switch (command)
        {
            case "list":
                foreach (var s in sets)
                {
                    Console.WriteLine($"{s.Label}: {s.Files.Count} Fotos, Aufnahmeart {s.Projection}");
                }

                return 0;
            case "render":
            {
                // render <Label> [jpeg|tiff] [own|codec] [keep]
                var label = args[1];
                var format = args.Length > 2 && args[2] == "tiff" ? WireOutputFormat.Tiff16 : WireOutputFormat.Jpeg;
                var codec = args.Length > 3 && args[3] == "codec";
                var keep = args.Contains("keep");
                var set = sets.Single(s => s.Label == label);
                var r = await RenderSetAsync(set, outRoot, format, codec, Environment.ProcessorCount, keep, CancellationToken.None);
                Console.WriteLine(JsonSerializer.Serialize(r, new JsonSerializerOptions { WriteIndented = true }));
                return r.Error is null ? 0 : 1;
            }

            case "stack":
            {
                // stack [Kugel] — alle Sätze einer Art nacheinander, Hintergrund-Kerne, niedrige Priorität
                var kind = args.Length > 1 ? args[1] : "Kugel";
                var threads = Math.Max(1, Environment.ProcessorCount / 2);
                var results = new List<SetResult>();
                var clock = Stopwatch.StartNew();
                foreach (var set in sets.Where(s => s.Label.StartsWith(kind, StringComparison.Ordinal)))
                {
                    var r = await RenderSetAsync(set, outRoot, WireOutputFormat.Jpeg, false, threads, false, CancellationToken.None);
                    results.Add(r);
                    Console.WriteLine($"{r.Label}: {(r.Error ?? "ok")} {r.Width}x{r.Height} {r.RenderSeconds:F0} s Spitze {r.RenderPeakGb:F2} GB Prüfung {r.Passed}");
                    File.WriteAllText(Path.Combine(outRoot, $"stapel-{kind}.json"), JsonSerializer.Serialize(new { results, totalSeconds = clock.Elapsed.TotalSeconds }, new JsonSerializerOptions { WriteIndented = true }));
                }

                return results.Any(r => r.Error is not null) ? 1 : 0;
            }

            case "profil":
            {
                // profil <Satz>: Vorschau mit und ohne DNG-Kameraprofil bzw. Grundkurve (Wirkung auf Helligkeit und Farbe)
                var set = sets.Single(x => x.Label == args[1]);
                var dir = Path.Combine(outRoot, "profil-" + set.Label);
                Directory.CreateDirectory(dir);
                RawDevelopSpec? baseSpec = null;
                foreach (var variant in new[] { "standard", "ohne-profil", "ohne-kurve" })
                {
                    await using var worker = await ImagingWorkerProcess.StartAsync(new ImagingWorkerOptions(), Path.Combine(dir, "temp"), Environment.ProcessorCount, null, CancellationToken.None);
                    var dev = baseSpec is null ? null : variant == "ohne-profil" ? baseSpec with { Profile = false } : baseSpec with { Tone = false };
                    var est = await worker.RunAsync<EstimateResult>(id => new EstimateRequest { Id = id, Sources = set.Files, DecodeEdge = 1600, Development = dev }, null, CancellationToken.None);
                    baseSpec ??= est.Development;
                    var path = Path.Combine(dir, variant + ".jpg");
                    await worker.RunAsync<ComposeResult>(id => new ComposeRequest
                    {
                        Id = id,
                        Settings = new ComposeSpec { Projection = (WireProjection)set.Projection, MaxOutputPixels = 5_000_000, SeamMegapixels = 0.12, Deghost = false },
                        OutputPath = path,
                    }, null, CancellationToken.None);
                    using var img = Load(path);
                    var st = ColorStats.Of(img);
                    Console.WriteLine($"{variant}: Belichtung {est.Development?.Exposure:F2}, " + string.Join(", ", st.Select(kv => $"{kv.Key} {kv.Value:F2}")));
                }

                return 0;
            }

            case "vorschau":
            {
                // vorschau <Satz> <Name>: Vorschau wie im Fenster (Entwicklung prüfen), Bild nach vorschau-<Satz>\<Name>.jpg
                var set = sets.Single(x => x.Label == args[1]);
                var dir = Path.Combine(outRoot, "vorschau-" + set.Label);
                Directory.CreateDirectory(dir);
                await using var worker = await ImagingWorkerProcess.StartAsync(new ImagingWorkerOptions(), Path.Combine(dir, "temp"), Environment.ProcessorCount, null, CancellationToken.None);
                await worker.RunAsync<EstimateResult>(id => new EstimateRequest { Id = id, Sources = set.Files, DecodeEdge = 1600 }, null, CancellationToken.None);
                var path = Path.Combine(dir, args[2] + ".jpg");
                await worker.RunAsync<ComposeResult>(id => new ComposeRequest
                {
                    Id = id,
                    Settings = new ComposeSpec { Projection = (WireProjection)set.Projection, MaxOutputPixels = 5_000_000, SeamMegapixels = 0.12, Deghost = false },
                    OutputPath = path,
                }, null, CancellationToken.None);
                using var img = Load(path);
                Console.WriteLine(args[2] + ": " + string.Join(", ", ColorStats.Of(img).Select(kv => $"{kv.Key} {kv.Value:F2}")));
                return 0;
            }

            case "stats":
            {
                // stats <Datei> …: Farbkennzahlen (wie Nachtrag 0.5.46 Nr. 8) einer vorhandenen Fassung, z. B. Spike Runde 2
                foreach (var file in args.Skip(1))
                {
                    using var img = Load(file);
                    var st = ColorStats.Of(img);
                    Console.WriteLine($"{Path.GetFileName(file)}: " + string.Join(", ", st.Select(kv => $"{kv.Key} {kv.Value:F3}")));
                }

                return 0;
            }

            case "thumb":
            {
                // thumb <Datei>: Vorschaubild wie Lumora (WIC, kurze Kante 400) — Zeit und Speicher bei einem großen TIFF
                var file = args[1];
                using var self = Process.GetCurrentProcess();
                var before = self.WorkingSet64;
                var sw = Stopwatch.StartNew();
                var bitmap = new System.Windows.Media.Imaging.BitmapImage();
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    bitmap.BeginInit();
                    bitmap.StreamSource = fs;
                    bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bitmap.DecodePixelHeight = 400;
                    bitmap.EndInit();
                }

                self.Refresh();
                Console.WriteLine($"Vorschaubild {bitmap.PixelWidth}x{bitmap.PixelHeight} in {sw.Elapsed.TotalSeconds:F1} s, Spitze {(self.PeakWorkingSet64 - before) / 1e6:F0} MB über dem Start");
                return 0;
            }

            default:
                Console.Error.WriteLine("render <Label> [jpeg|tiff] [own|codec] [keep] | stack [Art] | list | thumb <Datei>");
                return 1;
        }
    }

    // ------------------------------------------------------------------ Sätze aus der Katalog-Kopie

    internal sealed record Set(string Label, int Projection, List<SourceSpec> Files, string? Reference);

    internal static List<Set> LoadSets(string catalog)
    {
        var references = LoadReferences();
        var list = new List<Set>();
        using var db = new SqliteConnection($"Data Source={catalog};Mode=ReadOnly");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT s.Id, s.SuggestedProjection, fo.Name, fo.Path, f.Name, i.Position, c.GimbalYaw, c.GimbalPitch, c.GimbalRoll, c.FocalLength35
            FROM PhotoSeries s JOIN Folders fo ON fo.Id = s.FolderId
            JOIN PhotoSeriesItems i ON i.SeriesId = s.Id AND i.Origin <> 2
            JOIN Files f ON f.Id = i.FileId
            LEFT JOIN FileCaptureDetails c ON c.FileId = f.Id
            WHERE s.Kind = 1 ORDER BY s.SuggestedProjection, fo.Name, i.Position
            """;
        var rows = new List<(long Id, int Proj, string Folder, string FolderPath, string Name, int Pos, double? Yaw, double? Pitch, double? Roll, double? F35)>();
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                rows.Add((r.GetInt64(0), r.IsDBNull(1) ? 0 : r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5),
                    r.IsDBNull(6) ? null : r.GetDouble(6), r.IsDBNull(7) ? null : r.GetDouble(7), r.IsDBNull(8) ? null : r.GetDouble(8), r.IsDBNull(9) ? null : r.GetDouble(9)));
            }
        }

        var counters = new Dictionary<string, int>();
        foreach (var g in rows.Where(r => System.Text.RegularExpressions.Regex.IsMatch(r.Folder, @"^\d{3}_\d{4}$")).GroupBy(r => r.Id))
        {
            var first = g.First();
            var kind = first.Proj switch { 1 => "Kugel", 2 => "Zylinder", 3 => "Perspektive", 4 => "Vertikal", _ => "Auto" };
            counters[kind] = counters.GetValueOrDefault(kind) + 1;
            var files = g.OrderBy(x => x.Pos).Select((x, i) => new SourceSpec
            {
                Path = Path.Combine(x.FolderPath, x.Name),
                Index = i,
                Focal35 = x.F35,
                GimbalYaw = x.Yaw,
                GimbalPitch = x.Pitch,
                GimbalRoll = x.Roll,
            }).ToList();
            list.Add(new Set($"{kind}-{counters[kind]}", first.Proj, files, references.GetValueOrDefault(first.Folder)));
        }

        return list;
    }

    /// <summary>Vergleichsfassungen (Ordnername → Pfad) aus einer JSON-Datei in werkzeuge (nie im Repo).</summary>
    private static Dictionary<string, string> LoadReferences()
    {
        var path = Environment.GetEnvironmentVariable("LUMORA_STAGE3_REFERENCES");
        return path is not null && File.Exists(path)
            ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? []
            : [];
    }

    /// <summary>Lokal und kein Platzhalter (Offline, RecallOnOpen, RecallOnDataAccess = nie öffnen).</summary>
    internal static bool IsLocal(string path)
    {
        try
        {
            var a = (int)File.GetAttributes(path);
            return (a & ((int)FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess)) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ Rendern

    public sealed class SetResult
    {
        public string Label { get; set; } = string.Empty;

        public string? Error { get; set; }

        public int Sources { get; set; }

        public string Decoders { get; set; } = string.Empty;

        public double EstimateSeconds { get; set; }

        public double EstimatePeakGb { get; set; }

        public string Projection { get; set; } = string.Empty;

        public double RenderSeconds { get; set; }

        public double RenderPeakGb { get; set; }

        public double TotalSeconds { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        public int Bits { get; set; }

        public string Format { get; set; } = string.Empty;

        public long FileBytes { get; set; }

        public bool Passed { get; set; }

        public string Problems { get; set; } = string.Empty;

        public string Notes { get; set; } = string.Empty;

        public double ResidualMedianPx { get; set; }

        public double SeamNcc { get; set; }

        public Dictionary<string, double>? Stats { get; set; }

        public Dictionary<string, double>? ReferenceStats { get; set; }

        public double? DeltaEToReference { get; set; }

        public string? Small { get; set; }
    }

    internal static async Task<SetResult> RenderSetAsync(Set set, string outRoot, WireOutputFormat format, bool codec, int threads, bool keep, CancellationToken ct)
    {
        var result = new SetResult { Label = set.Label + (codec ? "-raw-erweiterung" : string.Empty), Sources = set.Files.Count, Format = format.ToString() };
        var total = Stopwatch.StartNew();
        if (set.Files.Any(f => !IsLocal(f.Path)))
        {
            result.Error = "Platzhalter oder fehlend — nicht geöffnet";
            return result;
        }

        var dir = Path.Combine(outRoot, result.Label);
        Directory.CreateDirectory(dir);
        var env = new Dictionary<string, string>();
        if (codec)
        {
            env[WorkerLimits.TestHooksVariable] = "1";
            env["LUMORA_IMAGING_RAW"] = "codec";
        }

        var options = new ImagingWorkerOptions { SilenceTimeout = TimeSpan.FromMinutes(20), Environment = env };
        var temp = Path.Combine(dir, "temp");
        try
        {
            EstimateResult estimate;
            await using (var worker = await ImagingWorkerProcess.StartAsync(options, temp, threads, null, ct))
            {
                var sw = Stopwatch.StartNew();
                estimate = await worker.RunAsync<EstimateResult>(id => new EstimateRequest { Id = id, Sources = set.Files, DecodeEdge = 1600 }, null, ct);
                result.EstimateSeconds = sw.Elapsed.TotalSeconds;
                result.EstimatePeakGb = estimate.PeakBytes / 1e9;
                result.Decoders = string.Join(",", estimate.Sources.GroupBy(s => s.Decoder + "/" + s.Bits).Select(g => $"{g.Key}×{g.Count()}"));
                var preview = await worker.RunAsync<ComposeResult>(id => new ComposeRequest
                {
                    Id = id,
                    Settings = new ComposeSpec { Projection = (WireProjection)set.Projection, MaxOutputPixels = 5_000_000, SeamMegapixels = 0.12, Deghost = false },
                    OutputPath = Path.Combine(dir, "vorschau.jpg"),
                }, null, ct);
                result.Projection = preview.Projection.ToString();
            }

            var output = Path.Combine(dir, "ergebnis" + (format == WireOutputFormat.Tiff16 ? ".tif" : ".jpg"));
            await using (var worker = await ImagingWorkerProcess.StartAsync(options, temp, threads, null, ct))
            {
                var sw = Stopwatch.StartNew();
                var rendered = await worker.RunAsync<ComposeResult>(id => new RenderRequest
                {
                    Id = id,
                    Sources = set.Files,
                    Alignment = estimate.Alignment,
                    Development = estimate.Development,
                    Settings = new ComposeSpec { Projection = (WireProjection)set.Projection, Scale = 1, SeamMegapixels = 0.5, Deghost = true },
                    OutputPath = output,
                    JpegQuality = 92,
                    Format = format,
                    MaxEdge = format == WireOutputFormat.Tiff16 ? WorkerLimits.MaxTiffEdge : WorkerLimits.MaxJpegEdge,
                    MaxBytes = Lumora.Imaging.Merge.MergeMemoryBudget.Budget(),
                }, Trace ? p => TraceStep(sw, p) : null, ct);
                result.RenderSeconds = sw.Elapsed.TotalSeconds;
                result.RenderPeakGb = rendered.PeakBytes / 1e9;
                result.Width = rendered.Width;
                result.Height = rendered.Height;
                result.Bits = rendered.Bits;
                result.Passed = rendered.Check.Passed;
                result.Problems = string.Join(",", rendered.Check.Problems);
                result.Notes = string.Join(",", rendered.Notes);
                result.ResidualMedianPx = rendered.Check.ResidualMedianPx;
                result.SeamNcc = rendered.Check.SeamNcc;
            }

            result.FileBytes = new FileInfo(output).Length;
            using (var full = Load(output))
            {
                result.Stats = ColorStats.Of(full);
                var small = Path.Combine(dir, "klein-3000.jpg");
                using var shrunk = ColorStats.Shrink(full, 3000);
                Cv2.ImEncode(".jpg", shrunk, out var jpeg, [(int)ImwriteFlags.JpegQuality, 90]);
                File.WriteAllBytes(small, jpeg);
                result.Small = Path.GetFileName(small);
            }

            if (set.Reference is { } reference && IsLocal(reference))
            {
                using var refImage = Load(reference);
                result.ReferenceStats = ColorStats.Of(refImage);
                result.DeltaEToReference = ColorStats.DeltaE(result.Stats!, result.ReferenceStats);
            }

            if (!keep)
            {
                File.Delete(output);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            result.Error = ex.GetType().Name + ": " + ex.Message;
        }
        finally
        {
            try
            {
                if (Directory.Exists(temp))
                {
                    Directory.Delete(temp, true);
                }
            }
            catch (IOException)
            {
            }

            result.TotalSeconds = total.Elapsed.TotalSeconds;
            File.WriteAllText(Path.Combine(dir, "kennzahlen.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        }

        return result;
    }

    /// <summary>„trace“: je Schritt den Arbeitsspeicher des Hilfsprozesses mitschreiben (wo liegt die Spitze?).</summary>
    private static bool Trace => Environment.GetEnvironmentVariable("LUMORA_STAGE3_TRACE") == "1";

    private static WorkerStep _lastStep = (WorkerStep)(-1);

    private static void TraceStep(Stopwatch sw, ProgressMessage p)
    {
        if (p.Step == _lastStep && p.Index % 4 != 0)
        {
            return;
        }

        _lastStep = p.Step;
        var worker = Process.GetProcessesByName("Lumora.Imaging.Worker").OrderByDescending(x => x.StartTime).FirstOrDefault();
        if (worker is null)
        {
            return;
        }

        worker.Refresh();
        Console.WriteLine($"  {sw.Elapsed.TotalSeconds,6:F1} s {p.Step,-9} {p.Index,3}/{p.Count,-3} Arbeitsspeicher {worker.WorkingSet64 / 1e9:F2} GB, privat {worker.PrivateMemorySize64 / 1e9:F2} GB, Spitze {worker.PeakWorkingSet64 / 1e9:F2} GB");
    }

    internal static Mat Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var m = Cv2.ImDecode(bytes, ImreadModes.Unchanged);
        if (m.Depth() == MatType.CV_16U)
        {
            var eight = new Mat();
            m.ConvertTo(eight, MatType.CV_8UC(m.Channels()), 1 / 257.0);
            m.Dispose();
            m = eight;
        }

        if (m.Channels() == 4)
        {
            var bgr = new Mat();
            Cv2.CvtColor(m, bgr, ColorConversionCodes.BGRA2BGR);
            m.Dispose();
            m = bgr;
        }

        return m;
    }
}

/// <summary>Kennzahlen wie Nachtrag 0.5.46 Nr. 8: L* Std (Kontrast), C* Mittel, mittlere Farbe (L*, a*, b*), abgeschnitten (Kanal 0/255).</summary>
internal static class ColorStats
{
    public static Mat Shrink(Mat full, int width)
    {
        var s = Math.Min(1.0, width / (double)full.Width);
        var small = new Mat();
        Cv2.Resize(full, small, new OpenCvSharp.Size(), s, s, InterpolationFlags.Area);
        return small;
    }

    public static unsafe Dictionary<string, double> Of(Mat full)
    {
        long clipped = 0, n = 0;
        int rows = full.Rows, cols = full.Cols;
        var data = (byte*)full.Data;
        var step = full.Step();
        for (var y = 0; y < rows; y++)
        {
            var row = data + y * step;
            for (var x = 0; x < cols; x++)
            {
                byte b = row[x * 3], g = row[x * 3 + 1], r = row[x * 3 + 2];
                if (b == 0 && g == 0 && r == 0)
                {
                    continue;
                }

                n++;
                if (b is 0 or 255 || g is 0 or 255 || r is 0 or 255)
                {
                    clipped++;
                }
            }
        }

        using var small = Shrink(full, 3000);
        using var f = new Mat();
        small.ConvertTo(f, MatType.CV_32FC3, 1 / 255.0);
        using var lab = new Mat();
        Cv2.CvtColor(f, lab, ColorConversionCodes.BGR2Lab);
        double sum = 0, sum2 = 0, cnt = 0, chroma = 0, sa = 0, sb = 0;
        int labRows = lab.Rows, labCols = lab.Cols;
        for (var y = 0; y < labRows; y++)
        {
            var row = (float*)lab.Ptr(y);
            for (var x = 0; x < labCols; x++)
            {
                double l = row[x * 3], a = row[x * 3 + 1], b = row[x * 3 + 2];
                if (l < 0.5 && Math.Abs(a) < 0.5 && Math.Abs(b) < 0.5)
                {
                    continue;
                }

                sum += l;
                sum2 += l * l;
                cnt++;
                chroma += Math.Sqrt(a * a + b * b);
                sa += a;
                sb += b;
            }
        }

        var mean = sum / cnt;
        return new Dictionary<string, double>
        {
            ["LMean"] = mean,
            ["LStd"] = Math.Sqrt(Math.Max(0, sum2 / cnt - mean * mean)),
            ["Chroma"] = chroma / cnt,
            ["A"] = sa / cnt,
            ["B"] = sb / cnt,
            ["Clipped"] = n > 0 ? clipped / (double)n : 0,
        };
    }

    public static double DeltaE(Dictionary<string, double> a, Dictionary<string, double> b)
        => Math.Sqrt(Math.Pow(a["LMean"] - b["LMean"], 2) + Math.Pow(a["A"] - b["A"], 2) + Math.Pow(a["B"] - b["B"], 2));
}
