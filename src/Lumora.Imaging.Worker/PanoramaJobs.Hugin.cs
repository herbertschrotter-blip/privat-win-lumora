using System.Diagnostics;
using OpenCvSharp;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Worker.Decoding;
using Lumora.Imaging.Worker.Output;
using Lumora.Imaging.Worker.Panorama;

namespace Lumora.Imaging.Worker;

/// <summary>
/// Arbeiten für „Mit Hugin rechnen“ (ADR-0078 Stufe 3 Teil C): Hugin rechnet in eigenen Prozessen (GPL, nicht eingebunden); der
/// Hilfsprozess liefert nur, was Lumora dazu beisteuert — die Quellen genau so gelesen wie für die eigene Kette (Vorbereiten) und
/// die Lumora-Nachbearbeitung des fertigen Hugin-Panoramas (Fertigstellen: Zuschnitt, Füllen, Tonwert-Angleich, Farbverstärkung,
/// Prüfung, Schreiben). Kein Pfad gelangt in Meldungen.
/// </summary>
internal sealed partial class PanoramaJobs
{
    /// <summary>Höchstens so viele Quellen zugleich lesen und schreiben (DNG in voller Auflösung: 2 — je ≈ 0,5 GB).</summary>
    private const int PrepareParallel = 4;

    public PrepareResult Prepare(PrepareRequest request, Action<WorkerStep, int, int> progress, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        // Sitzung der eigenen Kette freigeben: Hugin braucht den Speicher nicht hier, aber nichts soll doppelt liegen
        DisposeLook();
        DisposeSources();
        DisposePending();
        _alignment = null;
        Directory.CreateDirectory(request.OutputDir);
        var development = request.Development ?? PlanDevelopment(request.Sources, ct);
        var only = request.Only?.ToHashSet();
        var indices = Enumerable.Range(0, request.Sources.Count).Where(i => only is null || only.Contains(i)).ToList();
        var results = new PreparedSource?[request.Sources.Count];
        var smalls = new Mat?[request.Sources.Count];
        var heavyRaw = request.DecodeEdge == 0 && request.Sources.Any(s => Lumora.Imaging.Protocol.Raw.RawFormats.IsRaw(s.Path));
        var done = 0;
        try
        {
            Parallel.ForEach(indices, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(heavyRaw ? 2 : PrepareParallel, WorkerThreads.Count), CancellationToken = ct }, i =>
            {
                var spec = request.Sources[i];
                using var source = SourceReader.Read(spec, request.DecodeEdge, development, request.Sixteen, ct);
                ct.ThrowIfCancellationRequested();
                var name = PreparedName(i);
                WriteTiff(source.Image, Path.Combine(request.OutputDir, name));
                smalls[i] = ToneSample(source.Image);
                results[i] = new PreparedSource
                {
                    Index = spec.Index,
                    FileName = name,
                    Width = source.Image.Width,
                    Height = source.Image.Height,
                    FullWidth = source.FullSize.Width,
                    FullHeight = source.FullSize.Height,
                    Bits = Depth.Is16(source.Image) ? 16 : 8,
                    Decoder = source.Decoder,
                    Fallback = source.Fallback,
                    Focal35 = source.Meta.Focal35,
                    GimbalYaw = source.Meta.GimbalYaw,
                    GimbalPitch = source.Meta.GimbalPitch,
                    GimbalRoll = source.Meta.GimbalRoll,
                    HasCamera = source.Meta.HasCamera,
                };
                progress(WorkerStep.Load, Interlocked.Increment(ref done), indices.Count);
            });

            var samples = smalls.Where(m => m is not null).Select(m => m!).ToList();
            var tone = samples.Count > 0 ? ToneMatcher.Reference(samples) : null;
            return new PrepareResult
            {
                Id = request.Id,
                Sources = results.Where(r => r is not null).Select(r => r!).ToList(),
                Development = development,
                Tone = tone is null ? null : new ToneStatsSpec { Cdf = tone.Cdf, Chroma = tone.Chroma, LStd = tone.LStd },
                Seconds = clock.Elapsed.TotalSeconds,
                PeakBytes = PeakBytes(),
            };
        }
        finally
        {
            foreach (var m in smalls)
            {
                m?.Dispose();
            }
        }
    }

    /// <summary>ASCII-Name der vorbereiteten Quelle an Stelle <paramref name="i"/> der Anfrage.</summary>
    internal static string PreparedName(int i) => FormattableString.Invariant($"src{i:000}.tif");

    /// <summary>TIFF ohne Kompression (schnell zu schreiben und für die Hugin-Werkzeuge zu lesen), Unicode-sicher über .NET.</summary>
    private static void WriteTiff(Mat image, string path)
    {
        if (!Cv2.ImEncode(".tif", image, out var bytes, [(int)ImwriteFlags.TiffCompression, 1]))
        {
            throw new WorkerException(WorkerErrorCode.WriteFailed, "Quelle nicht als TIFF schreibbar.");
        }

        File.WriteAllBytes(path, bytes);
    }

    /// <summary>Verkleinerte 8-bit-Fassung für die Tonwert-Statistik (≈ 0,25 MP).</summary>
    private static Mat ToneSample(Mat image)
    {
        var f = Math.Min(1.0, Math.Sqrt(250_000.0 / Math.Max(1.0, image.Width * (double)image.Height)));
        var small = new Mat();
        Cv2.Resize(image, small, new Size(Math.Max(1, (int)Math.Round(image.Width * f)), Math.Max(1, (int)Math.Round(image.Height * f))), 0, 0, InterpolationFlags.Area);
        if (!Depth.Is16(small))
        {
            return small;
        }

        var eight = Depth.To8(small);
        small.Dispose();
        return eight;
    }

    /// <summary>
    /// Lumora-Nachbearbeitung eines Hugin-Panoramas: Deckung aus dem Alphakanal, Zuschnitt wie die eigene Kette, Füllen, Tonwert-Angleich,
    /// Farbverstärkung, Prüfung, Schreiben (bzw. Ausschnitte für LaMa).
    /// </summary>
    public ComposeResult Finish(FinishRequest request, Action<WorkerStep, int, int> progress, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        DisposePending();
        progress(WorkerStep.Finish, 0, 3);
        var (pano, coverage) = ReadWithCoverage(request.InputPath);
        if (request.DeleteInput)
        {
            TryDeleteFile(request.InputPath);
        }

        Mat? frame = null;
        Mat? fillMask = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            var notes = new List<string>(request.AlignmentNotes);
            var crop = FinishCrop(pano, coverage, request, notes, out var cropFraction, out var cropArea, out var uncovered, ref frame, ref fillMask, out var frameCrop, ct);
            progress(WorkerStep.Finish, 1, 3);
            Mat result;
            using (var view = new Mat(pano, crop))
            {
                result = view.Clone();
            }

            pano.Dispose();
            pano = result;
            if (fillMask is not null)
            {
                var cropped = new Mat(fillMask, crop).Clone();
                fillMask.Dispose();
                fillMask = cropped;
            }

            ct.ThrowIfCancellationRequested();
            var baseNotes = notes.ToList();
            var reference = request.Tone is { } t ? new ToneReference { Cdf = t.Cdf, Chroma = t.Chroma, LStd = t.LStd } : null;
            PanoComposer.ApplyLook(pano, reference, request.Settings, notes, ct);
            progress(WorkerStep.Finish, 2, 3);
            var check = FinishCheck(request, cropFraction, cropArea, uncovered);
            if (request.Bits == 16 && !Depth.Is16(pano))
            {
                notes.Add("bits:8");
            }

            var outcome = new ComposeOutcome
            {
                Image = pano,
                FullWidth = (int)Math.Round(crop.Width / Math.Max(1e-6, request.Scale)),
                FullHeight = (int)Math.Round(crop.Height / Math.Max(1e-6, request.Scale)),
                Scale = request.Scale,
                FullPeakBytes = request.FullPeakBytes,
                Check = check,
                Notes = notes,
                Projection = request.Projection,
                BaseNotes = baseNotes,
                UncoveredInCrop = uncovered,
                FillMask = fillMask,
                Equirect = request.FullSphere,
                Bits = Depth.Is16(pano) ? 16 : 8,
            };
            fillMask = null;
            pano = null!;
            var target = new OutputTarget(request.Id, request.OutputPath, request.Format, request.JpegQuality);
            PreviewFrame? previewFrame = null;
            if (request.FramePath is { Length: > 0 } framePath && frame is not null)
            {
                JpegOutput.Write(frame, framePath, 80);
                previewFrame = new PreviewFrame { Path = framePath, Width = frame.Width, Height = frame.Height, CropX = frameCrop.X, CropY = frameCrop.Y, CropWidth = frameCrop.Width, CropHeight = frameCrop.Height };
            }

            if (request.ExternalFill && outcome.FillMask is { } mask && Cv2.CountNonZero(mask) > 0)
            {
                var patches = GapFiller.Export(outcome.Image, mask, outcome.Equirect, request.OutputPath + ".fill");
                if (patches.Count > 0)
                {
                    var waiting = Result(request.Id, request.OutputPath, outcome, clock) with { AwaitingFill = true, FillPatches = patches.Select(p => p.Spec).ToList(), Format = request.Format };
                    _pending = new PendingRender(outcome, target, patches, clock);
                    return waiting;
                }
            }

            try
            {
                progress(WorkerStep.Write, 0, 1);
                Write(outcome.Image, target);
                return Result(request.Id, request.OutputPath, outcome, clock) with { Format = request.Format, Frame = previewFrame };
            }
            finally
            {
                outcome.Dispose();
            }
        }
        finally
        {
            pano?.Dispose();
            coverage.Dispose();
            frame?.Dispose();
            fillMask?.Dispose();
        }
    }

    /// <summary>
    /// Liest das Hugin-Panorama (TIFF, 8 oder 16 bit, mit Alphakanal = Deckung) Unicode-sicher; ohne Alphakanal gilt alles nicht Schwarze
    /// als gedeckt.
    /// </summary>
    private static (Mat Image, Mat Coverage) ReadWithCoverage(string path)
    {
        Mat decoded;
        try
        {
            using var buffer = ReadFileToMat(path);
            decoded = Cv2.ImDecode(buffer, ImreadModes.Unchanged);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OpenCVException)
        {
            throw new WorkerException(WorkerErrorCode.SourceUnreadable, "Hugin-Ergebnis nicht lesbar: " + ex.GetType().Name, ex);
        }

        if (decoded.Empty())
        {
            decoded.Dispose();
            throw new WorkerException(WorkerErrorCode.SourceUnreadable, "Hugin-Ergebnis nicht lesbar.");
        }

        var coverage = new Mat();
        Mat color;
        if (decoded.Channels() == 4)
        {
            using var alpha = decoded.ExtractChannel(3);
            Cv2.Threshold(alpha, alpha, Depth.Is16(alpha) ? 32767 : 127, 255, ThresholdTypes.Binary);
            alpha.ConvertTo(coverage, MatType.CV_8UC1);
            color = new Mat();
            Cv2.CvtColor(decoded, color, ColorConversionCodes.BGRA2BGR);
            decoded.Dispose();
        }
        else
        {
            color = decoded.Channels() == 3 ? decoded : ToBgr(decoded);
            using var gray = new Mat();
            Cv2.CvtColor(color, gray, ColorConversionCodes.BGR2GRAY);
            Cv2.Threshold(gray, gray, 0, 255, ThresholdTypes.Binary);
            gray.ConvertTo(coverage, MatType.CV_8UC1);
        }

        return (color, coverage);

        static Mat ToBgr(Mat m)
        {
            var bgr = new Mat();
            Cv2.CvtColor(m, bgr, ColorConversionCodes.GRAY2BGR);
            m.Dispose();
            return bgr;
        }
    }

    /// <summary>
    /// Datei in einen nativen Puffer lesen (große TIFF über 2 GB passen in kein .NET-Array): 1 × n bis 2 GB, darüber Zeilen zu 1 MB —
    /// <c>imdecode</c> liest einen zusammenhängenden Puffer; überzählige Null-Bytes am Ende stören den TIFF-Leser nicht.
    /// </summary>
    private static unsafe Mat ReadFileToMat(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        var length = stream.Length;
        if (length <= 0)
        {
            throw new IOException("Leere Datei.");
        }

        const int cols = 1 << 20;
        var buffer = length <= int.MaxValue
            ? new Mat(1, (int)length, MatType.CV_8UC1)
            : new Mat((int)((length + cols - 1) / cols), cols, MatType.CV_8UC1, Scalar.All(0));
        try
        {
            var target = (byte*)buffer.Data;
            long read = 0;
            while (read < length)
            {
                var n = stream.Read(new Span<byte>(target + read, (int)Math.Min(1 << 24, length - read)));
                if (n <= 0)
                {
                    throw new EndOfStreamException();
                }

                read += n;
            }

            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    /// <summary>Zuschnitt wie in der eigenen Kette (<see cref="PanoComposer"/>), auf der Deckung des Hugin-Panoramas.</summary>
    private static Rect FinishCrop(Mat pano, Mat coverage, FinishRequest request, List<string> notes, out double cropFraction, out double cropArea, out long uncovered,
        ref Mat? frame, ref Mat? fillMask, out Rect frameCrop, CancellationToken ct)
    {
        frameCrop = default;
        using var raw = new Mat();
        Cv2.Threshold(coverage, raw, 0, 255, ThresholdTypes.Binary);
        var bounds = Cv2.BoundingRect(raw);
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            throw new WorkerException(WorkerErrorCode.NotEnoughOverlap, "Hugin-Ergebnis ohne gedeckte Fläche.");
        }

        Rect crop;
        if (request.FullSphere)
        {
            PanoComposer.Close(coverage);
            crop = new Rect(0, 0, pano.Width, pano.Height);
            uncovered = PanoComposer.CountUncovered(raw, crop);
            using var holes = new Mat();
            Cv2.Threshold(coverage, holes, 0, 255, ThresholdTypes.BinaryInv);
            GapFiller.FillEquirect(pano, holes, ct);
            if (request.ExternalFill && Cv2.CountNonZero(holes) > 0)
            {
                fillMask = holes.Clone();
            }

            cropFraction = 1;
            cropArea = 1;
            return crop;
        }

        if (request.Settings.Crop == WireCrop.Straight)
        {
            using var safe = PanoComposer.SafeCoverage(raw, PanoComposer.CropMargin(pano), request.Wraps);
            crop = PanoComposer.TrimToCovered(safe, request.Wraps ? PanoComposer.Crop360(safe) : PanoComposer.CropInner(safe));
            if (crop.Width <= 0 || crop.Height <= 0)
            {
                cropFraction = 0;
                cropArea = 0;
                uncovered = PanoComposer.CountUncovered(raw, bounds);
                return bounds;
            }

            crop = LimitBand(crop, request, notes);
            uncovered = PanoComposer.CountUncovered(raw, crop);
            if (request.FramePath is not null)
            {
                frame = new Mat(pano, bounds).Clone();
                using (var cov = new Mat(raw, bounds))
                {
                    PanoComposer.HatchGaps(frame, cov);
                }

                frameCrop = new Rect(crop.X - bounds.X, crop.Y - bounds.Y, crop.Width, crop.Height);
            }
        }
        else
        {
            PanoComposer.Close(coverage);
            crop = Cv2.BoundingRect(coverage);
            if (crop.Width <= 0 || crop.Height <= 0)
            {
                crop = bounds;
            }

            uncovered = PanoComposer.CountUncovered(raw, crop);
            using var view = new Mat(pano, crop);
            using var mc = new Mat(coverage, crop);
            using var holes = new Mat();
            Cv2.Threshold(mc, holes, 0, 255, ThresholdTypes.BinaryInv);
            if (request.Settings.Crop == WireCrop.Fill)
            {
                GapFiller.Fill(view, holes, wrap: request.Wraps && crop.Width == pano.Width, ct);
                if (request.ExternalFill && Cv2.CountNonZero(holes) > 0)
                {
                    fillMask = new Mat(pano.Size(), MatType.CV_8UC1, Scalar.All(0));
                    using var target = new Mat(fillMask, crop);
                    holes.CopyTo(target);
                }
            }
            else if (request.FramePath is not null || request.Settings.MaxOutputPixels > 0)
            {
                // „Ungeschnitten“ in der Vorschau: Lücken schraffiert statt schwarz (gespeichert wird ohne Schraffur)
                using var cov = new Mat(raw, crop);
                PanoComposer.HatchGaps(view, cov);
            }
        }

        var extent = Math.Max(1.0, request.ImageExtentPx);
        cropFraction = (request.Vertical ? crop.Width : crop.Height) / extent;
        cropArea = crop.Width * (double)crop.Height / (bounds.Width * (double)bounds.Height);
        return crop;
    }

    /// <summary>
    /// Kugel als Horizontstreifen: höchstens <see cref="PanoComposer.MaxBandDeg"/> hoch (≈ 4,5 : 1 wie die Photoshop-Ergebnisse); läge der
    /// Horizont unter der Mitte des oben beginnenden Streifens, liegt er bei <see cref="PanoComposer.BandHorizonShare"/> von oben.
    /// </summary>
    internal static Rect LimitBand(Rect crop, FinishRequest request, List<string> notes)
    {
        if (request.HorizonRow <= 0 || request.PixelsPerDegree <= 0 || !request.Wraps)
        {
            return crop;
        }

        var maxRows = (int)Math.Round(PanoComposer.MaxBandDeg * request.PixelsPerDegree);
        if (crop.Height <= maxRows)
        {
            return crop;
        }

        var top = crop.Y;
        if (request.HorizonRow - top > maxRows / 2.0)
        {
            top = (int)Math.Round(request.HorizonRow - PanoComposer.BandHorizonShare * maxRows);
        }

        top = Math.Clamp(top, crop.Y, crop.Bottom - maxRows);
        notes.Add("band:" + PanoComposer.MaxBandDeg.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return new Rect(crop.X, top, crop.Width, maxRows);
    }

    private static QualityCheck FinishCheck(FinishRequest request, double cropFraction, double cropArea, long uncovered)
    {
        var problems = new List<string>(request.AlignmentProblems);
        if (!request.FullSphere && request.Settings.Crop == WireCrop.Straight && cropFraction < 0.45)
        {
            problems.Add("crop-height");
        }

        if (!request.FullSphere && request.Settings.Crop == WireCrop.Straight && cropArea < 0.55)
        {
            problems.Add("crop-size");
        }

        return new QualityCheck
        {
            Passed = problems.Count == 0,
            Problems = problems.Distinct().ToList(),
            ResidualMedianPx = request.ResidualMedianPx,
            ResidualP90Px = request.ResidualP90Px,
            CropHeightFraction = Math.Round(cropFraction, 3),
            CropAreaFraction = Math.Round(cropArea, 3),
            UncoveredPixels = uncovered,
            UsedImages = request.UsedImages,
            TotalImages = request.TotalImages,
        };
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Temp-Ordner des Katalogs, Lumora räumt ihn mit der Sitzung
        }
    }
}
