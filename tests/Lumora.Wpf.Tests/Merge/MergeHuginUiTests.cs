using System.Diagnostics;
using System.IO;
using System.Windows;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Merge.Panorama.Hugin;
using Lumora.Imaging.Series;
using Lumora.Merge;
using Lumora.SeriesUi;
using Lumora.Services.ModelPackages;
using Lumora.Settings.ModelPackages;
using Lumora.Wpf.Tests.Fixtures;
using Lumora.Wpf.Tests.Series;
using Lumora.Wpf.Tests.Settings;
using Lumora.Wpf.Tests.Shell;
using Wpf.Ui.Appearance;

namespace Lumora.Wpf.Tests.Merge;

/// <summary>
/// Oberfläche von „Mit Hugin rechnen“ (ADR-0078 Stufe 3 Teil C, Mockup 28 Ansichten 5 und 15): ohne Hugin ausgegraut mit Grund und Verweis auf
/// Modelle &amp; Daten; bereit → wählbar, ein Wechsel startet eine neue Vorschau-Sitzung mit dem Werkzeug und merkt die Wahl; „Nur verschieben“
/// ist mit Hugin gesperrt; Vorauswahl aus den Einstellungen bzw. dem Rezept; Fertig-Ansicht nennt „Hugin 2026.0.0“; Einstellungen zeigen den
/// Zustand und speichern die Vorauswahl; der Stapel-Dialog nennt das Werkzeug; Modelle &amp; Daten führt Hugin unter „Programme“.
/// </summary>
[Collection(UiTestCollection.Name)]
public sealed class MergeHuginUiTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly HuginStatus Ready = new(HuginState.Ready, "2026.0.0", null);
    private readonly string _root = TestImages.CreateTempDirectory();

    public MergeHuginUiTests()
    {
        MergeViewModel.SourceDebounce = TimeSpan.FromMilliseconds(10);
        MergeViewModel.BoostDebounce = TimeSpan.FromMilliseconds(10);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static Task OnUiAsync(Func<Task> scenario) => TestUiThread.Dispatcher.InvokeAsync(scenario).Task.Unwrap().WaitAsync(Timeout);

    private static async Task WaitUntilAsync(Func<bool> condition, string what = "Bedingung")
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > Timeout)
            {
                throw new TimeoutException(what + " nicht erreicht");
            }

            await Task.Delay(15);
        }
    }

    private MergeUiTests.FakeMergeService Service(HuginStatus? hugin = null, MergeTool tool = MergeTool.Lumora) => new(_root)
    {
        Sources =
        [
            new MergeSourceInfo(1, 0, "IMG_0001.JPG", new DateTime(2025, 6, 14, 10, 0, 0), "Handy", 4000, 3000, 6_000_000, MergeSourceState.Usable),
            new MergeSourceInfo(2, 1, "IMG_0002.JPG", new DateTime(2025, 6, 14, 10, 0, 2), "Handy", 4000, 3000, 6_000_000, MergeSourceState.Usable),
            new MergeSourceInfo(3, 2, "IMG_0003.JPG", new DateTime(2025, 6, 14, 10, 0, 4), "Handy", 4000, 3000, 6_000_000, MergeSourceState.Usable),
        ],
        Hugin = hugin ?? new HuginStatus(HuginState.NotInstalled, null, MergeTexts.HuginNotInstalled),
        Settings = MergeSettings.Default with { Tool = tool },
    };

    [Fact]
    public Task Ohne_Hugin_ausgegraut_mit_Grund_und_Verweis_auf_Modelle_und_Daten() => OnUiAsync(async () =>
    {
        var service = Service(tool: MergeTool.Hugin);
        var results = new Results();
        await using var vm = new MergeViewModel(service, new MergeStart([1, 2, 3]), results: results);
        await vm.LoadAsync();
        await WaitUntilAsync(() => vm.Preview is not null, "Vorschau");

        vm.UseHugin.Should().BeFalse("Hugin vorausgewählt, aber nicht geladen: die eigene Kette rechnet");
        vm.CanUseHugin.Should().BeFalse();
        vm.HuginText.Should().Be("Mit Hugin rechnen");
        vm.HuginHint.Should().Contain("Modelle & Daten");
        vm.ShowHuginLink.Should().BeTrue();
        service.Sessions.Should().ContainSingle().Which.Request.Tool.Should().Be(MergeTool.Lumora);

        vm.UseHugin = true;
        vm.UseHugin.Should().BeFalse("nicht wählbar");
        service.Sessions.Should().HaveCount(1);

        vm.OpenModelPackagesCommand.Execute(null);
        results.ModelPackagesOpened.Should().Be(1);
    });

    [Fact]
    public Task Hugin_bereit_ein_Wechsel_startet_eine_neue_Sitzung_und_sperrt_Nur_verschieben() => OnUiAsync(async () =>
    {
        var service = Service(Ready);
        await using var vm = new MergeViewModel(service, new MergeStart([1, 2, 3]));
        await vm.LoadAsync();
        await WaitUntilAsync(() => vm.Preview is not null, "Vorschau");
        vm.SelectProjection(PanoramaProjection.ShiftOnly);

        vm.CanUseHugin.Should().BeTrue();
        vm.HuginText.Should().Be("Mit Hugin rechnen · Hugin 2026.0.0");
        vm.ShowHuginLink.Should().BeFalse();
        vm.Projections.Should().OnlyContain(p => p.IsAvailable);

        vm.UseHugin = true;
        await WaitUntilAsync(() => service.Sessions.Count >= 2 && vm.Preview is not null && !vm.IsComputing, "neue Sitzung mit Hugin");

        service.Sessions[^1].Request.Tool.Should().Be(MergeTool.Hugin);
        service.RememberedTools.Should().Equal(MergeTool.Hugin);
        var shift = vm.Projections.Single(p => p.Projection == PanoramaProjection.ShiftOnly);
        shift.IsAvailable.Should().BeFalse();
        shift.UnavailableReason.Should().Contain("eigene Kette");
        vm.SelectedProjection.Should().Be(PanoramaProjection.Auto, "„Nur verschieben“ war gewählt — mit Hugin gilt Automatisch");

        // Speichern: Fertig-Ansicht nennt das Werkzeug
        await vm.SaveCommand.ExecuteAsync(null);
        vm.DoneRows.Should().Contain(r => r.Label == "Werkzeug" && r.Value == "Hugin 2026.0.0");
        vm.Steps.Select(s => s.Text).Should().Contain("Verzerren (Hugin)").And.Contain("Überblenden (Hugin)");

        // zurück zur eigenen Kette: wieder neue Sitzung, „Nur verschieben“ wählbar
        vm.Phase.Should().Be(MergePhase.Done);
    });

    [Fact]
    public Task Vorauswahl_aus_Einstellungen_und_aus_dem_Rezept() => OnUiAsync(async () =>
    {
        var service = Service(Ready, MergeTool.Hugin);
        await using (var vm = new MergeViewModel(service, new MergeStart([1, 2, 3])))
        {
            await vm.LoadAsync();
            await WaitUntilAsync(() => vm.Preview is not null, "Vorschau");
            vm.UseHugin.Should().BeTrue();
            service.Sessions[^1].Request.Tool.Should().Be(MergeTool.Hugin);
            service.RememberedTools.Should().BeEmpty("die Vorauswahl ist keine neue Wahl");
        }

        var recompute = Service(Ready, MergeTool.Hugin);
        await using (var vm = new MergeViewModel(recompute, new MergeStart([1, 2, 3], RecomputeOf: 9, Tool: MergeTool.Lumora)))
        {
            await vm.LoadAsync();
            await WaitUntilAsync(() => vm.Preview is not null, "Vorschau");
            vm.UseHugin.Should().BeFalse("„Neu berechnen…“ nimmt das Werkzeug aus dem Rezept");
        }
    });

    [Fact]
    public Task Fenster_zeigt_den_Werkzeug_Bereich_hell_und_dunkel_ohne_Binding_Fehler() => OnUiAsync(async () =>
    {
        foreach (var hugin in new[] { Ready, new HuginStatus(HuginState.NotInstalled, null, MergeTexts.HuginNotInstalled) })
        {
            using var errors = new MergeUiTests.BindingErrors();
            var vm = new MergeViewModel(Service(hugin), new MergeStart([1, 2, 3]));
            var window = new MergeWindow(vm) { ShowActivated = false, Left = -20000, WindowStartupLocation = WindowStartupLocation.Manual };
            window.Show();
            try
            {
                await WaitUntilAsync(() => vm.Preview is not null, "Vorschau");
                foreach (var theme in new[] { ApplicationTheme.Light, ApplicationTheme.Dark })
                {
                    ApplicationThemeManager.Apply(theme);
                    window.UpdateLayout();
                }

                FindByAutomationId(window, "MergeTool").Should().NotBeNull();
                FindByAutomationId(window, "MergeUseHugin")!.IsEnabled.Should().Be(hugin.IsReady);
                errors.Messages.Should().BeEmpty();
            }
            finally
            {
                window.Close();
                ApplicationThemeManager.Apply(ApplicationTheme.Dark);
            }
        }
    });

    private static FrameworkElement? FindByAutomationId(DependencyObject root, string id)
    {
        if (root is FrameworkElement fe && System.Windows.Automation.AutomationProperties.GetAutomationId(fe) == id)
        {
            return fe;
        }

        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FindByAutomationId(System.Windows.Media.VisualTreeHelper.GetChild(root, i), id) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    [Fact]
    public Task Einstellungen_zeigen_Hugin_und_speichern_die_Vorauswahl() => OnUiAsync(async () =>
    {
        var service = Service(Ready);
        using var vm = new MergeSettingsViewModel(service);
        var opened = 0;
        vm.OpenModelPackages = () => opened++;
        await vm.RefreshAsync();
        await WaitUntilAsync(() => vm.HuginReady is not null, "Hugin geprüft");

        vm.HuginState.Should().Be("bereit · Version 2026.0.0");
        vm.HuginDetail.Should().Contain("GPL");
        vm.ToolLumora.Should().BeTrue();
        vm.CanChooseHugin.Should().BeTrue();

        vm.ToolHugin = true;
        await WaitUntilAsync(() => service.Saved.Count > 0 && service.Saved[^1].Tool == MergeTool.Hugin, "Vorauswahl gespeichert");

        vm.ShowModelPackagesCommand.Execute(null);
        opened.Should().Be(1);

        vm.ApplyHugin(new HuginStatus(HuginState.NotInstalled, null, MergeTexts.HuginNotInstalled));
        vm.HuginState.Should().Be("nicht geladen");
        vm.HuginDetail.Should().Contain("Modelle & Daten");
        vm.ApplyHugin(new HuginStatus(HuginState.Broken, null, MergeTexts.HuginBroken("Es fehlen Werkzeuge: nona.")));
        vm.HuginState.Should().Be("unvollständig");
        vm.HuginDetail.Should().Contain("nona");
    });

    [Fact]
    public async Task Stapel_Dialog_nennt_das_Werkzeug_aus_der_Vorauswahl_und_gibt_es_mit()
    {
        var plan = new SeriesBatchPlan(2, [new SeriesBatchGroup(MergeMethod.Panorama, PanoramaProjection.Spherical360, 2, [1, 2])],
            52, 0, 0, SuggestBackground: false, TimeSpan.FromMinutes(5), Tool: MergeTool.Hugin, ToolName: "Hugin 2026.0.0");
        var vm = new SeriesBatchDialogViewModel(new FakeBatchMerge(plan), [1, 2]);
        await vm.LoadAsync();
        vm.ToolText.Should().Be("Werkzeug: Hugin 2026.0.0 (Vorauswahl aus den Einstellungen)");
        vm.ConfirmCommand.Execute(null);
        vm.Result!.Tool.Should().Be(MergeTool.Hugin);

        var missing = new SeriesBatchDialogViewModel(new FakeBatchMerge(plan with { Tool = MergeTool.Lumora, ToolName = MergeTexts.LumoraTool, ToolNote = "Hugin ist nicht geladen. Es rechnet die eigene Kette." }), [1, 2]);
        await missing.LoadAsync();
        missing.ToolText.Should().Be("Werkzeug: Lumora (eigene Kette) (Vorauswahl aus den Einstellungen) — Hugin ist nicht geladen. Es rechnet die eigene Kette.");
    }

    [Fact]
    public Task Modelle_und_Daten_fuehrt_Hugin_unter_Programme() => OnUiAsync(async () =>
    {
        var bin = Path.Combine(_root, "hugin", "Hugin", "bin");
        Directory.CreateDirectory(bin);
        foreach (var tool in HuginPackage.RequiredTools)
        {
            File.WriteAllBytes(Path.Combine(bin, tool + ".exe"), [0x4D, 0x5A]);
        }

        var source = new HuginPackageSource(new ModelStorage(Path.Combine(_root, "models")), new NoDownloads(), new MsiExecExtractor(), overrideDirectory: bin);
        var manager = new ModelPackageManager([source], new NoMetadata());
        var vm = new ModelPackagesViewModel(manager, new ModelPackagesViewModelTests.RecordingDialogs());
        await vm.RefreshAsync();

        vm.ProgramItems.Should().ContainSingle();
        var item = vm.ProgramItems[0];
        item.Name.Should().Be("Hugin");
        item.VersionText.Should().Be("Version 2026.0.0");
        item.LicenseText.Should().Contain("GPL");
        item.StateText.Should().Be("geladen");
        item.IsOverridden.Should().BeTrue();
        vm.ModelItems.Should().BeEmpty();
        vm.Dispose();
    });

    private sealed class NoDownloads : IModelDownloader
    {
        public Task DownloadAsync(Uri source, string target, long expectedSize, IProgress<long>? progress, CancellationToken ct) => throw new InvalidOperationException();
    }

    private sealed class NoMetadata : IModelMetadataClient
    {
        public Task<string> GetStringAsync(Uri uri, CancellationToken ct) => throw new InvalidOperationException();
    }

    private sealed class Results : IMergeResultActions
    {
        public int ModelPackagesOpened { get; private set; }

        public bool IsExplorerBlocked => true;

        public Task OpenResultAsync(int resultFileId, Window? owner) => Task.CompletedTask;

        public Task ShowInGalleryAsync(int resultFileId, string name) => Task.CompletedTask;

        public Task<MergeUndoOutcome> UndoAsync(int batchId) => Task.FromResult(new MergeUndoOutcome(true, "ok"));

        public Task EnhanceAsync(int resultFileId, Window? owner) => Task.CompletedTask;

        public string? ShowInExplorer(string path) => null;

        public void OpenModelPackages() => ModelPackagesOpened++;
    }
}
