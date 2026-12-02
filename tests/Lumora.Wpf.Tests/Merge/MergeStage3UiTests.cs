using System.Diagnostics;
using System.IO;
using System.Windows;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Protocol;
using Lumora.Merge;
using Lumora.Wpf.Tests.Fixtures;
using Lumora.Wpf.Tests.Shell;
using Wpf.Ui.Appearance;

namespace Lumora.Wpf.Tests.Merge;

/// <summary>
/// Oberfläche von „Zusammenfügen“, Stufe 3 Teil B (ADR-0078 Nachtrag 0.5.57): Quelle Automatisch/JPEG/RAW mit Satz und Hinweisen (ein Wechsel
/// analysiert neu und startet eine neue Vorschau-Sitzung), Ausgabe JPEG/TIFF 16 bit, Größe Voll/16K/8K mit ausgegrautem Nicht-Machbarem, Lücken
/// mit LaMa nur mit Modell, gemerkte Wahl, Fertig-Ansicht mit Format, Bit und Quelle, Einstellungen mit Vorauswahl und Raw-Bilderweiterung —
/// gegen den Fake-Dienst aus <see cref="MergeUiTests"/>.
/// </summary>
[Collection(UiTestCollection.Name)]
public sealed class MergeStage3UiTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly string _root = TestImages.CreateTempDirectory();

    public MergeStage3UiTests()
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

    private static readonly DateTime Start = new(2025, 6, 14, 10, 42, 5);

    /// <summary>Foto <paramref name="photo"/> (1, 2, 3) als JPEG (Id = photo) bzw. als DNG (Id = 10 + photo) mit Geschwister-Angaben.</summary>
    private static MergeSourceInfo Photo(int photo, bool raw, MergeSourceDecode decode = MergeSourceDecode.Dng16, MergeSourceState state = MergeSourceState.Usable, string? reason = null)
        => raw
            ? new MergeSourceInfo(10 + photo, photo - 1, $"DJI_{photo:0000}.DNG", Start.AddSeconds(photo * 2), "Drohne", 960, 640, 20_000_000, state, Decode: decode,
                RawFileId: 10 + photo, JpegFileId: photo, RawReason: reason)
            : new MergeSourceInfo(photo, photo - 1, $"DJI_{photo:0000}.JPG", Start.AddSeconds(photo * 2), "Drohne", 4000, 3000, 6_000_000, state,
                RawFileId: 10 + photo, JpegFileId: photo);

    private static MergeUiTests.FakeMergeService RawAndJpegService(string root) => new(root)
    {
        SourcesFor = choice => choice == MergeSourceChoice.Jpeg ? [Photo(1, false), Photo(2, false), Photo(3, false)] : [Photo(1, true), Photo(2, true), Photo(3, true)],
        SummaryFor = choice => new MergeSourceSummary(choice, choice == MergeSourceChoice.Jpeg ? MergeSourceChoice.Jpeg : MergeSourceChoice.Raw, 3, 3, 3, 3,
            choice switch
            {
                MergeSourceChoice.Jpeg => new MergeNote("source:jpeg", "JPEG gewählt: die JPEG-Fassungen werden verwendet."),
                MergeSourceChoice.Raw => new MergeNote("source:raw", "RAW gewählt: 3 von 3 Fotos als RAW, die übrigen als JPEG."),
                _ => new MergeNote("source:auto-raw", "Automatisch: RAW — alle 3 Fotos haben ein unterstütztes DNG (16 bit)."),
            }),
        AnalysisNotes = [new MergeNote("raw-dng:3", "3 Foto(s) als DNG mit eigener 16-bit-Entwicklung (gemeinsamer Weißabgleich und Belichtung der Serie).")],
        Reports = [new(11, MergeSourceDecode.Dng16, 16, 5472, 3648, null), new(12, MergeSourceDecode.Dng16, 16, 5472, 3648, null), new(13, MergeSourceDecode.Dng16, 16, 5472, 3648, null)],
        Bits = 16,
    };

    private static MergeSizeEstimate SizeOf(MergeSize size, int w, int h, bool feasible = true, string? reason = null, bool same = false)
        => new(size, w, h, 1, feasible, reason is null ? null : new MergeNote("size-reduced:memory", reason), 4_000_000_000, (long)(w * (double)h * 0.25), same);

    // ---- Quelle ----------------------------------------------------------------------------------------------------------

    [Fact]
    public Task Quelle_Automatisch_rechnet_aus_RAW_und_ein_Wechsel_analysiert_neu_und_startet_eine_neue_Sitzung() => OnUiAsync(async () =>
    {
        var service = RawAndJpegService(_root);
        await using var vm = new MergeViewModel(service, new MergeStart([1, 2, 3]));
        await vm.LoadAsync();
        await WaitUntilAsync(() => vm.Preview is not null, "Vorschau aus RAW");

        service.AnalyzedWith.Should().Equal(MergeSourceChoice.Auto);
        vm.IsSourceAuto.Should().BeTrue();
        vm.SourceChoiceMatters.Should().BeTrue("jedes Foto hat JPEG und RAW");
        vm.SourceSentence.Should().StartWith("Automatisch: RAW");
        vm.SourceHints.Should().Contain(h => h.StartsWith("Gelesen: 3 × DNG · eigene 16-bit-Entwicklung", StringComparison.Ordinal));
        vm.SourceHints.Should().Contain(h => h.StartsWith("3 Foto(s) als DNG", StringComparison.Ordinal), "die Hinweise der Analyse stehen unter „Quelle“");
        vm.Notes.Should().NotContain(n => n.Text.StartsWith("3 Foto(s) als DNG", StringComparison.Ordinal), "nicht doppelt über der Bühne");
        vm.Sources.Select(s => s.FileId).Should().Equal(11, 12, 13);
        vm.Sources.Should().OnlyContain(s => s.Mark == "DNG 16 bit");
        vm.StageLabel.Should().EndWith("speichert mit 16 bit (RAW)");
        service.Sessions[0].Request.FileIds.Should().Equal(11, 12, 13);
        service.Sessions[0].Request.Options!.Source.Should().Be(MergeSourceChoice.Auto);

        vm.Sources[1].IsChecked = false; // ein Foto abwählen — der Haken bleibt je Foto über den Wechsel
        await WaitUntilAsync(() => service.Sessions.Count == 2 && vm.Preview is not null && !vm.IsComputing, "neu ausgerichtet ohne Foto 2");
        vm.IsSourceJpeg = true;
        await WaitUntilAsync(() => service.Sessions.Count == 3 && vm.Preview is not null && !vm.IsComputing, "neue Sitzung mit JPEG");

        service.AnalyzedWith.Should().Equal(MergeSourceChoice.Auto, MergeSourceChoice.Jpeg);
        service.Remembered.Should().ContainSingle().Which.Should().Be((MergeSourceChoice.Jpeg, (MergeOutputFormat?)null, (MergeSize?)null), "nur die Quelle gemerkt");
        vm.Sources.Select(s => s.FileId).Should().Equal(1, 2, 3);
        vm.Sources.Select(s => s.IsChecked).Should().Equal(true, false, true);
        service.Sessions[2].Request.FileIds.Should().Equal(1, 3);
        service.Sessions[2].Request.Options!.Source.Should().Be(MergeSourceChoice.Jpeg);
        vm.SourceSentence.Should().StartWith("JPEG gewählt");
        vm.SaveCommand.CanExecute(null).Should().BeTrue("die neue Vorschau passt zur Wahl");
    });

    [Fact]
    public Task Quelle_ohne_Wahl_ist_gesperrt_und_nennt_Raw_Bilderweiterung_und_nicht_lesbare_DNG_mit_Grund() => OnUiAsync(async () =>
    {
        var service = new MergeUiTests.FakeMergeService(_root)
        {
            Sources = [Photo(1, true), Photo(2, true, MergeSourceDecode.RawCodec8, reason: "compression:7"), Photo(3, true, MergeSourceDecode.RawCodec8, MergeSourceState.Raw, "linear-raw")],
            SummaryFor = choice => new MergeSourceSummary(choice, MergeSourceChoice.Raw, 3, 2, 1, 0,
                new MergeNote("source:raw-only-mixed", "Nur RAW: 1 von 3 als DNG (16 bit), die übrigen über die Raw-Bilderweiterung (8 bit).")),
        };
        await using var vm = new MergeViewModel(service, new MergeStart([11, 12, 13]));
        await vm.LoadAsync();

        vm.SourceChoiceMatters.Should().BeFalse("ohne JPEG-Fassung gibt es nichts zu wählen");
        vm.SourceSentence.Should().StartWith("Nur RAW");
        vm.SourceHints.Should().Contain(h => h.Contains("Raw-Bilderweiterung (8 bit): verlustfrei JPEG-komprimiert", StringComparison.Ordinal));
        vm.SourceHints.Should().Contain(h => h.Contains("RAW nicht lesbar: schon entmosaikt", StringComparison.Ordinal));
        vm.Sources.Single(s => s.FileId == 13).IsUsable.Should().BeFalse();
        vm.Sources.Single(s => s.FileId == 12).Mark.Should().Be("RAW 8 bit");
    });

    // ---- Ausgabe und Größe -----------------------------------------------------------------------------------------------

    [Fact]
    public Task Groesse_Voll_16K_8K_Voll_bleibt_mit_Grund_waehlbar_und_merkt_die_Wahl() => OnUiAsync(async () =>
    {
        // bis 0.5.58 war „Voll“ ausgegraut, wenn es nicht ganz geht — entschieden in 0.5.59 (W6): wie Stufe 1 wählbar mit „wird auf n %
        // verkleinert“ und Grund, nicht still 16K/8K
        var service = RawAndJpegService(_root);
        service.SizesFor = format =>
        [
            SizeOf(MergeSize.Full, 27_182, 6_172, feasible: false, reason: "Größte passende Größe: 70 % — volle Auflösung 27.182 × 6.172 px (≈ 9,1 GB) geht nicht, weil der Arbeitsspeicher dafür nicht reicht."),
            SizeOf(MergeSize.K16, 16_384, 3_720),
            SizeOf(MergeSize.K8, 8_192, 1_860),
        ];
        await using var vm = new MergeViewModel(service, new MergeStart([1, 2, 3]));
        await vm.LoadAsync();
        await WaitUntilAsync(() => vm.Preview is not null && vm.Sizes.Count == 3);

        var full = vm.Sizes.Single(s => s.Size == MergeSize.Full);
        full.IsAvailable.Should().BeTrue();
        full.Detail.Should().StartWith("wird auf").And.Contain("Größte passende Größe: 70 %").And.Contain("27.182 × 6.172");
        vm.Sizes.Single(s => s.IsSelected).Size.Should().Be(MergeSize.Full, "nicht still auf 16K");

        vm.Sizes.Single(s => s.Size == MergeSize.K16).IsSelected = true;
        vm.EstimateText.Should().Contain("16.384 × 3.720");

        vm.Sizes.Single(s => s.Size == MergeSize.K8).IsSelected = true;
        vm.Sizes.Where(s => s.IsSelected).Select(s => s.Size).Should().Equal(MergeSize.K8);
        vm.EstimateText.Should().Contain("8.192 × 1.860");
        service.Remembered.Should().Contain((null, null, MergeSize.K8));

        await vm.SaveCommand.ExecuteAsync(null);
        service.Sessions[^1].SaveOptions.Single().Size.Should().Be(MergeSize.K8);
    });

    [Fact]
    public Task Groesse_16K_ueber_einem_kleineren_Panorama_ist_die_volle_Aufloesung_nicht_8K() => OnUiAsync(async () =>
    {
        var service = RawAndJpegService(_root);
        service.Settings = MergeSettings.Default with { Size = MergeSize.K16 };
        service.SizesFor = format => [SizeOf(MergeSize.Full, 12_000, 3_000), SizeOf(MergeSize.K16, 12_000, 3_000, same: true), SizeOf(MergeSize.K8, 8_192, 2_048)];
        await using var vm = new MergeViewModel(service, new MergeStart([1, 2, 3]));
        await vm.LoadAsync();
        await WaitUntilAsync(() => vm.Preview is not null && vm.Sizes.Count == 3);

        vm.Sizes.Single(s => s.IsSelected).Size.Should().Be(MergeSize.Full, "16K begrenzt nur — ein kleineres Panorama bleibt in voller Größe");
        service.Remembered.Should().BeEmpty();
    });

    [Fact]
    public Task TIFF_aendert_Endung_und_Schaetzung_und_die_Fertig_Ansicht_nennt_Format_Bit_und_Quelle() => OnUiAsync(async () =>
    {
        var service = RawAndJpegService(_root);
        service.SizesFor = format => [SizeOf(MergeSize.Full, 9_000, 2_000), SizeOf(MergeSize.K16, 9_000, 2_000, same: true), SizeOf(MergeSize.K8, 8_192, 1_820)];
        await using var vm = new MergeViewModel(service, new MergeStart([1, 2, 3]));
        await vm.LoadAsync();
        await WaitUntilAsync(() => vm.Preview is not null);
        vm.TargetName.Should().Be("DJI_0001_panorama.jpg");
        vm.Sizes.Single(s => s.Size == MergeSize.K16).Should().Match<MergeSizeItem>(s => !s.IsAvailable && s.Detail.StartsWith("wie die volle Auflösung", StringComparison.Ordinal));

        vm.IsFormatTiff = true;

        vm.TargetName.Should().Be("DJI_0001_panorama.tif");
        vm.EstimateText.Should().Contain("TIFF 16 bit");
        vm.EstimateDetail.Should().Contain("Rechenkette 16 bit");
        service.Sessions[^1].Estimates.Should().Contain((MergeOutputFormat.Tiff16, MergeSize.Full));
        service.Remembered.Should().Contain((null, MergeOutputFormat.Tiff16, null));

        await vm.SaveCommand.ExecuteAsync(null);
        var options = service.Sessions[^1].SaveOptions.Single();
        options.Format.Should().Be(MergeOutputFormat.Tiff16);
        options.Options!.Source.Should().Be(MergeSourceChoice.Auto);
        vm.SaveSubtitle.Should().Contain("TIFF 16 bit aus RAW");
        vm.IsDone.Should().BeTrue();
        vm.DoneRows.Should().Contain(r => r.Label == "Format" && r.Value == "TIFF · 16 bit");
        vm.DoneRows.Should().Contain(r => r.Label == "Quelle" && r.Value == "RAW · 3 × DNG · eigene 16-bit-Entwicklung");
    });

    [Fact]
    public Task Luecken_mit_LaMa_nur_mit_geladenem_Modell() => OnUiAsync(async () =>
    {
        var without = RawAndJpegService(_root);
        await using (var vm = new MergeViewModel(without, new MergeStart([1, 2, 3])))
        {
            await vm.LoadAsync();
            await WaitUntilAsync(() => vm.Preview is not null);
            vm.CanUseInpaint.Should().BeFalse();
            vm.InpaintHint.Should().Be(MergeTexts.InpaintModelMissing);
            await vm.SaveCommand.ExecuteAsync(null);
            without.Sessions[^1].SaveOptions.Single().UseInpaintModel.Should().BeFalse();
        }

        var with = RawAndJpegService(_root);
        with.InpaintReady = true;
        await using (var vm = new MergeViewModel(with, new MergeStart([1, 2, 3])))
        {
            await vm.LoadAsync();
            await WaitUntilAsync(() => vm.Preview is not null && vm.InpaintReady);
            vm.CanUseInpaint.Should().BeTrue();
            vm.UseInpaint.Should().BeTrue("Standard an, wenn das Modell da ist");
            vm.FillsGaps.Should().BeFalse("„Gerade Kanten“ füllt nichts");
            vm.IsCropFill = true;
            vm.FillsGaps.Should().BeTrue();
            await WaitUntilAsync(() => vm.SaveCommand.CanExecute(null), "Vorschau mit „Lücken füllen“");
            await vm.SaveCommand.ExecuteAsync(null);
            with.Sessions[^1].SaveOptions.Single().UseInpaintModel.Should().BeTrue();
        }
    });

    [Fact]
    public Task Neu_berechnen_uebernimmt_Format_und_Groesse_aus_dem_Rezept() => OnUiAsync(async () =>
    {
        var service = RawAndJpegService(_root);
        service.SizesFor = format => [SizeOf(MergeSize.Full, 30_000, 6_000), SizeOf(MergeSize.K16, 16_384, 3_277), SizeOf(MergeSize.K8, 8_192, 1_638)];
        await using var vm = new MergeViewModel(service, new MergeStart([11, 12, 13], Options: new MergeOptions(Source: MergeSourceChoice.Raw), Format: MergeOutputFormat.Tiff16, Size: MergeSize.K8));
        await vm.LoadAsync();
        await WaitUntilAsync(() => vm.Preview is not null && vm.Sizes.Count == 3);

        vm.IsSourceRaw.Should().BeTrue();
        vm.IsFormatTiff.Should().BeTrue();
        vm.Sizes.Single(s => s.IsSelected).Size.Should().Be(MergeSize.K8);
        service.Remembered.Should().BeEmpty("die Werte aus dem Rezept sind keine neue Wahl");
    });

    [Fact]
    public Task Fenster_mit_Quelle_Ausgabe_Groesse_hell_und_dunkel_ohne_Binding_Fehler() => OnUiAsync(async () =>
    {
        var service = RawAndJpegService(_root);
        service.SizesFor = format => [SizeOf(MergeSize.Full, 27_182, 6_172, false, "zu groß"), SizeOf(MergeSize.K16, 16_384, 3_720), SizeOf(MergeSize.K8, 8_192, 1_860)];
        using var errors = new MergeUiTests.BindingErrors();
        var vm = new MergeViewModel(service, new MergeStart([1, 2, 3]));
        var window = new MergeWindow(vm) { ShowActivated = false, Left = -20000, WindowStartupLocation = WindowStartupLocation.Manual };
        window.Show();
        try
        {
            await WaitUntilAsync(() => vm.Preview is not null && vm.Sizes.Count == 3);
            foreach (var theme in new[] { ApplicationTheme.Light, ApplicationTheme.Dark })
            {
                ApplicationThemeManager.Apply(theme);
                vm.IsFormatTiff = theme == ApplicationTheme.Dark;
                window.UpdateLayout();
            }

            errors.Messages.Should().BeEmpty();
        }
        finally
        {
            window.Close();
            ApplicationThemeManager.Apply(ApplicationTheme.Dark);
        }
    });

    // ---- Einstellungen ---------------------------------------------------------------------------------------------------

    [Fact]
    public Task Einstellungen_Vorauswahl_Quelle_Format_Groesse_bleibt_beim_Speichern_und_Raw_Bilderweiterung_hat_Zustand() => OnUiAsync(async () =>
    {
        var service = new MergeUiTests.FakeMergeService(_root)
        {
            Settings = MergeSettings.Default with { Source = MergeSourceChoice.Raw, Format = MergeOutputFormat.Tiff16, Size = MergeSize.K8, JpegQuality = 88 },
            Availability = new MergeAvailability(true, null, "4.13", RawCodec: true, RawCodecVersion: "2.5.1"),
        };
        using var vm = new MergeSettingsViewModel(service);
        await vm.RefreshAsync();
        await WaitUntilAsync(() => vm.RawCodecState != "wird geprüft…");

        vm.SourceRaw.Should().BeTrue();
        vm.FormatTiff.Should().BeTrue();
        vm.SizeK8.Should().BeTrue();
        vm.RawCodecState.Should().Be("vorhanden");
        vm.RawCodecDetail.Should().StartWith("Version 2.5.1");

        // eine andere Einstellung speichern darf die Vorauswahl nicht zurücksetzen (sonst stünde sie wieder auf Automatisch/JPEG/Voll)
        vm.DroneFolderOneUp = true;
        await WaitUntilAsync(() => service.Saved.Count > 0);
        service.Saved[^1].Should().Match<MergeSettings>(s => s.Source == MergeSourceChoice.Raw && s.Format == MergeOutputFormat.Tiff16 && s.Size == MergeSize.K8 && s.JpegQuality == 88);

        vm.SizeK16 = true;
        vm.SourceAuto = true;
        await WaitUntilAsync(() => service.Saved[^1] is { Size: MergeSize.K16, Source: MergeSourceChoice.Auto });

        // das Fenster merkt inzwischen JPEG (nur dieser Schlüssel) — eine andere Änderung auf der Seite überschreibt das nicht
        await service.RememberChoicesAsync(null, MergeOutputFormat.Jpeg, null);
        var saves = service.Saved.Count;
        vm.CopyRating = false;
        await WaitUntilAsync(() => service.Saved.Count > saves);
        service.Saved[^1].Should().Match<MergeSettings>(s => s.Format == MergeOutputFormat.Jpeg && !s.CopyRating && s.Size == MergeSize.K16);
        saves = service.Saved.Count;
        vm.CopyCommonTags = false;
        await WaitUntilAsync(() => service.Saved.Count > saves);
        service.Saved[^1].Format.Should().Be(MergeOutputFormat.Jpeg, "auch beim nächsten Speichern der Seite");
        vm.FormatJpeg = true;
        vm.FormatTiff = true; // jetzt ändert die Seite selbst
        await WaitUntilAsync(() => service.Saved[^1].Format == MergeOutputFormat.Tiff16);

        vm.ApplyRawCodec(new MergeAvailability(true, null, "4.13", RawCodec: false));
        vm.RawCodecState.Should().Be("fehlt");
        vm.RawCodecDetail.Should().Contain("Microsoft Store");
        vm.ApplyRawCodec(new MergeAvailability(false, "fehlt", null));
        vm.RawCodecState.Should().Be("unbekannt");
    });

    // ---- Texte -----------------------------------------------------------------------------------------------------------

    [Fact]
    public void Texte_fuer_Rohformat_Gruende_Ergebnis_Quelle_und_Format()
    {
        MergeTexts.RawReason("compression:7").Should().StartWith("verlustfrei JPEG-komprimiert");
        MergeTexts.RawReason("bits:12").Should().Be("gepackte 12-bit-Daten");
        MergeTexts.RawReason("raw-format").Should().Be("anderes Rohformat (kein DNG)");
        MergeTexts.RawReason(null).Should().Be("Variante wird nicht unterstützt");

        var alignment = new AlignmentSpec { Cameras = [] };
        var dng = new MergeRecipe(1, MergeMethod.Panorama, new MergeOptions(), PanoramaProjection.Spherical360, MergeSphereForm.Band, [], alignment, 1, "Lumora 0.5.57",
            Development: new RawDevelopSpec { Neutral = [0.5, 1, 0.7] }, Format: MergeOutputFormat.Tiff16, RawSources: 26, Bits: 16);
        MergeTexts.ResultSource(dng).Should().Be("RAW · 26 Fotos als DNG, eigene 16-bit-Entwicklung");
        MergeTexts.ResultFormat(dng).Should().Be("TIFF · 16 bit");

        var codec = dng with { Development = null, Format = MergeOutputFormat.Jpeg, RawSources = 3, Bits = 8 };
        MergeTexts.ResultSource(codec).Should().Be("RAW · 3 Fotos über die Raw-Bilderweiterung (8 bit)");
        MergeTexts.ResultFormat(codec).Should().Be("JPEG · 8 bit");
        MergeTexts.ResultFormat(dng with { Format = MergeOutputFormat.Jpeg }).Should().Be("JPEG · 8 bit (gerechnet mit 16 bit)");
        MergeTexts.ResultSource(dng with { RawSources = 14, DngSources = 10 }).Should().Be("RAW · 10 DNG mit eigener 16-bit-Entwicklung, 4 über die Raw-Bilderweiterung (8 bit)", "gemischt nennt beide Lesewege");
        MergeTexts.ResultSource(dng with { DngSources = 26 }).Should().Be("RAW · 26 Fotos als DNG, eigene 16-bit-Entwicklung");

        // ältere Rezepte (Stufe 1/2): ohne die neuen Felder JPEG, 8 bit
        var old = MergeRecipe.FromJson(dng.ToJson().Replace("\"rawSources\":26,", string.Empty, StringComparison.Ordinal).Replace("\"bits\":16", "\"bits\":0", StringComparison.Ordinal));
        old.Should().NotBeNull();
        MergeTexts.ResultSource(old! with { Development = null, Format = MergeOutputFormat.Jpeg }).Should().Be("JPEG");
        MergeTexts.ResultSource(null).Should().Be("JPEG");
        MergeTexts.ResultFormat(null).Should().Be("JPEG · 8 bit");
    }
}
