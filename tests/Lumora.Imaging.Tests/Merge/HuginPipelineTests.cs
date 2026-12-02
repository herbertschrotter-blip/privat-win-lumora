using System.Globalization;
using Microsoft.EntityFrameworkCore;
using OpenCvSharp;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Merge.Panorama;
using Lumora.Imaging.Merge.Panorama.Hugin;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Tests.Worker;
using Lumora.Imaging.Worker;
using Lumora.Services.Activity;
using Lumora.Services.Background;
using Lumora.Services.Operations;
using Lumora.Tests.Enhance;
using Lumora.Tests.Fixtures;

namespace Lumora.Imaging.Tests.Merge;

/// <summary>
/// „Mit Hugin rechnen“ ohne Hugin (Stufe 3 Teil C): ein Ersatz für die Hugin-Werkzeuge (<see cref="FakeHuginRunner"/>) schreibt die
/// Dateien, die die echten Werkzeuge schreiben würden — der Hilfsprozess bereitet die Quellen wirklich vor und stellt wirklich fertig. Geprüft
/// werden die Befehlsfolge, nur ASCII-Namen und relative Pfade für die Werkzeuge (Quellen in einem Ordner mit Umlauten und Emoji), Abbrechen,
/// Fehler eines Werkzeugs, Rezept und Katalog-Eintrag, und „Hugin nicht geladen“.
/// </summary>
[Collection(SoloTestCollection.Name)]
public sealed class HuginPipelineTests : IAsyncLifetime
{
    private TempLibraryFixture _fx = null!;
    private FileOperationService _ops = null!;
    private readonly FakeRecycleBin _bin = new() { DeleteFiles = true };
    private readonly ActivityCenter _activities = new();
    private readonly ForegroundWork _foreground = new();
    private int _libraryId;

    public async Task InitializeAsync()
    {
        _fx = await TempLibraryFixture.CreateAsync();
        _libraryId = (await _fx.CreateLibraryAsync()).Id;
    }

    public Task DisposeAsync()
    {
        _ops?.Dispose();
        _activities.Dispose();
        _fx.Dispose();
        return Task.CompletedTask;
    }

    private (MergeService Service, FakeHuginRunner Runner) Service(HuginStatus? status = null)
    {
        _ops = _fx.CreateFileOperationService(_bin);
        var storage = new TestStoragePaths(Path.Combine(_fx.RootDir, "appdata"));
        var host = new ImagingWorkerHost(storage, ImagingWorkerProcessTests.Options());
        var runner = new FakeHuginRunner();
        var runtime = new FakeHuginRuntime(runner, status ?? new HuginStatus(HuginState.Ready, "2026.0.0", null));
        var service = new MergeService(_fx.ContextFactory, host, new WorkerPanoramaStitcher(host), _ops, new MergeSettingsStore(_fx.ContextFactory), storage,
            null, _activities, _foreground, _fx.Messenger, hugin: new HuginPanoramaStitcher(host, runtime), huginRuntime: runtime);
        return (service, runner);
    }

    private async Task<List<int>> SeedAsync()
    {
        HuginIntegrationTests.WriteViews(Path.Combine(_fx.LibraryRoot, "Fotos Ü 😀"), count: 3);
        await _fx.ScanAsync(_libraryId);
        await using var ctx = _fx.CreateContext();
        var files = await ctx.Files.OrderBy(f => f.Name).ToListAsync();
        for (var i = 0; i < files.Count; i++)
        {
            files[i].CapturedAt = new DateTime(2024, 7, 12, 8, 15, 30 + i, DateTimeKind.Utc);
            files[i].CapturedAtSource = CaptureDateSource.Exif;
        }

        await ctx.SaveChangesAsync();
        return files.Select(f => f.Id).ToList();
    }

    [Fact]
    public async Task Befehlsfolge_mit_ASCII_Namen_Vorschau_Speichern_und_Rezept()
    {
        var ids = await SeedAsync();
        var (service, runner) = Service();

        await using var session = service.OpenPreviewSession(new MergeRequest(ids, Tool: MergeTool.Hugin));
        var preview = await session.StartAsync();

        preview.CanSave.Should().BeTrue(string.Join(" ", preview.Quality.Problems.Select(p => p.Text)));
        preview.Tool.Should().Be(MergeTool.Hugin);
        preview.FullPeakBytes.Should().BeGreaterThan(0, "Hugin schätzt die Spitze der ganzen Leinwand selbst");
        runner.Tools.Should().StartWith(["cpfind", "cpclean", "linefind", "autooptimiser", "autooptimiser", "cpclean", "autooptimiser", "cpclean", "autooptimiser", "autooptimiser", "checkpto"]);
        runner.Tools.Should().ContainInOrder("pano_modify", "nona", "enblend");
        runner.Calls.Single(c => c.Tool == "cpfind").Arguments.Should().Contain("--multirow", "ohne Gimbal: mehrreihige Suche")
            .And.Contain("--fullscale", "800-px-Quellen sucht cpfind in voller Größe, statt sie zu halbieren");
        runner.Calls.Single(c => c.Tool == "autooptimiser" && c.Arguments.Contains("-p")).Should().NotBeNull("ohne Gimbal: Startlage paarweise");
        runner.Calls.SelectMany(c => c.Arguments).Should().OnlyContain(a => a.All(ch => ch < 128), "die Werkzeuge bekommen nur ASCII");
        runner.Calls.SelectMany(c => c.Arguments).Should().NotContain(a => a.Contains(":\\"), "nur Namen im Arbeitsordner");
        runner.Calls.Select(c => c.WorkingDirectory).Distinct().Should().ContainSingle();
        File.ReadAllText(Path.Combine(runner.Calls[0].WorkingDirectory, "project.pto")).Should().Contain("n\"src000.tif\"").And.Contain("v59.");

        // nur „Farbe kräftiger“ geändert: weder pano_modify noch nona noch enblend
        var before = runner.Calls.Count;
        await session.UpdateAsync(session.Options with { ColorBoost = 50 });
        runner.Calls.Skip(before).Should().BeEmpty();

        var result = await session.SaveAsync();
        result.Success.Should().BeTrue(result.Error);
        result.Tool.Should().Be(MergeTool.Hugin);
        result.ToolVersion.Should().Be("2026.0.0");
        File.Exists(result.Path).Should().BeTrue();
        await using var ctx = _fx.CreateContext();
        var merged = await ctx.MergedPhotos.AsNoTracking().SingleAsync();
        merged.Tools.Should().Be("merge:panorama+hugin");
        var recipe = MergeRecipe.FromJson(merged.RecipeJson)!;
        (recipe.Tool, recipe.ToolVersion).Should().Be((MergeTool.Hugin, "2026.0.0"));
        recipe.Alignment.Cameras.Should().BeEmpty();
        recipe.Alignment.Hugin!.Sources.Should().Equal(0, 1, 2);
        recipe.Alignment.Hugin.Project.Should().NotContain("\nc ", "keine Kontrollpunkte im Rezept");
        MergeTexts.ResultTool(recipe).Should().Be("Hugin 2026.0.0");
    }

    [Fact]
    public async Task Ausreisser_Runde_die_ein_Foto_abtrennen_wuerde_wird_ausgelassen()
    {
        var ids = await SeedAsync();
        var (service, runner) = Service();
        runner.PruneSplits = true;

        await using var session = service.OpenPreviewSession(new MergeRequest(ids, Tool: MergeTool.Hugin));
        var preview = await session.StartAsync();

        preview.CanSave.Should().BeTrue(string.Join(" ", preview.Quality.Problems.Select(p => p.Text)));
        preview.Notes.Should().NotContain(n => n.Code.StartsWith("dropped", StringComparison.Ordinal), "alle drei Fotos bleiben verbunden");
        runner.Tools.Should().StartWith(["cpfind", "cpclean", "linefind", "autooptimiser", "autooptimiser", "cpclean", "autooptimiser", "checkpto"],
            "die trennende Runde wird verworfen, statt nachzuoptimieren und Fotos fallen zu lassen");
    }

    [Fact]
    public async Task Abbrechen_waehrend_eines_Werkzeugs_und_danach_neu_starten()
    {
        var ids = await SeedAsync();
        var (service, runner) = Service();
        runner.Block = "cpfind";

        await using var session = service.OpenPreviewSession(new MergeRequest(ids, Tool: MergeTool.Hugin));
        var start = session.StartAsync();
        await runner.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(60));
        session.Cancel();

        await FluentActions.Awaiting(() => start).Should().ThrowAsync<OperationCanceledException>();
        runner.CanceledTools.Should().Contain("cpfind");

        runner.Block = null;
        var preview = await session.StartAsync();
        preview.CanSave.Should().BeTrue();
    }

    [Fact]
    public async Task Fehler_eines_Werkzeugs_wird_mit_Namen_gemeldet()
    {
        var ids = await SeedAsync();
        var (service, runner) = Service();
        runner.Fail = "nona";

        await using var session = service.OpenPreviewSession(new MergeRequest(ids, Tool: MergeTool.Hugin));
        var act = () => session.StartAsync();

        (await act.Should().ThrowAsync<MergeException>()).Which.Message.Should().Contain("nona");
    }

    [Fact]
    public async Task Zeitueberschreitung_eines_optionalen_Schritts_laesst_ihn_aus()
    {
        // S5: bis 0.5.58 ging die Zeitüberschreitung von „autooptimiser -m“ als rohe Ausnahme hinaus (im Stapel brach der ganze Stapel ab)
        var ids = await SeedAsync();
        var (service, runner) = Service();
        runner.TimeOutArg = "-m";

        await using var session = service.OpenPreviewSession(new MergeRequest(ids, Tool: MergeTool.Hugin));
        var preview = await session.StartAsync();

        preview.CanSave.Should().BeTrue();
        runner.Calls.Should().Contain(c => c.Tool == "autooptimiser" && c.Arguments.Contains("-m"), "versucht");
        preview.Notes.Should().NotContain(n => n.Code == "photometric", "ohne Ergebnis der Belichtung");
    }

    [Fact]
    public async Task Zu_grosser_Restfehler_ohne_Gimbal_richtet_neu_aus_und_behaelt_den_besten_Lauf()
    {
        // T: cpfind wählt mit Zufall — etwa jeder vierte Lauf ohne Startlage landete in einer gekippten Kette (schwankender Integrations-Test)
        var ids = await SeedAsync();
        var (service, runner) = Service();
        runner.CheckptoMeans.Enqueue(300);
        runner.CheckptoMeans.Enqueue(0.4);

        await using (var session = service.OpenPreviewSession(new MergeRequest(ids, Tool: MergeTool.Hugin)))
        {
            var preview = await session.StartAsync();
            preview.CanSave.Should().BeTrue("der zweite Lauf passt");
        }

        var finds = runner.Calls.Where(c => c.Tool == "cpfind").ToList();
        finds.Should().HaveCount(2);
        finds[0].Arguments.Should().NotContain("--ransaciter=10000");
        finds[1].Arguments.Should().Contain("--ransaciter=10000");

        // alle Läufe zu ungenau: höchstens AlignRetries weitere, dann bleibt die Prüfung „nicht speicherbar“
        lock (runner.Calls)
        {
            runner.Calls.Clear();
        }

        runner.CheckptoMeans.Clear();
        foreach (var mean in new[] { 300.0, 200.0, 250.0, 0.4 })
        {
            runner.CheckptoMeans.Enqueue(mean);
        }

        await using var session2 = service.OpenPreviewSession(new MergeRequest(ids, Tool: MergeTool.Hugin));
        var failed = await session2.StartAsync();
        runner.Calls.Count(c => c.Tool == "cpfind").Should().Be(1 + HuginPipeline.AlignRetries);
        failed.CanSave.Should().BeFalse("auch der beste Lauf (200 px) ist zu ungenau");
    }

    [Fact]
    public async Task Ohne_Hugin_ist_die_Wahl_gesperrt_mit_Grund()
    {
        var ids = await SeedAsync();
        var (service, runner) = Service(new HuginStatus(HuginState.NotInstalled, null, MergeTexts.HuginNotInstalled));

        var status = await service.GetHuginStatusAsync();
        status.IsReady.Should().BeFalse();
        status.Reason.Should().Contain("Modelle & Daten");
        await using var session = service.OpenPreviewSession(new MergeRequest(ids, Tool: MergeTool.Hugin));
        var act = () => session.StartAsync();
        (await act.Should().ThrowAsync<MergeException>()).Which.Message.Should().Contain("Modelle & Daten");
        runner.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Nur_verschieben_rechnet_Hugin_nicht()
    {
        var ids = await SeedAsync();
        var (service, _) = Service();

        await using var session = service.OpenPreviewSession(new MergeRequest(ids, Options: new MergeOptions(PanoramaProjection.ShiftOnly), Tool: MergeTool.Hugin));
        var act = () => session.StartAsync();

        (await act.Should().ThrowAsync<MergeException>()).Which.Message.Should().Contain("Nur verschieben");
    }
}

/// <summary>Zustand „bereit“ mit dem Ersatz-Läufer.</summary>
internal sealed class FakeHuginRuntime(IHuginProcessRunner runner, HuginStatus status) : IHuginRuntime
{
    public HuginStatus GetStatus() => status;

    public IHuginProcessRunner CreateRunner() => runner;

    public string? CreateWorkDirectory(string parent)
    {
        var dir = Path.Combine(parent, "hugin-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(dir);
        return dir;
    }
}

/// <summary>
/// Ersatz für die Hugin-Werkzeuge: schreibt, was die echten schreiben würden (Projekte mit Kontrollpunkten und Lage, Leinwand, verzerrte
/// Bilder, ein überblendetes RGBA-TIFF mit Deckung) und merkt sich jeden Aufruf. Kann ein Werkzeug blockieren (bis zum Abbrechen) oder
/// scheitern lassen.
/// </summary>
internal sealed class FakeHuginRunner : IHuginProcessRunner
{
    public List<HuginRun> Calls { get; } = [];

    public IReadOnlyList<string> Tools => Calls.Select(c => c.Tool).ToList();

    public string? Block { get; set; }

    public string? Fail { get; set; }

    /// <summary>Ein Aufruf von <c>autooptimiser</c> mit diesem Argument endet mit Zeitüberschreitung (z. B. „-m“: Belichtung, optional).</summary>
    public string? TimeOutArg { get; set; }

    /// <summary><c>cpclean -w</c> nimmt dem Paar 1–2 alle Punkte (eine Ausreißer-Runde würde die Kette trennen).</summary>
    public bool PruneSplits { get; set; }

    public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<string> CanceledTools { get; } = [];

    /// <summary>Mittlerer Restfehler, den die nächsten <c>checkpto</c>-Aufrufe melden (leer: 0,40 px).</summary>
    public Queue<double> CheckptoMeans { get; } = new();

    public async Task<HuginRunResult> RunAsync(HuginRun run, HuginJobControl control, CancellationToken ct)
    {
        lock (Calls)
        {
            Calls.Add(run);
        }

        if (run.Tool == Block)
        {
            Blocked.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                CanceledTools.Add(run.Tool);
                throw;
            }
        }

        if (TimeOutArg is { } arg && run.Tool == "autooptimiser" && run.Arguments.Contains(arg))
        {
            throw new HuginToolException(run.Tool, $"Hugin-Werkzeug „{run.Tool}“ hat die Zeitgrenze überschritten.", timedOut: true);
        }

        if (run.Tool == Fail)
        {
            throw new HuginToolException(run.Tool, $"Hugin-Werkzeug „{run.Tool}“ ist gescheitert (Code 1).");
        }

        var dir = run.WorkingDirectory;
        var args = run.Arguments;
        string Output() => Path.Combine(dir, args[args.ToList().IndexOf("-o") + 1]);
        string Input() => Path.Combine(dir, args[^1]);
        switch (run.Tool)
        {
            case "cpfind":
            {
                var p = PtoProject.Load(Input());
                var n = p.Images.Count;
                var lines = File.ReadAllLines(Input()).ToList();
                for (var i = 0; i + 1 < n; i++)
                {
                    for (var k = 0; k < 8; k++)
                    {
                        lines.Add(string.Create(CultureInfo.InvariantCulture, $"c n{i} N{i + 1} x{600 + k * 10} y{100 + k * 50} X{200 + k * 10} Y{100 + k * 50} t0"));
                    }
                }

                File.WriteAllLines(Output(), lines);
                break;
            }

            case "autooptimiser" when args.Contains("-p") || args.Contains("-a"):
            {
                var p = PtoProject.Load(Input());
                var images = p.Images;
                for (var i = 0; i < images.Count; i++)
                {
                    images[i].Set("y", i * 30.0 - 30);
                }

                p.Save(Output());
                break;
            }

            case "cpclean" when PruneSplits && args.Contains("-w"):
                File.WriteAllLines(Output(), File.ReadAllLines(Input()).Where(l => !(l.StartsWith("c ", StringComparison.Ordinal) && l.Contains(" n1 ", StringComparison.Ordinal) && l.Contains(" N2 ", StringComparison.Ordinal))));
                break;
            case "cpclean" or "linefind" or "autooptimiser":
                File.Copy(Input(), Output(), overwrite: true);
                break;
            case "checkpto":
                var mean = CheckptoMeans.TryDequeue(out var queued) ? queued : 0.40;
                return new HuginRunResult(0, string.Create(CultureInfo.InvariantCulture, $"Control points statistics\n\tMean error        : {mean:0.00}\n") + "\tStandard deviation: 0.20\n\tMinimum           : 0.01\n\tMaximum           : 1.50\nAll images are connected.\n");
            case "pano_modify":
            {
                var p = PtoProject.Load(Input());
                var fov = args.First(a => a.StartsWith("--fov=", StringComparison.Ordinal));
                var pano = p.Panorama;
                pano.Set("f", args[args.ToList().IndexOf("-p") + 1]);
                var full = fov == "--fov=360x180";
                pano.Set("w", 2400);
                pano.Set("h", full ? 1200 : 800);
                pano.Set("v", full ? 360 : 150);
                pano.Set("S", full ? "0,2400,0,1200" : "40,2360,60,760");
                p.Save(Output());
                break;
            }

            case "nona":
            {
                var p = PtoProject.Load(Input());
                for (var i = 0; i < p.Images.Count; i++)
                {
                    using var m = new Mat(40, 60, MatType.CV_8UC4, new Scalar(80, 120, 160, 255));
                    Cv2.ImEncode(".tif", m, out var bytes);
                    File.WriteAllBytes(Path.Combine(dir, string.Create(CultureInfo.InvariantCulture, $"remap{i:0000}.tif")), bytes);
                    run.OnOutput?.Invoke("remapping src" + i);
                }

                break;
            }

            case "enblend":
            {
                var f = args.First(a => a.StartsWith("-f", StringComparison.Ordinal))[2..].Split('+')[0].Split('x');
                int w = int.Parse(f[0], CultureInfo.InvariantCulture), h = int.Parse(f[1], CultureInfo.InvariantCulture);
                using var image = new Mat(h, w, MatType.CV_8UC4, new Scalar(0, 0, 0, 0));
                var rnd = new Random(5);
                using (var inner = new Mat(image, new Rect(w / 20, h / 10, w - w / 10, h - h / 5)))
                {
                    inner.SetTo(new Scalar(90, 140, 190, 255));
                    for (var i = 0; i < 200; i++)
                    {
                        Cv2.Circle(inner, new Point(rnd.Next(inner.Width), rnd.Next(inner.Height)), 3 + rnd.Next(20), new Scalar(rnd.Next(256), rnd.Next(256), rnd.Next(256), 255), -1);
                    }
                }

                Cv2.ImEncode(".tif", image, out var bytes);
                File.WriteAllBytes(Output(), bytes);
                break;
            }
        }

        return new HuginRunResult(0, string.Empty);
    }
}
