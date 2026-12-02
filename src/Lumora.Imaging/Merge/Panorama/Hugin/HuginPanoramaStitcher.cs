using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Worker;

namespace Lumora.Imaging.Merge.Panorama.Hugin;

/// <summary>
/// „Mit Hugin rechnen“ (ADR-0078 Abnahme 2026-11-18 Nr. 2, Stufe 3 Teil C): zweite Umsetzung von <see cref="IPanoramaStitcher"/>. Hugin
/// (GPL) wird nie eingebunden — seine Kommandozeilen-Werkzeuge laufen als eigene Prozesse (<see cref="IHuginProcessRunner"/>), Lumora
/// liefert die Quellen (vorbereitet vom Hilfsprozess: gleiche Lesewege und Farbe wie die eigene Kette, ASCII-Namen) und die
/// Nachbearbeitung (Zuschnitt, Füllen, Tonwert-Angleich, Farbe kräftiger, Prüfung, Format — ebenfalls im Hilfsprozess).
/// <para>
/// Ausrichten (einmal je Vorschau-Sitzung): Projekt mit Bildwinkel aus der Brennweite und Startlage aus den Gimbal-Winkeln, <c>cpfind</c>
/// (mit Gimbal <c>--prealigned</c> und Celeste gegen Wolken, sonst <c>--multirow</c>), <c>cpclean</c>, <c>linefind</c>, nur die größte
/// zusammenhängende Gruppe, ohne Gimbal erst paarweise (<c>autooptimiser -p</c>), dann <c>autooptimiser -a -l -s</c>, zweimal Ausreißer
/// entfernen und nachoptimieren, getrennt die Belichtung (<c>-m</c>, Scheitern geduldet), Restfehler aus <c>checkpto</c>. Zusammensetzen
/// (beliebig oft): <c>pano_modify</c> (Projektion, Bildwinkel, Leinwand), <c>nona</c>, <c>enblend</c>, Fertigstellen. Volle Auflösung aus
/// dem gespeicherten Projekt in einem frischen Lauf (keine zweite Ausrichtung).
/// </para>
/// </summary>
public sealed class HuginPanoramaStitcher(IImagingWorkerHost host, IHuginRuntime runtime, ILogger<HuginPanoramaStitcher>? logger = null) : IPanoramaStitcher
{
    /// <summary>Lange Kante der Quellen beim Ausrichten (cpfind halbiert intern → ≈ 1 500 px wie die Arbeitsgröße der eigenen Kette).</summary>
    public const int EstimateEdge = 3000;

    /// <summary>
    /// Hugin in der versteckten Bibliothek erlaubt (ADR-0078 Punkt 13 verlangte den Beleg, dass es nichts außerhalb des Containers schreibt):
    /// mit TEMP/TMP auf den Arbeitsordner schrieben die Werkzeuge in der nativen Prüfung nichts außerhalb, Abstürze erzeugen dank
    /// <see cref="HuginProcessJob"/> keinen Fehlerbericht (Nachtrag 0.5.58). Auf false gesetzt, meldet die Sitzung „gesperrt“.
    /// </summary>
    public const bool AllowedInHiddenLibrary = true;

    private readonly ILogger _logger = logger ?? (ILogger)NullLogger<HuginPanoramaStitcher>.Instance;

    public IHuginRuntime Runtime => runtime;

    public async Task<IPanoramaStitchSession> OpenSessionAsync(int threads, CancellationToken ct)
    {
        var status = runtime.GetStatus();
        if (!status.IsReady)
        {
            throw new MergeException(status.Reason ?? MergeTexts.HuginNotInstalled);
        }

        var runner = runtime.CreateRunner();
        var work = runtime.CreateWorkDirectory(host.WorkRoot) ?? throw new MergeException(MergeTexts.HuginTempUnsupported);
        ImagingWorkerProcess? worker = null;
        try
        {
            worker = await host.StartAsync(threads, ct).ConfigureAwait(false);
            var control = new HuginJobControl(threads, threads < Environment.ProcessorCount);
            return new Session(new HuginPipeline(worker, runner, control, work, status.Version ?? string.Empty, _logger));
        }
        catch
        {
            // Start gescheitert bzw. abgebrochen: nichts zurücklassen (Hilfsprozess, Arbeitsordner)
            if (worker is not null)
            {
                await worker.DisposeAsync().ConfigureAwait(false);
            }

            HuginPipeline.DeleteDirectory(work, _logger);
            throw;
        }
    }

    public async Task<ComposeResult> RenderAsync(RenderRequestData request, Action<ProgressMessage>? progress, int threads, Action<Action<int>>? started, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var spec = request.Alignment.Hugin ?? throw new MergeException("Das Rezept enthält keine Hugin-Ausrichtung.");
        var status = runtime.GetStatus();
        if (!status.IsReady)
        {
            throw new MergeException(status.Reason ?? MergeTexts.HuginNotInstalled);
        }

        var runner = runtime.CreateRunner();
        var work = runtime.CreateWorkDirectory(host.WorkRoot) ?? throw new MergeException(MergeTexts.HuginTempUnsupported);
        ImagingWorkerProcess? worker = null;
        try
        {
            worker = await host.StartAsync(threads, ct).ConfigureAwait(false);
            var control = new HuginJobControl(threads, threads < Environment.ProcessorCount);
            var w = worker;
            started?.Invoke(t =>
            {
                w.SetThreads(t);
                control.SetThreads(t);
            });
            var pipeline = new HuginPipeline(worker, runner, control, work, status.Version ?? string.Empty, _logger);
            return await pipeline.RenderAsync(request, spec, progress, ct).ConfigureAwait(false);
        }
        finally
        {
            // erst den Hilfsprozess beenden (er kann das Panorama noch offen haben), dann den Arbeitsordner löschen
            if (worker is not null)
            {
                await worker.DisposeAsync().ConfigureAwait(false);
            }

            HuginPipeline.DeleteDirectory(work, _logger);
        }
    }

    private sealed class Session(HuginPipeline pipeline) : IPanoramaStitchSession
    {
        public bool IsAlive => pipeline.IsAlive;

        public Task<EstimateResult> EstimateAsync(IReadOnlyList<SourceSpec> sources, int decodeEdge, int seed, Action<ProgressMessage>? progress, CancellationToken ct)
            => pipeline.EstimateAsync(sources, progress, ct);

        public Task<ComposeResult> ComposeAsync(ComposeSpec settings, string outputPath, int jpegQuality, Action<ProgressMessage>? progress, CancellationToken ct, string? framePath = null)
            => pipeline.ComposePreviewAsync(settings, outputPath, jpegQuality, framePath, progress, ct);

        public void SetThreads(int threads) => pipeline.SetThreads(threads);

        public async ValueTask DisposeAsync()
        {
            await pipeline.Worker.DisposeAsync().ConfigureAwait(false);
            // ein abgebrochenes Werkzeug endet erst mit seinem Prozessbaum: vorher gelöscht, blieb der Arbeitsordner gesperrt liegen (S9)
            await pipeline.WaitIdleAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            pipeline.DeleteWorkDirectory();
        }
    }
}

/// <summary>Ablauf eines Hugin-Laufs (eine Vorschau-Sitzung bzw. ein Rendern) in einem eigenen Arbeitsordner.</summary>
internal sealed class HuginPipeline(ImagingWorkerProcess worker, IHuginProcessRunner runner, HuginJobControl control, string workDir, string version, ILogger logger)
{
    /// <summary>Ausreißer entfernen und nachoptimieren (je <c>cpclean -w -s</c> + <c>autooptimiser</c>).</summary>
    private const int PruneRounds = 2;

    /// <summary>
    /// Bis zu dieser langen Kante sucht <c>cpfind</c> Merkmale in voller Größe (<c>--fullscale</c>); sonst halbiert es die Quellen (aus
    /// 3 000 px werden ≈ 1 500 px, die Arbeitsgröße der eigenen Kette).
    /// </summary>
    internal const int FullScaleEdge = 1600;

    private PrepareResult? _prepared;
    private List<PreparedSource> _used = [];
    private PtoProject? _optimized;
    private EstimateResult? _estimate;
    private List<string> _problems = [];
    private string? _lastPano;
    private ComposeSpec? _lastKey;
    private FinishRequest? _lastFinish;

    public ImagingWorkerProcess Worker => worker;

    public bool IsAlive => !worker.HasExited;

    public void SetThreads(int threads)
    {
        worker.SetThreads(threads);
        control.SetThreads(threads);
    }

    // ------------------------------------------------------------------ Ausrichten

    /// <summary>
    /// Ausrichten. Ohne Gimbal-Winkel bis zu <see cref="AlignRetries"/>-mal neu, solange der Restfehler die Prüfung nicht besteht (Nachtrag
    /// 0.5.59 T): <c>cpfind</c> wählt die Kontrollpunkte mit Zufall (gemessen: 107–114 Punkte bei denselben Quellen, auch mit einem Kern), und
    /// ohne Startlage landet die Optimierung dann gelegentlich in einer gekippten Kette (Restfehler 4–64 px statt 0,3 px), die auch die
    /// Ausreißer-Runden nicht lösen — gemessen bei etwa jedem vierten Lauf, unabhängig vom vorigen. Die weiteren Läufe suchen mit mehr
    /// RANSAC-Durchgängen; behalten wird die Ausrichtung mit dem kleinsten Restfehler. Mit Gimbal (Drohne) bleibt es bei einem Lauf — er kostet
    /// dort Minuten.
    /// </summary>
    public async Task<EstimateResult> EstimateAsync(IReadOnlyList<SourceSpec> sources, Action<ProgressMessage>? progress, CancellationToken ct)
    {
        var best = await EstimateOnceAsync(sources, again: false, progress, ct).ConfigureAwait(false);
        if (best.Alignment.UsedGimbal)
        {
            return best;
        }

        for (var attempt = 1; attempt <= AlignRetries && _problems.Contains("residual"); attempt++)
        {
            logger.LogInformation("Hugin: Restfehler {Median:0.0} px zu groß — neu ausrichten ({Attempt}/{Retries}, cpfind wählt mit Zufall)",
                best.Alignment.ResidualMedianPx, attempt, AlignRetries);
            var kept = (_estimate, _optimized, _used, _problems);
            EstimateResult? next = null;
            try
            {
                next = await EstimateOnceAsync(sources, again: true, progress, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ImagingWorkerException or HuginToolException && !ct.IsCancellationRequested)
            {
                // ein gescheiterter weiterer Lauf (zu wenige Merkmale, Zeitgrenze) nimmt die erste, brauchbare Ausrichtung nicht mit
                logger.LogInformation("Hugin: weiterer Ausrichtungs-Lauf gescheitert ({Type}) — es bleibt der vorige", ex.GetType().Name);
            }

            if (next is not null && Better(next, _problems, best, kept._problems))
            {
                best = next;
            }
            else
            {
                (_estimate, _optimized, _used, _problems) = kept;
            }
        }

        return best;
    }

    /// <summary>
    /// Besser ist ein Lauf mit weniger Problemen der Prüfung, bei gleich vielen einer, der nicht mehr Fotos auslässt und den kleineren
    /// Restfehler hat (ein kleinerer Restfehler allein kann von ausgelassenen Fotos kommen).
    /// </summary>
    internal static bool Better(EstimateResult next, IReadOnlyCollection<string> nextProblems, EstimateResult best, IReadOnlyCollection<string> bestProblems)
        => nextProblems.Count != bestProblems.Count
            ? nextProblems.Count < bestProblems.Count
            : next.Alignment.Dropped.Count <= best.Alignment.Dropped.Count && next.Alignment.ResidualMedianPx <= best.Alignment.ResidualMedianPx;

    /// <summary>Weitere Ausrichtungs-Läufe ohne Gimbal, solange der Restfehler zu groß ist (bei ¼ Fehlschlag je Lauf bleiben ≈ 1,5 %).</summary>
    internal const int AlignRetries = 2;

    private async Task<EstimateResult> EstimateOnceAsync(IReadOnlyList<SourceSpec> sources, bool again, Action<ProgressMessage>? progress, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        _estimate = null;
        _optimized = null;
        if (!again || _prepared is null)
        {
            ResetCompose();
            ClearFiles("*");
            _prepared = await worker.RunAsync<PrepareResult>(id => new PrepareRequest
            {
                Id = id,
                Sources = sources,
                DecodeEdge = HuginPanoramaStitcher.EstimateEdge,
                OutputDir = workDir,
                Sixteen = false,
            }, progress, ct).ConfigureAwait(false);
        }

        var prepared = _prepared.Sources.ToList();
        if (prepared.Count < MergeLimits.MinSources)
        {
            throw new ImagingWorkerException(ImagingFailure.Error, "Zu wenige lesbare Quellen.", WorkerErrorCode.NotEnoughOverlap);
        }

        var notes = new List<string> { "hugin" };
        var gimbal = prepared.All(s => s.GimbalYaw is not null && s.GimbalPitch is not null);
        var reference = gimbal ? prepared[0].GimbalYaw!.Value : 0;
        var images = prepared.Select(s =>
        {
            var focal = s.Focal35;
            return new HuginImage(s.FileName, s.Width, s.Height, HuginGeometry.HfovFromFocal35(focal ?? HuginGeometry.DefaultFocal35, s.Width, s.Height),
                gimbal ? HuginGeometry.RelativeYaw(s.GimbalYaw!.Value, reference) : 0,
                gimbal ? s.GimbalPitch!.Value : 0,
                gimbal ? s.GimbalRoll ?? 0 : 0);
        }).ToList();
        if (prepared.Any(s => s.Focal35 is null))
        {
            notes.Add("focal-estimated");
        }

        if (gimbal)
        {
            notes.Add("gimbal");
            notes.Add("hugin-celeste");
        }

        HuginGeometry.CreateProject(images).Save(Path.Combine(workDir, "project.pto"));
        var n = prepared.Count;
        var analyzed = 0;
        var cpfind = new List<string>(gimbal ? ["--prealigned", "--celeste"] : ["--multirow"]);
        if (prepared.Max(s => Math.Max(s.Width, s.Height)) <= FullScaleEdge)
        {
            cpfind.Add("--fullscale"); // kleine Quellen nicht noch einmal halbieren (zu wenige Merkmale)
        }

        if (again)
        {
            // weiterer Versuch: mehr RANSAC-Durchgänge (Standard 1 000) — robustere Paare und andere Punkte als im ersten Lauf
            cpfind.Add("--ransaciter=10000");
        }

        cpfind.AddRange(["--ncores=" + control.Threads.ToString(CultureInfo.InvariantCulture), "-o", "cp.pto", "project.pto"]);
        Report(progress, WorkerStep.Features, 0, n);
        await RunAsync("cpfind", cpfind, Minutes(5 + n), line =>
        {
            if (line.Contains("Analyzing image", StringComparison.Ordinal))
            {
                Report(progress, WorkerStep.Features, Interlocked.Increment(ref analyzed), n);
            }
        }, ct).ConfigureAwait(false);
        Report(progress, WorkerStep.Match, 0, 3);
        await RunAsync("cpclean", ["-o", "clean.pto", "cp.pto"], Minutes(5 + n / 2), null, ct).ConfigureAwait(false);
        Report(progress, WorkerStep.Match, 1, 3);
        await RunAsync("linefind", ["-o", "lines.pto", "clean.pto"], Minutes(5 + n / 2), null, ct).ConfigureAwait(false);
        Report(progress, WorkerStep.Match, 2, 3);

        // nur die größte zusammenhängende Gruppe (Bilder ohne gemeinsame Merkmale fallen weg wie in der eigenen Kette)
        var lines = PtoProject.Load(Path.Combine(workDir, "lines.pto"));
        lines.NormalizeImageNames();
        var keep = HuginGeometry.LargestConnectedGroup(lines);
        if (keep.Count < MergeLimits.MinSources || HuginGeometry.CountControlPoints(lines) == 0)
        {
            throw new ImagingWorkerException(ImagingFailure.Error, "Hugin hat keine gemeinsamen Merkmale gefunden.", WorkerErrorCode.NotEnoughOverlap);
        }

        lines.KeepImages(keep).Save(Path.Combine(workDir, "kept.pto"));
        _used = keep.Select(k => prepared[k]).ToList();
        Report(progress, WorkerStep.Bundle, 0, PruneRounds + 3);
        var start = "kept.pto";
        if (!gimbal)
        {
            // ohne Gimbal: Startlage paarweise vom ersten Bild aus (sonst bleibt die Optimierung bei falschen Treffern hängen)
            await RunAsync("autooptimiser", ["-p", "-o", "init.pto", "kept.pto"], Minutes(5 + n), null, ct).ConfigureAwait(false);
            start = "init.pto";
        }

        await RunAsync("autooptimiser", ["-a", "-l", "-s", "-o", "opt.pto", start], Minutes(10 + n), null, ct).ConfigureAwait(false);
        if (prepared.Any(s => s.Focal35 is null))
        {
            await TryOptimizeViewAsync(keep.Count, ct).ConfigureAwait(false);
        }

        for (var round = 1; round <= PruneRounds; round++)
        {
            // Ausreißer (falsche Treffer) entfernen und nachoptimieren — aber nie so, dass ein Foto seine letzte Verbindung verliert:
            // „cpclean -w“ misst am ganzen Panorama und kann einem schwach verbundenen Paar alle Punkte nehmen; in einer Kette fielen dann
            // ganze Teile weg (vermutete Ursache, als im Integrations-Test mit fünf Ansichten gelegentlich zwei Fotos fehlten)
            Report(progress, WorkerStep.Bundle, round, PruneRounds + 3);
            await RunAsync("cpclean", ["-w", "-s", "-o", "pruned.pto", "opt.pto"], Minutes(5 + n / 2), null, ct).ConfigureAwait(false);
            var pruned = PtoProject.Load(Path.Combine(workDir, "pruned.pto"));
            pruned.NormalizeImageNames();
            if (HuginGeometry.LargestConnectedGroup(pruned).Count < _used.Count)
            {
                logger.LogDebug("Hugin: Ausreißer-Runde {Round} hätte Fotos getrennt — ohne sie weiter", round);
                break;
            }

            await RunAsync("autooptimiser", ["-a", "-l", "-s", "-o", "opt.pto", "pruned.pto"], Minutes(10 + n), null, ct).ConfigureAwait(false);
        }

        // Ausreißer-Entfernung kann ein Bild von allen Nachbarn trennen: nur die größte zusammenhängende Gruppe behalten
        var afterPrune = PtoProject.Load(Path.Combine(workDir, "opt.pto"));
        afterPrune.NormalizeImageNames();
        var group = HuginGeometry.LargestConnectedGroup(afterPrune);
        if (group.Count < _used.Count)
        {
            if (group.Count < MergeLimits.MinSources)
            {
                throw new ImagingWorkerException(ImagingFailure.Error, "Hugin hat zu wenige gemeinsame Merkmale gefunden.", WorkerErrorCode.NotEnoughOverlap);
            }

            afterPrune.KeepImages(group).Save(Path.Combine(workDir, "regroup.pto"));
            await RunAsync("autooptimiser", ["-a", "-l", "-s", "-o", "opt.pto", "regroup.pto"], Minutes(10 + n), null, ct).ConfigureAwait(false);
            _used = group.Select(k => _used[k]).ToList();
        }

        // Belichtung, Weißabgleich und Vignettierung (Hugins photometrische Optimierung) erst auf der fertigen Lage; scheitert sie, ohne
        Report(progress, WorkerStep.Exposure, 0, 1);
        if (await TryRunAsync("autooptimiser", ["-m", "-o", "photo.pto", "opt.pto"], Minutes(10 + n), ct).ConfigureAwait(false))
        {
            File.Copy(Path.Combine(workDir, "photo.pto"), Path.Combine(workDir, "opt.pto"), overwrite: true);
            notes.Add("photometric");
        }

        var dropped = Enumerable.Range(0, n).Where(i => !_used.Contains(prepared[i])).ToList();
        var check = await RunAsync("checkpto", ["opt.pto"], Minutes(2), null, ct, anyExitCode: true).ConfigureAwait(false);
        var optimized = PtoProject.Load(Path.Combine(workDir, "opt.pto"));
        optimized.NormalizeImageNames();
        var cps = HuginGeometry.CountControlPoints(optimized);
        var stats = HuginGeometry.ParseCheckpto(check.Output) ?? (0, 0, 0);
        _optimized = optimized.WithoutControlPoints();

        // Restfehler in Pixeln bei voller Auflösung (Quellen wurden fürs Ausrichten verkleinert gelesen)
        var scale = _used.Average(s => s.FullWidth / (double)Math.Max(1, s.Width));
        var median = stats.Mean * scale;
        var p90 = (stats.Mean + 1.28 * stats.Std) * scale;
        var used = _used.Count;
        _problems = Problems(median, p90, _used, used, n);
        if (dropped.Count > 0)
        {
            notes.Add("dropped:" + dropped.Count.ToString(CultureInfo.InvariantCulture));
        }

        var suggested = HuginGeometry.Suggest(_optimized, GimbalAngles(_used, gimbal), out var reason, out var is360);
        notes.Add("suggest:" + reason);
        logger.LogInformation("Hugin: ausgerichtet ({Used}/{Total} Fotos, {Points} Kontrollpunkte, Restfehler {Mean:0.0} px, {Seconds:0} s)",
            used, n, cps, stats.Mean, clock.Elapsed.TotalSeconds);
        _estimate = new EstimateResult
        {
            Id = 0,
            Alignment = new AlignmentSpec
            {
                Cameras = [],
                Dropped = dropped.Select(i => prepared[i].Index).ToList(),
                Is360 = is360,
                UsedGimbal = gimbal,
                ResidualMedianPx = median,
                ResidualP90Px = p90,
                Hugin = new HuginAlignmentSpec
                {
                    ToolVersion = version,
                    Project = _optimized.ToString(),
                    Sources = _used.Select(s => s.Index).ToList(),
                    ControlPoints = cps,
                    MeanErrorPx = stats.Mean * scale,
                    MaxErrorPx = stats.Max * scale,
                    Celeste = gimbal,
                },
            },
            SuggestedProjection = suggested,
            Notes = notes,
            Seconds = clock.Elapsed.TotalSeconds,
            PeakBytes = _prepared.PeakBytes,
            Development = _prepared.Development,
            Sources = prepared.Select(s => new SourceReport
            {
                Index = s.Index,
                Decoder = s.Decoder,
                Bits = s.Decoder == WireDecoder.Dng ? 16 : 8,
                Width = s.FullWidth,
                Height = s.FullHeight,
                Fallback = s.Fallback,
            }).ToList(),
        };
        return _estimate;
    }

    /// <summary>
    /// Bildwinkel unbekannt (keine Brennweite im Kopf): Bildwinkel, Verzeichnung und Lage gemeinsam optimieren — nur übernommen, wenn der
    /// Restfehler sinkt und der Bildwinkel plausibel bleibt (zwischen halbem und doppeltem Startwert); sonst „kippt“ die Optimierung bei
    /// schmalen Schwenks zu einem winzigen Bildwinkel.
    /// </summary>
    private async Task TryOptimizeViewAsync(int images, CancellationToken ct)
    {
        var opt = Path.Combine(workDir, "opt.pto");
        var before = HuginGeometry.ParseCheckpto((await RunAsync("checkpto", ["opt.pto"], Minutes(2), null, ct, anyExitCode: true).ConfigureAwait(false)).Output);
        var project = PtoProject.Load(opt);
        var hfov = project.Resolved(0, "v") ?? 50;
        var variables = new List<string> { "v0", "b0" };
        for (var k = 1; k < images; k++)
        {
            variables.AddRange(["y" + k.ToString(CultureInfo.InvariantCulture), "p" + k.ToString(CultureInfo.InvariantCulture), "r" + k.ToString(CultureInfo.InvariantCulture)]);
        }

        project.SetOptimizeVariables(variables);
        project.Save(Path.Combine(workDir, "view.pto"));
        if (!await TryRunAsync("autooptimiser", ["-n", "-o", "viewopt.pto", "view.pto"], Minutes(10 + images), ct).ConfigureAwait(false))
        {
            return;
        }

        var after = HuginGeometry.ParseCheckpto((await RunAsync("checkpto", ["viewopt.pto"], Minutes(2), null, ct, anyExitCode: true).ConfigureAwait(false)).Output);
        var optimized = PtoProject.Load(Path.Combine(workDir, "viewopt.pto"));
        var newHfov = optimized.Resolved(0, "v") ?? 0;
        if (after is { } a && before is { } b && a.Mean < b.Mean && newHfov > hfov / 2 && newHfov < Math.Min(170, hfov * 2))
        {
            File.Copy(Path.Combine(workDir, "viewopt.pto"), opt, overwrite: true);
        }
    }

    /// <summary>Werkzeug, dessen Scheitern kein Fehler des Laufs ist (optionale Schritte).</summary>
    private async Task<bool> TryRunAsync(string tool, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await TrackAsync(runner.RunAsync(new HuginRun(tool, args, workDir, timeout), control, ct)).ConfigureAwait(false);
            return true;
        }
        catch (HuginToolException ex)
        {
            // auch eine Zeitüberschreitung: der Schritt ist optional (bis 0.5.58 ging sie als rohe HuginToolException hinaus — im Stapel
            // brach der ganze Stapel ab statt der Serie; S5)
            logger.LogDebug("Hugin: optionaler Schritt {Tool} ohne Ergebnis{TimedOut}", tool, ex.TimedOut ? " (Zeitgrenze)" : string.Empty);
            return false;
        }
    }

    /// <summary>
    /// Probleme der Ausrichtung (Prüfung vor dem Speichern): Restfehler wie die eigene Kette (Median über 0,35 % bzw. 90 % über 1,2 % der
    /// Bilddiagonale — Hugin meldet Mittelwert und Streuung, daraus geschätzt), weniger als ⅔ der Fotos eingebunden.
    /// </summary>
    internal static List<string> Problems(double medianPx, double p90Px, IReadOnlyList<PreparedSource> used, int usedCount, int total)
    {
        var problems = new List<string>();
        var diagonal = used.Count == 0 ? 1 : used.Average(s => Math.Sqrt(s.FullWidth * (double)s.FullWidth + s.FullHeight * (double)s.FullHeight));
        if (medianPx > 0.0035 * diagonal || p90Px > 0.012 * diagonal)
        {
            problems.Add("residual");
        }

        if (usedCount < Math.Ceiling(total * 2.0 / 3.0))
        {
            problems.Add("images-dropped");
        }

        return problems;
    }

    // ------------------------------------------------------------------ Zusammensetzen (Vorschau)

    public async Task<ComposeResult> ComposePreviewAsync(ComposeSpec settings, string outputPath, int jpegQuality, string? framePath, Action<ProgressMessage>? progress, CancellationToken ct)
    {
        if (_optimized is null || _estimate is null || _prepared is null)
        {
            throw new MergeException("Erst ausrichten, dann zusammensetzen.");
        }

        var key = settings with { ToneMatch = 0, ColorBoost = 0 };
        if (_lastPano is not null && _lastKey == key && _lastFinish is not null && File.Exists(_lastPano))
        {
            // nur Tonwert-Angleich bzw. Farbverstärkung geändert: das Hugin-Panorama bleibt, nur neu fertigstellen
            return await FinishAsync(_lastFinish with { Settings = settings, OutputPath = outputPath, JpegQuality = jpegQuality, FramePath = framePath }, null, progress, ct).ConfigureAwait(false);
        }

        ResetCompose();
        var job = new ComposeJob(settings, 0, MergeLimits.PreviewMaxPixels, 0, WorkerLimits.MaxJpegEdge, 0, outputPath, jpegQuality, WireOutputFormat.Jpeg, framePath,
            Preview: true, _prepared.Tone, _estimate.Alignment, _problems, _estimate.Notes.Where(n => n.StartsWith("dropped", StringComparison.Ordinal) || n == "hugin-celeste").ToList(),
            Suggested: _estimate.SuggestedProjection);
        var files = _used.Select(s => (s.FileName, s.Width, s.Height)).ToList();
        var fullSizes = _used.Select(s => (s.FullWidth, s.FullHeight)).ToList();
        var (finish, pano) = await StitchAsync(_optimized, files, fullSizes, job, progress, ct).ConfigureAwait(false);
        _lastPano = pano;
        _lastKey = key;
        _lastFinish = finish;
        return await FinishAsync(finish, null, progress, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ Volle Auflösung

    public async Task<ComposeResult> RenderAsync(RenderRequestData request, HuginAlignmentSpec spec, Action<ProgressMessage>? progress, CancellationToken ct)
    {
        var project = PtoProject.Parse(spec.Project);
        if (project.Images.Count != spec.Sources.Count)
        {
            throw new MergeException("Rezept passt nicht zu den Quellen.");
        }

        // nur die eingebundenen Quellen in voller Auflösung vorbereiten (DNG in 16 bit mit der Entwicklung aus der Vorschau)
        var positions = spec.Sources.Select(index => request.Sources.Select((s, i) => (s, i)).FirstOrDefault(t => t.s.Index == index))
            .Select(t => t.s is null ? -1 : t.i).ToList();
        if (positions.Any(p => p < 0))
        {
            throw new MergeException("Rezept passt nicht zu den Quellen.");
        }

        ClearFiles("*");
        var prepared = await worker.RunAsync<PrepareResult>(id => new PrepareRequest
        {
            Id = id,
            Sources = request.Sources,
            DecodeEdge = 0,
            OutputDir = workDir,
            Sixteen = true,
            Development = request.Development,
            Only = positions,
        }, progress, ct).ConfigureAwait(false);
        var byIndex = prepared.Sources.ToDictionary(s => s.Index);
        var used = spec.Sources.Select(i => byIndex.TryGetValue(i, out var s) ? s : throw new ImagingWorkerException(ImagingFailure.Error, "Quelle nicht vorbereitet.", WorkerErrorCode.SourceUnreadable)).ToList();
        var problems = Problems(request.Alignment.ResidualMedianPx, request.Alignment.ResidualP90Px, used, used.Count, request.Sources.Count);
        var notes = request.Alignment.Dropped.Count > 0 ? new List<string> { "dropped:" + request.Alignment.Dropped.Count.ToString(CultureInfo.InvariantCulture) } : [];
        var job = new ComposeJob(request.Settings, request.Settings.Scale, 0, request.MaxBytes, request.Format == WireOutputFormat.Tiff16 ? WorkerLimits.MaxTiffEdge : WorkerLimits.MaxJpegEdge,
            request.Format == WireOutputFormat.Tiff16 ? WorkerLimits.MaxTiffBytes : 0, request.OutputPath, request.JpegQuality, request.Format, null,
            Preview: false, prepared.Tone, request.Alignment, problems, notes, Sixteen: used.Any(u => u.Bits == 16),
            Suggested: HuginGeometry.Suggest(project, GimbalAngles(used, request.Alignment.UsedGimbal && used.All(u => u.GimbalYaw is not null && u.GimbalPitch is not null)), out _, out _));
        var (finish, _) = await StitchAsync(project, used.Select(s => (s.FileName, s.Width, s.Height)).ToList(), used.Select(s => (s.FullWidth, s.FullHeight)).ToList(), job, progress, ct)
            .ConfigureAwait(false);
        return await FinishAsync(finish with { DeleteInput = true, ExternalFill = request.Fill is not null }, request.Fill, progress, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ gemeinsamer Teil

    /// <summary>Was ein Zusammensetzen braucht (Vorschau bzw. volle Auflösung).</summary>
    /// <param name="Sixteen">Quellen in 16 bit (eigene DNG-Entwicklung, nur beim Rendern).</param>
    /// <param name="Suggested">Vorschlag der Ausrichtung (mit den Gimbal-Winkeln) — gilt bei „Automatisch“.</param>
    private sealed record ComposeJob(ComposeSpec Settings, double Scale, long MaxPixels, long MaxBytes, int MaxEdge, long MaxFileBytes, string OutputPath, int JpegQuality,
        WireOutputFormat Format, string? FramePath, bool Preview, ToneStatsSpec? Tone, AlignmentSpec Alignment, List<string> Problems, List<string> Notes, bool Sixteen = false,
        WireProjection Suggested = WireProjection.Auto);

    /// <summary>Gimbal-Winkel (Gier, Nick) der eingebundenen Quellen, wenn die Ausrichtung mit ihnen gestartet ist.</summary>
    private static List<(double Yaw, double Pitch)>? GimbalAngles(IReadOnlyList<PreparedSource> used, bool gimbal)
        => gimbal ? used.Select(s => (s.GimbalYaw!.Value, s.GimbalPitch!.Value)).ToList() : null;

    /// <summary>
    /// <c>pano_modify</c> (Projektion, Bildwinkel, Leinwand bei voller Auflösung), Maßstab nach Größe, Pixel-, Kanten-, Datei- und
    /// Speichergrenze, <c>nona</c> und <c>enblend</c> — liefert die Anfrage fürs Fertigstellen und den Pfad des Hugin-Panoramas.
    /// </summary>
    private async Task<(FinishRequest Finish, string Pano)> StitchAsync(PtoProject optimized, IReadOnlyList<(string FileName, int Width, int Height)> files,
        IReadOnlyList<(int Width, int Height)> fullSizes, ComposeJob job, Action<ProgressMessage>? progress, CancellationToken ct)
    {
        var notes = new List<string>(job.Notes);
        var wanted = job.Settings.Projection;
        if (wanted == WireProjection.Auto)
        {
            // derselbe Vorschlag wie in der Ausrichtung (mit Gimbal-Winkeln), nicht neu ohne sie
            wanted = job.Suggested is WireProjection.Auto ? HuginGeometry.Suggest(optimized, null, out _, out _) : job.Suggested;
        }

        var code = HuginGeometry.ProjectionOf(wanted) ?? throw new MergeException(MergeTexts.HuginNoShiftOnly);
        var full = optimized.WithImages(files.Select((f, i) => (f.FileName, fullSizes[i].Width, fullSizes[i].Height)).ToList());
        full.Save(Path.Combine(workDir, "full.pto"));
        var fullSphere = false;
        var fov = "AUTO";
        string? crop = "AUTOOUTSIDE";
        var center = code is HuginGeometry.Rectilinear or HuginGeometry.TransverseMercator;
        var canvas = await CanvasAsync(code, fov, crop, center, ct).ConfigureAwait(false);
        if (wanted == WireProjection.Spherical360 && job.Settings.SphereForm == WireSphereForm.Full)
        {
            if (canvas.Wraps)
            {
                fullSphere = true;
                canvas = await CanvasAsync(code, "360x180", "0,100,0,100%", false, ct).ConfigureAwait(false);
                canvas = canvas with { CropLeft = 0, CropTop = 0, CropWidth = canvas.Width, CropHeight = canvas.Height };
            }
            else
            {
                notes.Add("sphere-not-closed");
            }
        }

        if (code == HuginGeometry.Rectilinear && canvas.HfovDeg >= HuginGeometry.MaxRectilinearHfov)
        {
            throw new MergeException("Für diesen Bildwinkel passt „Perspektive“ nicht — „Zylinder“ oder „Kugel 360°“ wählen.");
        }

        if (code == HuginGeometry.Cylindrical)
        {
            canvas = LimitCylinder(canvas, notes);
        }

        // Maßstab: Größe (16K/8K bzw. voll), Vorschau-Pixel, JPEG-/TIFF-Kante, TIFF 4 GiB, Speicher
        var s = job.Scale > 0 ? Math.Min(job.Scale, 1.0) : 1.0;
        if (job.MaxPixels > 0 && canvas.CropPixels * s * s > job.MaxPixels)
        {
            s = Math.Sqrt(job.MaxPixels / (double)canvas.CropPixels);
        }

        var bits = job.Sixteen ? 16 : 8;
        // JPEG-/TIFF-Kante und TIFF 4 GiB prüft das Fertigstellen am fertigen Zuschnitt (S11: hier an der Leinwand von AUTOOUTSIDE — bei der
        // Kugel ≈ 1,6-mal so hoch — verkleinerte Hugin, wo das Fenster „Voll machbar“ sagte); hier nur der Speicher für enblend

        var sixteen = job.Sixteen;
        var fullPeak = PeakBytes(canvas.CropPixels, sixteen || (job.Preview && _used.Any(u => u.Decoder == WireDecoder.Dng)));
        if (!job.Preview && job.MaxBytes > 0 && PeakBytes((long)(canvas.CropPixels * s * s), sixteen) > job.MaxBytes)
        {
            var fit = s;
            while (fit > 0.1 + 1e-9 && PeakBytes((long)(canvas.CropPixels * fit * fit), sixteen) > job.MaxBytes)
            {
                fit = StepBelow(fit - 1e-6);
            }

            if (PeakBytes((long)(canvas.CropPixels * fit * fit), sixteen) > job.MaxBytes)
            {
                throw new ImagingWorkerException(ImagingFailure.Error, "Zu wenig Arbeitsspeicher.", WorkerErrorCode.OutOfMemory);
            }

            s = fit;
            notes.Add("size-reduced:memory");
        }

        // Projekt zum Zusammensetzen: Lage aus pano_modify (zentriert), Bilder in Lesegröße, Leinwand im Maßstab
        var canvasProject = PtoProject.Load(Path.Combine(workDir, "canvas.pto"));
        canvasProject.NormalizeImageNames();
        var stitch = canvasProject.WithoutControlPoints().WithImages(files);
        var w = Math.Max(1, (int)Math.Round(canvas.Width * s));
        var h = Math.Max(1, (int)Math.Round(canvas.Height * s));
        var cl = Math.Clamp((int)Math.Floor(canvas.CropLeft * s), 0, w - 1);
        var ct0 = Math.Clamp((int)Math.Floor(canvas.CropTop * s), 0, h - 1);
        var cw = Math.Clamp((int)Math.Ceiling(canvas.CropWidth * s), 1, w - cl);
        var ch = Math.Clamp((int)Math.Ceiling(canvas.CropHeight * s), 1, h - ct0);
        var p = stitch.Panorama;
        p.Set("w", w);
        p.Set("h", h);
        p.Set("S", string.Create(CultureInfo.InvariantCulture, $"{cl},{cl + cw},{ct0},{ct0 + ch}"));
        p.SetText("n", "TIFF_m c:LZW r:CROP");
        stitch.Save(Path.Combine(workDir, "stitch.pto"));

        ClearFiles("remap*.tif");
        var n = files.Count;
        var remapped = 0;
        var nona = new List<string> { "-v", "-m", "TIFF_m", "-z", "LZW" };
        if (!job.Settings.Exposure)
        {
            nona.Add("--ignore-exposure");
        }

        nona.AddRange(["-o", "remap", "stitch.pto"]);
        Report(progress, WorkerStep.Warp, 0, n);
        await RunAsync("nona", nona, Minutes(job.Preview ? 5 + n / 2 : 10 + 3 * n), line =>
        {
            if (line.StartsWith("remapping", StringComparison.Ordinal))
            {
                Report(progress, WorkerStep.Warp, Interlocked.Increment(ref remapped), n);
            }
        }, ct).ConfigureAwait(false);
        if (!job.Preview)
        {
            ClearFiles("src*.tif"); // Platz: die vorbereiteten Quellen in voller Auflösung braucht niemand mehr
        }

        var remaps = Directory.EnumerateFiles(workDir, "remap*.tif").OrderBy(f => f, StringComparer.Ordinal).Select(Path.GetFileName).Select(f => f!).ToList();
        if (remaps.Count == 0)
        {
            throw new ImagingWorkerException(ImagingFailure.Error, "Hugin hat kein Bild auf die Leinwand gebracht.", WorkerErrorCode.NotEnoughOverlap);
        }

        Report(progress, WorkerStep.Blend, 0, 1);
        var pano = "pano-" + Guid.NewGuid().ToString("N")[..8] + ".tif";
        var enblend = new List<string> { string.Create(CultureInfo.InvariantCulture, $"-f{cw}x{ch}+{cl}+{ct0}") };
        if (canvas.Wraps)
        {
            enblend.Add("-w");
        }

        if (!job.Preview)
        {
            enblend.Add("--compression=LZW");
        }

        enblend.AddRange(["-o", pano]);
        enblend.AddRange(remaps);
        await RunAsync("enblend", enblend, Minutes(job.Preview ? 10 : 30 + 2 * n), null, ct).ConfigureAwait(false);
        Report(progress, WorkerStep.Blend, 1, 1);
        ClearFiles("remap*.tif");

        var ppd = canvas.Projection == HuginGeometry.Equirectangular ? w / canvas.HfovDeg : 0;
        var finish = new FinishRequest
        {
            InputPath = Path.Combine(workDir, pano),
            OutputPath = job.OutputPath,
            Settings = job.Settings with { Projection = wanted },
            Projection = wanted,
            Wraps = canvas.Wraps,
            FullSphere = fullSphere,
            HorizonRow = wanted == WireProjection.Spherical360 && !fullSphere ? h / 2.0 - ct0 : 0,
            PixelsPerDegree = ppd,
            Vertical = code == HuginGeometry.TransverseMercator,
            ImageExtentPx = HuginGeometry.ImageExtent(stitch, canvas, w),
            Scale = s,
            FullPeakBytes = fullPeak,
            Tone = job.Tone,
            FramePath = job.FramePath,
            Format = job.Format,
            JpegQuality = job.JpegQuality,
            MaxEdge = job.Preview ? 0 : job.MaxEdge,
            MaxFileBytes = job.Preview ? 0 : job.MaxFileBytes,
            AlignmentProblems = job.Problems,
            AlignmentNotes = notes,
            ResidualMedianPx = job.Alignment.ResidualMedianPx,
            ResidualP90Px = job.Alignment.ResidualP90Px,
            UsedImages = files.Count,
            TotalImages = files.Count + job.Alignment.Dropped.Count,
            Bits = bits,
        };
        return (finish, finish.InputPath);
    }

    /// <summary>
    /// Speicherspitze beim Speichern — <c>enblend</c> über die Leinwand (der Hilfsprozess beim Fertigstellen bleibt darunter): Pixel der
    /// Leinwand × Byte je Pixel plus Grundbedarf, geeicht an der Messung von Teil C (Kugel-14, 16 bit: 12,4 GB für 258 MP = 48 B/px;
    /// Handy-3, 8 bit: 3,5 GB für höchstens 106 MP), mit Reserve.
    /// </summary>
    internal static long PeakBytes(long pixels, bool sixteen) => (long)(pixels * (sixteen ? 50.0 : 30.0)) + 300_000_000;

    private static double StepBelow(double s)
    {
        foreach (var step in new[] { 1.0, 0.9, 0.8, 0.7, 0.6, 0.5, 0.42, 0.35, 0.3, 0.25, 0.2, 0.15, 0.1 })
        {
            if (step <= s + 1e-9)
            {
                return step;
            }
        }

        return 0.1;
    }

    /// <summary>Zylinder höchstens ±55° über bzw. unter dem Horizont (darüber streckt er stark; wie die eigene Kette).</summary>
    private static HuginCanvas LimitCylinder(HuginCanvas canvas, List<string> notes)
    {
        var r = HuginGeometry.PixelsPerRadian(canvas, canvas.Width);
        var limit = (int)Math.Round(r * Math.Tan(55 * Math.PI / 180));
        var top = Math.Max(canvas.CropTop, canvas.Height / 2 - limit);
        var bottom = Math.Min(canvas.CropTop + canvas.CropHeight, canvas.Height / 2 + limit);
        if (top == canvas.CropTop && bottom == canvas.CropTop + canvas.CropHeight)
        {
            return canvas;
        }

        notes.Add("cylinder-clipped");
        return canvas with { CropTop = top, CropHeight = Math.Max(1, bottom - top) };
    }

    private async Task<HuginCanvas> CanvasAsync(int projection, string fov, string? crop, bool center, CancellationToken ct)
    {
        var args = new List<string> { "-p", projection.ToString(CultureInfo.InvariantCulture), "--fov=" + fov, "--canvas=AUTO" };
        if (crop is not null)
        {
            args.Add("--crop=" + crop);
        }

        if (center)
        {
            args.Add("-c");
        }

        args.AddRange(["--output-cropped-tiff", "-o", "canvas.pto", "full.pto"]);
        await RunAsync("pano_modify", args, Minutes(3), null, ct).ConfigureAwait(false);
        var canvas = HuginGeometry.ReadCanvas(PtoProject.Load(Path.Combine(workDir, "canvas.pto")));
        if (canvas.Width <= 0 || canvas.Height <= 0 || canvas.CropWidth <= 0 || canvas.CropHeight <= 0)
        {
            throw new ImagingWorkerException(ImagingFailure.Error, "Hugin hat keine Leinwand bestimmt.", WorkerErrorCode.NotEnoughOverlap);
        }

        if ((double)canvas.Width * canvas.Height > 4e9)
        {
            throw new MergeException("Die Leinwand würde zu groß — eine andere Aufnahmeart wählen.");
        }

        return canvas;
    }

    /// <summary>Fertigstellen im Hilfsprozess; mit LaMa wie das Rendern der eigenen Kette (Ausschnitte, füllen, einsetzen).</summary>
    private async Task<ComposeResult> FinishAsync(FinishRequest finish, Func<IReadOnlyList<FillPatch>, CancellationToken, Task<IReadOnlyList<int>>>? fill, Action<ProgressMessage>? progress,
        CancellationToken ct)
    {
        var result = await worker.RunAsync<ComposeResult>(id => finish with { Id = id }, progress, ct).ConfigureAwait(false);
        if (!result.AwaitingFill || fill is null)
        {
            return result;
        }

        IReadOnlyList<int> done = [];
        try
        {
            done = await fill(result.FillPatches, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            done = []; // bleibt bei der eigenen Füllung
        }

        return await worker.RunAsync<ComposeResult>(id => new FillRequest { Id = id, Done = done }, progress, ct).ConfigureAwait(false);
    }

    private async Task<HuginRunResult> RunAsync(string tool, IReadOnlyList<string> args, TimeSpan timeout, Action<string>? output, CancellationToken ct, bool anyExitCode = false)
    {
        try
        {
            return await TrackAsync(runner.RunAsync(new HuginRun(tool, args, workDir, timeout, output, anyExitCode), control, ct)).ConfigureAwait(false);
        }
        catch (HuginToolException ex) when (ex.TimedOut)
        {
            throw new ImagingWorkerException(ImagingFailure.TimedOut, ex.Message, inner: ex);
        }
        catch (HuginToolException ex)
        {
            throw new MergeException(ex.Message, ex);
        }
    }

    private static void Report(Action<ProgressMessage>? progress, WorkerStep step, int index, int count)
        => progress?.Invoke(new ProgressMessage { Step = step, Index = index, Count = count, Fraction = count > 0 ? Math.Clamp(index / (double)count, 0, 1) : 0 });

    private static TimeSpan Minutes(int minutes) => TimeSpan.FromMinutes(Math.Max(1, minutes));

    private void ResetCompose()
    {
        if (_lastPano is not null)
        {
            TryDelete(_lastPano);
        }

        _lastPano = null;
        _lastKey = null;
        _lastFinish = null;
    }

    private void ClearFiles(string pattern)
    {
        try
        {
            if (!Directory.Exists(workDir))
            {
                Directory.CreateDirectory(workDir);
                return;
            }

            foreach (var file in Directory.EnumerateFiles(workDir, pattern))
            {
                TryDelete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Hugin: Zwischenstände nicht gelöscht");
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Hugin: Datei nicht gelöscht");
        }
    }

    public void DeleteWorkDirectory() => DeleteDirectory(workDir, logger);

    private int _running;

    /// <summary>Werkzeug-Lauf mitzählen (für <see cref="WaitIdleAsync"/>).</summary>
    private async Task<T> TrackAsync<T>(Task<T> run)
    {
        Interlocked.Increment(ref _running);
        try
        {
            return await run.ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    /// <summary>Warten, bis kein Werkzeug dieser Sitzung mehr läuft (höchstens <paramref name="limit"/>).</summary>
    internal async Task WaitIdleAsync(TimeSpan limit)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref _running) > 0 && clock.Elapsed < limit)
        {
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    /// <summary>Arbeitsordner löschen; was noch gesperrt ist, räumt die Aufräumrunde des Temp-Ordners später weg.</summary>
    internal static void DeleteDirectory(string directory, ILogger logger)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Hugin: Arbeitsordner nicht gelöscht");
        }
    }
}
