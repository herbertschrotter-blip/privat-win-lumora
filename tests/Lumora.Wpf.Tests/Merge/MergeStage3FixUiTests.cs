using System.Diagnostics;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Merge.Panorama.Hugin;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Series;
using Lumora.Merge;
using Lumora.Services.Merge;
using Lumora.SeriesUi;
using Lumora.Shell;
using Lumora.Wpf.Tests.Fixtures;
using Lumora.Wpf.Tests.Series;
using Lumora.Wpf.Tests.Shell;

namespace Lumora.Wpf.Tests.Merge;

/// <summary>
/// Befunde aus der Prüfung von Stufe 3 an der Oberfläche (ADR-0078 Nachtrag 0.5.59): Werkzeug aus dem Rezept, OneDrive-Frage beim Wechsel der
/// Quelle (neu fragen, Abbrechen schließt nicht), überholte bzw. gescheiterte Wahl, Optionen während des Wechsels, Größen während einer neuen
/// Sitzung und „Voll“ mit Verkleinerung, Hinweise zu Hugin, LaMa und Hugin beim Aktivieren, Dateiname mit Endung, Stapel ohne „Nur
/// verschieben“ mit Hugin, Leseweg nach dem Wechsel — gegen den Fake-Dienst aus <see cref="MergeUiTests"/>.
/// </summary>
[Collection(UiTestCollection.Name)]
public sealed class MergeStage3FixUiTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly HuginStatus Ready = new(HuginState.Ready, "2026.0.0", null);
    private static readonly DateTime Start = new(2025, 6, 14, 10, 42, 5);
    private readonly string _root = TestImages.CreateTempDirectory();

    public MergeStage3FixUiTests()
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

    private static MergeSourceInfo Photo(int photo, bool raw)
        => raw
            ? new MergeSourceInfo(10 + photo, photo - 1, $"DJI_{photo:0000}.DNG", Start.AddSeconds(photo * 2), "Drohne", 960, 640, 20_000_000, MergeSourceState.Usable,
                Decode: MergeSourceDecode.Dng16, RawFileId: 10 + photo, JpegFileId: photo)
            : new MergeSourceInfo(photo, photo - 1, $"DJI_{photo:0000}.JPG", Start.AddSeconds(photo * 2), "Drohne", 4000, 3000, 6_000_000, MergeSourceState.Usable,
                RawFileId: 10 + photo, JpegFileId: photo);

    private MergeUiTests.FakeMergeService Pairs() => new(_root)
    {
        SourcesFor = choice => choice == MergeSourceChoice.Jpeg ? [Photo(1, false), Photo(2, false), Photo(3, false)] : [Photo(1, true), Photo(2, true), Photo(3, true)],
        SummaryFor = choice => new MergeSourceSummary(choice, choice == MergeSourceChoice.Jpeg ? MergeSourceChoice.Jpeg : MergeSourceChoice.Raw, 3, 3, 3, 3,
            new MergeNote("source:x", "Quelle " + choice)),
    };

    // ---- W1 / W18: Werkzeug aus dem Rezept ---------------------------------------------------------------------------------

    [Fact]
    public Task Neu_berechnen_eines_Lumora_Panoramas_rechnet_mit_der_eigenen_Kette_auch_mit_Hugin_als_Vorauswahl() => OnUiAsync(async () =>
    {
        var store = new MergeUiTests.FakeStore();
        MergeRecipe Recipe(MergeTool? tool) => new(MergeRecipe.CurrentVersion, MergeMethod.Panorama, new MergeOptions(PanoramaProjection.Cylindrical),
            PanoramaProjection.Cylindrical, MergeSphereForm.Band, [], new AlignmentSpec { Cameras = [] }, 1, "Lumora 0.5.58", 100, Tool: tool);
        store.Infos[5] = new MergedPhotoInfo(5, MergeMethod.Panorama, PanoramaProjection.Cylindrical, 3,
            [new MergedSourceEntry(1, 0, false), new MergedSourceEntry(2, 1, false)], "merge:panorama", Recipe(null).ToJson(), DateTime.UtcNow, 0, null);
        store.Infos[6] = new MergedPhotoInfo(6, MergeMethod.Panorama, PanoramaProjection.Cylindrical, 3,
            [new MergedSourceEntry(1, 0, false), new MergedSourceEntry(2, 1, false)], "merge:panorama+hugin", Recipe(MergeTool.Hugin).ToJson(), DateTime.UtcNow, 0, null);
        var windows = new MergeUiTests.FakeWindows();
        var actions = new MergeGalleryActions(new ServiceCollection().BuildServiceProvider(), store, null!, windows);

        await actions.RecomputeAsync(5, null);
        await actions.RecomputeAsync(6, null);

        windows.Shown.Select(s => s.Tool).Should().Equal(MergeTool.Lumora, MergeTool.Hugin);

        // im Fenster: Rezept „eigene Kette“ schlägt die Vorauswahl Hugin
        var service = Pairs();
        service.Hugin = Ready;
        service.Settings = MergeSettings.Default with { Tool = MergeTool.Hugin };
        await using var vm = new MergeViewModel(service, windows.Shown[0] with { FileIds = [1, 2, 3] });
        await vm.LoadAsync();
        await WaitUntilAsync(() => vm.Preview is not null, "Vorschau");
        vm.UseHugin.Should().BeFalse();
        service.Sessions[^1].Request.Tool.Should().Be(MergeTool.Lumora);
    });

    [Fact]
    public Task Rezept_mit_Hugin_ohne_bereites_Hugin_sagt_es_statt_still_zu_wechseln() => OnUiAsync(async () =>
    {
        var service = Pairs();
        await using var vm = new MergeViewModel(service, new MergeStart([1, 2, 3], RecomputeOf: 9, Tool: MergeTool.Hugin));
        await vm.LoadAsync();
        await WaitUntilAsync(() => vm.Preview is not null, "Vorschau");
        vm.UseHugin.Should().BeFalse();
        vm.Notes.Should().Contain(n => n.Text.StartsWith("Dieses Panorama wurde mit Hugin gerechnet", StringComparison.Ordinal), "W13");
    });

    // ---- W2 / W4: OneDrive beim Wechsel der Quelle --------------------------------------------------------------------------

    [Fact]
    public Task Wechsel_der_Quelle_fragt_bei_OneDrive_neu_und_Abbrechen_laesst_alles_wie_es_war() => OnUiAsync(async () =>
    {
        var service = Pairs();
        service.OnlineOnlyFor = choice => choice == MergeSourceChoice.Jpeg ? 0 : 3; // RAW nur in OneDrive
        var dialogs = new MergeUiTests.ChoosingDialogs { Answer = DialogChoice.Primary };
        var closed = 0;
        await using var vm = new MergeViewModel(service, new MergeStart([1, 2, 3]) with { Options = new MergeOptions(Source: MergeSourceChoice.Jpeg) }, dialogs);
        vm.CloseRequested += (_, _) => closed++;
        await vm.LoadAsync();
        await WaitUntilAsync(() => vm.Preview is not null, "Vorschau aus JPEG");
        dialogs.Asked.Should().BeEmpty("JPEG liegt lokal");
        var preview = vm.Preview;

        // RAW: gefragt — „Abbrechen“ (Esc) schließt das Fenster nicht, die Quelle springt zurück, nichts gemerkt
        dialogs.Answer = DialogChoice.None;
        vm.IsSourceRaw = true;
        await WaitUntilAsync(() => dialogs.Asked.Count == 1 && vm.IsSourceJpeg, "zurück auf JPEG");
        closed.Should().Be(0, "W2: ein Wechsel schließt das Fenster nie");
        vm.Preview.Should().BeSameAs(preview, "Vorschau bleibt");
        vm.Sources.Select(s => s.FileId).Should().Equal(1, 2, 3);
        service.Remembered.Should().BeEmpty();
        service.Sessions.Should().HaveCount(1);

        // RAW mit Zustimmung
        dialogs.Answer = DialogChoice.Primary;
        vm.IsSourceRaw = true;
        await WaitUntilAsync(() => service.Sessions.Count == 2 && vm.Preview is not null && !vm.IsComputing, "neue Sitzung aus RAW");
        service.Sessions[^1].Request.AllowOnlineOnlyDownload.Should().BeTrue();
        service.Remembered.Should().ContainSingle().Which.Source.Should().Be(MergeSourceChoice.Raw);

        // W4: zurück auf JPEG (lokal) und wieder RAW — die frühere Zustimmung gilt nicht weiter, es wird neu gefragt
        vm.IsSourceJpeg = true;
        await WaitUntilAsync(() => service.Sessions.Count == 3 && vm.Preview is not null && !vm.IsComputing, "JPEG");
        service.Sessions[^1].Request.AllowOnlineOnlyDownload.Should().BeFalse("JPEG braucht keinen Download");
        dialogs.Answer = DialogChoice.Secondary; // „Ohne diese Fotos“
        vm.IsSourceRaw = true;
        await WaitUntilAsync(() => dialogs.Asked.Count == 3 && service.Sessions.Count == 4 && !vm.IsComputing, "wieder gefragt");
        service.Sessions[^1].Request.AllowOnlineOnlyDownload.Should().BeFalse("ohne Zustimmung wird nichts geladen");
        vm.Notes.Should().Contain(n => n.Text.Contains("bleiben draußen", StringComparison.Ordinal));
    });

    // ---- W7 / W11: überholte bzw. gescheiterte Wahl, Optionen während des Wechsels -------------------------------------------

    [Fact]
    public Task Ueberholte_Wahl_merkt_sich_nichts_und_eine_gescheiterte_springt_auf_die_angewandte_Quelle() => OnUiAsync(async () =>
    {
        var service = Pairs();
        var rawGate = new TaskCompletionSource();
        service.AnalyzeGate = choice => choice == MergeSourceChoice.Raw ? rawGate.Task : Task.CompletedTask;
        await using var vm = new MergeViewModel(service, new MergeStart([1, 2, 3]) with { Options = new MergeOptions(Source: MergeSourceChoice.Jpeg) });
        await vm.LoadAsync();
        await WaitUntilAsync(() => vm.Preview is not null, "Vorschau aus JPEG");
        vm.CanRecompute.Should().BeFalse();

        // RAW angefordert (Analyse hängt), währenddessen Optionen geändert und dann Automatisch gewählt
        vm.IsSourceRaw = true;
        await WaitUntilAsync(() => service.AnalyzedWith.Count == 2, "Analyse RAW läuft");
        vm.CanRecompute.Should().BeFalse("W11: während des Wechsels kein „Vorschau rechnen“");
        vm.ColorBoost = 140;
        await Task.Delay(80);
        service.Sessions[0].Updates.Should().BeEmpty("W11: keine Neuausrichtung der alten Sitzung mit der neuen Quelle");
        vm.IsSourceAuto = true;
        await WaitUntilAsync(() => service.Sessions.Count == 2 && vm.Preview is not null && !vm.IsComputing, "Automatisch angewandt");
        rawGate.SetResult();
        await Task.Delay(100);
        service.Remembered.Select(r => r.Source).Should().Equal(MergeSourceChoice.Auto); // W7: die überholte RAW-Analyse merkt sich nichts
        vm.IsSourceAuto.Should().BeTrue();
        service.Sessions[^1].Request.Options!.ColorBoost.Should().Be(140, "die neue Sitzung rechnet mit den inzwischen geänderten Optionen");

        // eine gescheiterte Wahl springt auf die zuletzt angewandte Quelle (Automatisch), nicht auf eine nie angewandte
        service.AnalyzeFailsFor = MergeSourceChoice.Jpeg;
        vm.IsSourceJpeg = true;
        await WaitUntilAsync(() => vm.IsSourceAuto && service.AnalyzedWith.Count(c => c == MergeSourceChoice.Jpeg) == 2, "zurück auf Automatisch");
        vm.Notes.Should().Contain(n => n.Text.StartsWith("Quelle nicht gewechselt", StringComparison.Ordinal));
    });

    // ---- W3 / W6: Größen ---------------------------------------------------------------------------------------------------

    private static MergeSizeEstimate Size(MergeSize size, int w, int h, double scale = 1, bool feasible = true, string? reason = null)
        => new(size, w, h, scale, feasible, reason is null ? null : new MergeNote("size-reduced:memory", reason), 4_000_000_000, (long)(w * (double)h * 0.25), false);

    [Fact]
    public Task Voll_bleibt_waehlbar_mit_Verkleinerung_und_eine_neue_Sitzung_laesst_die_Groessen_stehen() => OnUiAsync(async () =>
    {
        var service = Pairs();
        service.SizesFor = _ =>
        [
            Size(MergeSize.Full, 18_900, 4_270, 0.7, feasible: false, reason: "Größte passende Größe: 70 % — volle Auflösung 27 000 × 6 100 px geht nicht, weil der Arbeitsspeicher reicht dafür nicht."),
            Size(MergeSize.K16, 16_384, 3_700, 0.6),
            Size(MergeSize.K8, 8_192, 1_850, 0.3),
        ];
        await using var vm = new MergeViewModel(service, new MergeStart([1, 2, 3]));
        await vm.LoadAsync();
        await WaitUntilAsync(() => vm.Preview is not null && vm.Sizes.Count == 3, "Größen");

        var full = vm.Sizes.Single(s => s.Size == MergeSize.Full);
        full.IsAvailable.Should().BeTrue("W6: wie Stufe 1 — der Hilfsprozess nimmt die größte passende Stufe");
        full.IsSelected.Should().BeTrue("nicht still auf 16K");
        full.Detail.Should().StartWith("wird auf 70 % verkleinert");
        vm.SelectedSize.Should().Be(MergeSize.Full);

        // W3: neue Sitzung (Quelle gewechselt), währenddessen TIFF — die Größen bleiben, keine leere Liste, kein „0 × 0“
        service.HoldPreview = true;
        vm.IsSourceJpeg = true;
        await WaitUntilAsync(() => service.Sessions.Count == 2 && service.Sessions[1].PreviewWaiting, "neue Sitzung rechnet");
        vm.IsFormatTiff = true;
        vm.Sizes.Should().HaveCount(3);
        vm.Sizes.Should().NotContain(s => s.Detail.Contains("0 × 0", StringComparison.Ordinal));
        service.Sessions[1].ReleasePreview();
        await WaitUntilAsync(() => vm.Preview is not null && !vm.IsComputing, "Vorschau");
        vm.Sizes.Single(s => s.Size == MergeSize.K8).IsSelected = true;
        await WaitUntilAsync(() => service.Remembered.Any(r => r.Size == MergeSize.K8), "8K gemerkt");
        vm.SelectedSize.Should().Be(MergeSize.K8);
    });

    // ---- W14: „Nur verschieben“ mit Hugin --------------------------------------------------------------------------------

    [Fact]
    public Task Nur_verschieben_mit_Hugin_wird_Automatisch_mit_Hinweis() => OnUiAsync(async () =>
    {
        var service = Pairs();
        service.Hugin = Ready;
        service.Settings = MergeSettings.Default with { Tool = MergeTool.Hugin };
        await using var vm = new MergeViewModel(service, new MergeStart([1, 2, 3]) with { Options = new MergeOptions(PanoramaProjection.ShiftOnly) });
        await vm.LoadAsync();
        await WaitUntilAsync(() => vm.Preview is not null, "Vorschau");
        vm.SelectedProjection.Should().Be(PanoramaProjection.Auto);
        vm.Notes.Should().Contain(n => n.Text.Contains("„Automatisch“", StringComparison.Ordinal));
    });

    [Fact]
    public async Task Stapel_mit_Hugin_bietet_Nur_verschieben_nicht_an()
    {
        var plan = new SeriesBatchPlan(3,
        [
            new SeriesBatchGroup(MergeMethod.Panorama, PanoramaProjection.ShiftOnly, 1, [1]),
            new SeriesBatchGroup(MergeMethod.Panorama, PanoramaProjection.Cylindrical, 2, [2, 3]),
        ], 30, 0, 0, SuggestBackground: false, TimeSpan.FromMinutes(5), Tool: MergeTool.Hugin, ToolName: "Hugin 2026.0.0");
        var vm = new SeriesBatchDialogViewModel(new FakeBatchMerge(plan), [1, 2, 3]);
        await vm.LoadAsync();
        vm.Groups.Should().OnlyContain(g => g.Choices.All(c => c.Projection != PanoramaProjection.ShiftOnly), "W14: mit Hugin nicht wählbar");
        vm.Groups[0].Selected!.Projection.Should().Be(PanoramaProjection.Auto);
        vm.Groups[0].Selected!.Label.Should().Contain("mit Hugin nicht möglich");

        var own = new SeriesBatchDialogViewModel(new FakeBatchMerge(plan with { Tool = MergeTool.Lumora }), [1, 2, 3]);
        await own.LoadAsync();
        own.Groups[0].Selected!.Projection.Should().Be(PanoramaProjection.ShiftOnly, "eigene Kette: wie vorgeschlagen");
    }

    // ---- W8 / W12 / W15 / W19: beim Aktivieren --------------------------------------------------------------------------

    [Fact]
    public Task Beim_Aktivieren_Hugin_und_LaMa_neu_pruefen_aber_nie_mitten_im_Speichern_umstellen() => OnUiAsync(async () =>
    {
        var service = Pairs();
        service.Hugin = Ready;
        service.Settings = MergeSettings.Default with { Tool = MergeTool.Hugin };
        await using var vm = new MergeViewModel(service, new MergeStart([1, 2, 3]));
        await vm.LoadAsync();
        await WaitUntilAsync(() => vm.Preview is not null, "Vorschau");
        vm.UseHugin.Should().BeTrue();
        vm.InpaintReady.Should().BeFalse();

        // W15: LaMa inzwischen geladen → nach Aktivieren wählbar
        service.InpaintReady = true;
        await vm.RefreshHuginAsync();
        vm.InpaintReady.Should().BeTrue();

        // W12: Hugin während des Speicherns entfernt → das Werkzeug bleibt
        service.HoldSave = true;
        var save = vm.SaveCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => vm.Phase == MergePhase.Saving, "Speichern läuft");
        service.Hugin = new HuginStatus(HuginState.NotInstalled, null, MergeTexts.HuginNotInstalled);
        await vm.RefreshHuginAsync();
        vm.Tool.Should().Be(MergeTool.Hugin, "beim Speichern nicht umstellen");
        service.Sessions[^1].ReleaseSave();
        await save;
        vm.Phase.Should().Be(MergePhase.Done);
    });

    [Fact]
    public Task Hugin_entfernt_vor_dem_Speichern_zurueck_zur_eigenen_Kette() => OnUiAsync(async () =>
    {
        // W19: der Rückweg (Hugin entfernt → eigene Kette, neue Sitzung) war ungetestet
        var service = Pairs();
        service.Hugin = Ready;
        service.Settings = MergeSettings.Default with { Tool = MergeTool.Hugin };
        await using var vm = new MergeViewModel(service, new MergeStart([1, 2, 3]));
        await vm.LoadAsync();
        await WaitUntilAsync(() => vm.Preview is not null, "Vorschau");
        service.Hugin = new HuginStatus(HuginState.NotInstalled, null, MergeTexts.HuginNotInstalled);
        await vm.RefreshHuginAsync();
        vm.UseHugin.Should().BeFalse();
        await WaitUntilAsync(() => service.Sessions.Count == 2 && !vm.IsComputing, "neue Sitzung");
        service.Sessions[^1].Request.Tool.Should().Be(MergeTool.Lumora);
        vm.CanUseHugin.Should().BeFalse();
        vm.ShowHuginLink.Should().BeTrue();
    });

    // ---- W16 / W5: Einstellungen -----------------------------------------------------------------------------------------

    [Fact]
    public Task Einstellungen_Beispiel_mit_Endung_und_Hugin_neu_pruefen_ohne_die_Einstellungen_zu_laden() => OnUiAsync(async () =>
    {
        var service = Pairs();
        using var vm = new MergeSettingsViewModel(service);
        await vm.RefreshAsync();
        await WaitUntilAsync(() => vm.HuginReady is not null, "Hugin geprüft");
        vm.FileNameExample.Should().EndWith(".jpg");
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        vm.FormatTiff = true;
        vm.FileNameExample.Should().EndWith(".tif", "W16");
        changed.Should().Contain(nameof(MergeSettingsViewModel.FileNameExample));

        vm.HuginReady.Should().BeFalse();
        service.Hugin = Ready;
        await vm.RefreshPackagesAsync();
        vm.HuginReady.Should().BeTrue("W5: zurück aus Modelle & Daten");
    });

    // ---- W22: Leseweg nach dem Wechsel -------------------------------------------------------------------------------------

    [Fact]
    public Task Nach_dem_Wechsel_auf_JPEG_verschwinden_DNG_und_16_bit_Angaben() => OnUiAsync(async () =>
    {
        var service = Pairs();
        service.ReportsFor = choice => choice == MergeSourceChoice.Jpeg
            ? [new(1, MergeSourceDecode.Standard, 8, 4000, 3000, null), new(2, MergeSourceDecode.Standard, 8, 4000, 3000, null), new(3, MergeSourceDecode.Standard, 8, 4000, 3000, null)]
            : [new(11, MergeSourceDecode.Dng16, 16, 5472, 3648, null), new(12, MergeSourceDecode.Dng16, 16, 5472, 3648, null), new(13, MergeSourceDecode.Dng16, 16, 5472, 3648, null)];
        service.BitsFor = choice => choice == MergeSourceChoice.Jpeg ? 8 : 16;
        await using var vm = new MergeViewModel(service, new MergeStart([1, 2, 3]));
        await vm.LoadAsync();
        await WaitUntilAsync(() => vm.Preview is not null, "Vorschau aus RAW");
        vm.ResolvedRaw.Should().BeTrue();
        vm.StageLabel.Should().EndWith("speichert mit 16 bit (RAW)");
        vm.SourceHints.Should().Contain(h => h.StartsWith("Gelesen: 3 × DNG", StringComparison.Ordinal));

        vm.IsSourceJpeg = true;
        await WaitUntilAsync(() => service.Sessions.Count == 2 && vm.Preview is not null && !vm.IsComputing, "JPEG");
        vm.ResolvedRaw.Should().BeFalse();
        vm.StageLabel.Should().NotContain("16 bit");
        vm.SourceHints.Should().NotContain(h => h.Contains("DNG", StringComparison.Ordinal));
        vm.SourceHints.Should().Contain(h => h.StartsWith("Gelesen: 3 × ", StringComparison.Ordinal));
    });
}
