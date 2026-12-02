using System.Diagnostics;
using Lumora.Imaging.Merge.Panorama.Hugin;
using Lumora.Imaging.Protocol;
using Lumora.Services.ModelPackages;

namespace Lumora.Imaging.Tests.Merge;

/// <summary>
/// Bausteine von „Mit Hugin rechnen“ ohne Hugin (Stufe 3 Teil C): PTO lesen und schreiben (Verknüpfungen beim Auslassen von Bildern,
/// Größe für die volle Auflösung, Pfade nur als Namen), Geometrie (Bildwinkel, Vorschlag, Restfehler aus <c>checkpto</c>, Leinwand),
/// werkzeugtaugliche Pfade (ANSI-Codepage bzw. kurzer Name) und der Prozess-Läufer mit einem Ersatz-Programm (<c>cmd.exe</c> unter dem
/// Namen eines Hugin-Werkzeugs): Arbeitsordner und TEMP/TMP, Fehlercode, Zeitgrenze und Abbrechen samt Kindprozess.
/// </summary>
[Collection(SoloTestCollection.Name)]
public sealed class HuginBuildingBlocksTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Lumora.Imaging.Tests", "hugin-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
        }
        catch (IOException)
        {
        }
    }

    private const string Sample = """
        # hugin project file
        #hugin_ptoversion 2
        p f2 w3000 h1500 v360  k0 E-0.09 R0 n"TIFF_m c:LZW r:CROP"
        m i0

        # image lines
        #-hugin  cropFactor=1
        i w800 h600 f0 v59.5 Ra0 Rb0 Rc0 Rd0 Re0 Eev0 Er1 Eb1 r0 p0 y-30 TrX0 TrY0 TrZ0 Tpy0 Tpp0 j0 a0 b-0.01 c0 d4 e-2 g0 t0 Va1 Vb0 Vc0 Vd0 Vx0 Vy0  Vm5 n"C:\Users\x\temp\hugin-1\src000.tif"
        #-hugin  cropFactor=1
        i w800 h600 f0 v=0 Ra=0 Rb=0 Rc=0 Rd=0 Re=0 Eev-0.2 Er1 Eb1 r0.5 p1 y0 TrX0 TrY0 TrZ0 Tpy0 Tpp0 j0 a=0 b=0 c=0 d=0 e=0 g=0 t=0 Va=0 Vb=0 Vc=0 Vd=0 Vx=0 Vy=0  Vm5 n"C:\Users\x\temp\hugin-1\src001.tif"
        #-hugin  cropFactor=1
        i w800 h600 f0 v=0 Ra=0 Rb=0 Rc=0 Rd=0 Re=0 Eev0.1 Er1 Eb1 r0 p0 y30 TrX0 TrY0 TrZ0 Tpy0 Tpp0 j0 a=0 b=0 c=0 d=0 e=0 g=0 t=0 Va=0 Vb=0 Vc=0 Vd=0 Vx=0 Vy=0  Vm5 n"C:\Users\x\temp\hugin-1\src002.tif"

        v

        # control points
        c n0 N1 x700 y100 X100 Y110 t0
        c n1 N2 x710 y300 X120 Y305 t0
        c n2 N2 x10 y10 X10 Y500 t1
        """;

    [Fact]
    public void Projekt_lesen_Namen_kuerzen_und_Werte_aufloesen()
    {
        var p = PtoProject.Parse(Sample);
        p.NormalizeImageNames();

        p.Images.Should().HaveCount(3);
        p.Images.Select(i => i.Text("n")).Should().Equal("src000.tif", "src001.tif", "src002.tif");
        p.Panorama.Text("n").Should().Be("TIFF_m c:LZW r:CROP");
        p.Resolved(2, "v").Should().Be(59.5, "v=0 verweist auf Bild 0");
        p.Images[1].Link("v").Should().Be(0);
        HuginGeometry.CountControlPoints(p).Should().Be(2, "Linien-Punkte zählen nicht");
        HuginGeometry.LargestConnectedGroup(p).Should().Equal(0, 1, 2);
        p.WithoutControlPoints().ToString().Should().NotContain("\nc ").And.NotContain("C:\\");
    }

    [Fact]
    public void Ausgelassener_Anker_gibt_seine_Optik_an_das_naechste_Bild_weiter()
    {
        var p = PtoProject.Parse(Sample);

        var kept = p.KeepImages([1, 2]);

        kept.Images.Should().HaveCount(2);
        kept.Images[0].Number("v").Should().Be(59.5, "neuer Anker mit dem aufgelösten Wert");
        kept.Images[0].Number("b").Should().Be(-0.01);
        kept.Images[1].Link("v").Should().Be(0);
        kept.ControlPoints.Should().HaveCount(2);
        kept.ControlPoints[0].Number("n").Should().Be(0);
        kept.ControlPoints[0].Number("N").Should().Be(1);
        kept.ToString().Should().NotContain("#-hugin");
    }

    [Fact]
    public void Volle_Aufloesung_skaliert_die_Mittenverschiebung_und_setzt_Namen()
    {
        var p = PtoProject.Parse(Sample);

        var full = p.WithImages([("src000.tif", 4000, 3000), ("src001.tif", 4000, 3000), ("src002.tif", 4000, 3000)]);

        full.Images[0].Number("w").Should().Be(4000);
        full.Images[0].Number("d").Should().Be(20, "4 px bei 800 px Breite = 20 px bei 4000 px");
        full.Images[0].Number("e").Should().Be(-10);
        full.Images[1].Link("d").Should().Be(0, "verknüpfte Werte bleiben verknüpft");
        full.Images[0].Number("v").Should().Be(59.5);
    }

    [Fact]
    public void Zu_optimierende_Groessen_stehen_vor_den_Kontrollpunkten()
    {
        var p = PtoProject.Parse(Sample);
        p.SetOptimizeVariables(["v0", "y1"]);
        var text = p.ToString();
        text.IndexOf("v v0", StringComparison.Ordinal).Should().BeLessThan(text.IndexOf("c n0", StringComparison.Ordinal));
        text.Should().Contain("v y1");
    }

    [Fact]
    public void Geometrie_Bildwinkel_Leinwand_Restfehler_und_Vorschlag()
    {
        HuginGeometry.HfovFromFocal35(30, 800, 600).Should().BeApproximately(60.0, 0.3);
        HuginGeometry.VfovOf(59.5, 800, 600).Should().BeApproximately(46.4, 0.3);
        HuginGeometry.ProjectionOf(WireProjection.Spherical360).Should().Be(HuginGeometry.Equirectangular);
        HuginGeometry.ProjectionOf(WireProjection.Vertical).Should().Be(HuginGeometry.TransverseMercator);
        HuginGeometry.ProjectionOf(WireProjection.ShiftOnly).Should().BeNull();
        HuginGeometry.RelativeYaw(10, 350).Should().Be(20);

        var stats = HuginGeometry.ParseCheckpto("Control points statistics\n\tMean error        : 2.35\n\tStandard deviation: 1.25\n\tMinimum           : 0.33\n\tMaximum           : 5.96\n");
        stats.Should().Be((2.35, 1.25, 5.96));
        HuginGeometry.ParseCheckpto("nichts").Should().BeNull();

        var canvas = HuginGeometry.ReadCanvas(PtoProject.Parse("p f2 w4000 h2000 v360 E0 R0 S0,4000,300,1500 n\"TIFF_m\"\n"));
        canvas.Should().Be(new HuginCanvas(2, 360, 4000, 2000, 0, 300, 4000, 1200, true));

        var p = PtoProject.Parse(Sample);
        HuginGeometry.Suggest(p, null, out var reason, out var is360).Should().Be(WireProjection.Cylindrical);
        reason.Should().StartWith("wide:");
        is360.Should().BeFalse();
        HuginGeometry.Suggest(p, [(0, 0), (130, -20), (250, -30)], out reason, out _).Should().Be(WireProjection.Cylindrical, "Gier-Spanne 250° mit Gimbal");
        reason.Should().Be("gimbal");
        HuginGeometry.Suggest(p, [(0, 0), (2, -40), (1, -80)], out _, out _).Should().Be(WireProjection.Vertical);
        HuginGeometry.CountRows([0, 1, -40, -41], 46).Should().Be(2);
    }

    [Fact]
    public void Neues_Projekt_verknuepft_gleiche_Optik_und_setzt_die_Startlage()
    {
        var p = HuginGeometry.CreateProject([
            new HuginImage("src000.tif", 800, 600, 59.5, 0, -10, 0),
            new HuginImage("src001.tif", 800, 600, 59.5, 45, -10, 1),
            new HuginImage("src002.tif", 600, 800, 46.4, 90, -10, 0)]);

        p.Images[0].Number("v").Should().Be(59.5);
        p.Images[1].Link("v").Should().Be(0);
        p.Images[2].Number("v").Should().Be(46.4, "andere Maße: eigene Optik");
        p.Images[1].Number("y").Should().Be(45);
        p.Images[1].Number("r").Should().Be(1);
        p.Images[2].Text("n").Should().Be("src002.tif");
    }

    [Fact]
    public void Werkzeugtaugliche_Pfade()
    {
        HuginPaths.IsAnsiSafe(@"C:\Temp\Lumora\temp").Should().BeTrue();
        HuginPaths.IsAnsiSafe("Fotos 😀").Should().BeFalse("Emojis gibt es in keiner ANSI-Codepage");
        HuginPaths.ToolSafe(@"C:\Temp\x").Should().Be(@"C:\Temp\x");

        // Ordner mit Emoji: kurzer Name (wenn das Laufwerk welche führt) oder gar nicht — nie ein Pfad, den die Werkzeuge nicht öffnen
        var emoji = Path.Combine(_dir, "Fotos 😀");
        Directory.CreateDirectory(emoji);
        var safe = HuginPaths.ToolSafe(emoji);
        if (safe is not null)
        {
            HuginPaths.IsAnsiSafe(safe).Should().BeTrue();
            Directory.Exists(safe).Should().BeTrue();
        }

        // ohne kurzen Namen (ein Ordner, den es nicht gibt, hat keinen): gar nicht — dieser Weg wird immer geprüft (S13)
        HuginPaths.ToolSafe(Path.Combine(_dir, "fehlt 😀")).Should().BeNull();
    }

    // ------------------------------------------------------------------ Prozess-Läufer mit Ersatz-Programm

    /// <summary><c>cmd.exe</c> als „cpfind.exe“ in einem eigenen bin-Ordner (Ersatz für ein Hugin-Werkzeug).</summary>
    private HuginProcessRunner Runner()
    {
        var bin = Path.Combine(_dir, "bin");
        Directory.CreateDirectory(bin);
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(bin, "cpfind.exe"), overwrite: true);
        return new HuginProcessRunner(bin, null);
    }

    private string Work(string name = "work")
    {
        var dir = Path.Combine(_dir, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task Laeufer_setzt_Arbeitsordner_TEMP_TMP_und_Threads()
    {
        var runner = Runner();
        var work = Work("Arbeit");
        var control = new HuginJobControl(3, lowPriority: false);

        var result = await runner.RunAsync(new HuginRun("cpfind", ["/c", "set & cd"], work, TimeSpan.FromMinutes(1)), control, CancellationToken.None);

        result.ExitCode.Should().Be(0);
        result.Output.Should().Contain("TEMP=" + work).And.Contain("TMP=" + work).And.Contain("OMP_NUM_THREADS=3");
        result.Output.TrimEnd().Should().EndWith(work, "der Arbeitsordner ist das aktuelle Verzeichnis");
    }

    [Fact]
    public async Task Laeufer_meldet_Fehlercode_fehlende_Werkzeuge_und_Zeitgrenze()
    {
        var runner = Runner();
        var work = Work();
        var control = new HuginJobControl(1, false);

        var failed = () => runner.RunAsync(new HuginRun("cpfind", ["/c", "exit 3"], work, TimeSpan.FromMinutes(1)), control, CancellationToken.None);
        (await failed.Should().ThrowAsync<HuginToolException>()).Which.Message.Should().Contain("Code 3");

        var any = await runner.RunAsync(new HuginRun("cpfind", ["/c", "exit 2"], work, TimeSpan.FromMinutes(1), AnyExitCode: true), control, CancellationToken.None);
        any.ExitCode.Should().Be(2);

        var missing = () => runner.RunAsync(new HuginRun("nona", [], work, TimeSpan.FromMinutes(1)), control, CancellationToken.None);
        (await missing.Should().ThrowAsync<HuginToolException>()).Which.Message.Should().Contain("fehlt");

        var slow = () => runner.RunAsync(new HuginRun("cpfind", ["/c", "ping -n 30 127.0.0.1 > nul"], work, TimeSpan.FromSeconds(1)), control, CancellationToken.None);
        (await slow.Should().ThrowAsync<HuginToolException>()).Which.TimedOut.Should().BeTrue();
    }

    [Fact]
    public async Task Abbrechen_beendet_den_ganzen_Prozessbaum()
    {
        var runner = Runner();
        var work = Work();
        var marker = Path.Combine(work, "kind.txt");
        using var cts = new CancellationTokenSource();
        var pingsBefore = Process.GetProcessesByName("PING").Length;

        // cmd startet ping als Kindprozess; erst wenn er läuft, abbrechen
        var run = runner.RunAsync(new HuginRun("cpfind", ["/c", "echo los>kind.txt & ping -n 120 127.0.0.1 > nul"], work, TimeSpan.FromMinutes(5)), new HuginJobControl(1, true), cts.Token);
        var until = DateTime.UtcNow.AddSeconds(20);
        while ((!File.Exists(marker) || Process.GetProcessesByName("PING").Length <= pingsBefore) && DateTime.UtcNow < until)
        {
            await Task.Delay(50);
        }

        // der Kindprozess muss wirklich laufen (S13: sonst bestand der Test auch ohne ihn) und im Auftrag des Werkzeugs stecken
        var pings = Process.GetProcessesByName("PING");
        pings.Length.Should().BeGreaterThan(pingsBefore, "ping wurde gestartet");
        pings.Any(p => InJob(p)).Should().BeTrue("der Kindprozess erbt den Windows-Auftrag");

        var clock = Stopwatch.StartNew();
        cts.Cancel();
        await FluentActions.Awaiting(() => run).Should().ThrowAsync<OperationCanceledException>();
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        until = DateTime.UtcNow.AddSeconds(10);
        while (Process.GetProcessesByName("PING").Length > pingsBefore && DateTime.UtcNow < until)
        {
            await Task.Delay(50);
        }

        Process.GetProcessesByName("PING").Length.Should().BeLessThanOrEqualTo(pingsBefore, "der Kindprozess endet mit");
    }

    private static bool InJob(Process p)
    {
        try
        {
            return IsProcessInJob(p.Handle, 0, out var inJob) && inJob;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool IsProcessInJob(nint process, nint job, out bool result);

    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int infoClass, out uint info, int length, out int returned);

    [Fact]
    public async Task Werkzeug_erbt_die_Fehlerbehandlung_ohne_Windows_Fehlerbericht()
    {
        // S8: der Auftrag allein verhindert bei abort/__fastfail keinen Bericht (gemessen: Bericht unter ProgramData\…\WER und Speicherabzug in
        // %LOCALAPPDATA%\CrashDumps) — jedes Werkzeug startet deshalb mit SEM_NOGPFAULTERRORBOX; Lumora selbst behält seine Fehlerbehandlung
        var runner = Runner();
        var work = Work("fehler");
        var own = GetErrorMode();
        var run = runner.RunAsync(new HuginRun("cpfind", ["/c", "ping -n 6 127.0.0.1 > nul"], work, TimeSpan.FromMinutes(1)), new HuginJobControl(1, false), CancellationToken.None);
        var bin = Path.Combine(_dir, "bin", "cpfind.exe");
        Process? tool = null;
        var until = DateTime.UtcNow.AddSeconds(20);
        while (tool is null && DateTime.UtcNow < until)
        {
            tool = Process.GetProcessesByName("cpfind").FirstOrDefault(p =>
            {
                try
                {
                    return string.Equals(p.MainModule?.FileName, bin, StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    return false;
                }
            });
            await Task.Delay(30);
        }

        tool.Should().NotBeNull("das Werkzeug läuft");
        NtQueryInformationProcess(tool!.Handle, 12 /* ProcessDefaultHardErrorMode */, out var mode, sizeof(uint), out _).Should().Be(0);
        (mode & 0x0002).Should().Be(0x0002u, "SEM_NOGPFAULTERRORBOX geerbt: kein Fehlerbericht, kein Speicherabzug");
        GetErrorMode().Should().Be(own, "Lumora selbst ändert seine Fehlerbehandlung nicht dauerhaft");
        await run;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetErrorMode();

    [Fact]
    public void Nebenbei_bekommt_der_laufende_Prozess_niedrige_Prioritaet_und_im_Vordergrund_wieder_normale()
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c ping -n 20 127.0.0.1 > nul") { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            var control = new HuginJobControl(8, lowPriority: false);
            control.Attach(process);
            process.PriorityClass.Should().Be(ProcessPriorityClass.Normal);

            control.SetBackground(4);

            process.Refresh();
            process.PriorityClass.Should().Be(ProcessPriorityClass.BelowNormal);
            control.Threads.Should().Be(4);

            // wieder im Vordergrund (alle Kerne): normale Priorität, auch für den laufenden Prozess
            control.SetThreads(Environment.ProcessorCount);
            process.Refresh();
            process.PriorityClass.Should().Be(ProcessPriorityClass.Normal);
            control.LowPriority.Should().BeFalse();
            control.Detach(process);
        }
        finally
        {
            process.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void Paket_Werkzeuge_und_Override_Variable_sind_bekannt()
    {
        HuginPackage.OverrideVariable.Should().Be("LUMORA_HUGIN_DIR");
        HuginPackageSource.MissingTools(_dir).Should().BeEquivalentTo(HuginPackage.RequiredTools);
    }
}
