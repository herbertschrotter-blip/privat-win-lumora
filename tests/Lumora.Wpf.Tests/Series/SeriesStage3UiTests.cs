using System.Diagnostics;
using System.IO;
using Lumora.Domain.Enums;
using Lumora.Gallery.Data;
using Lumora.Gallery.ViewModels;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Series;
using Lumora.PhotoMenu;
using Lumora.Services.Albums;
using Lumora.SeriesUi;
using Lumora.Wpf.Tests.Fixtures;
using Lumora.Wpf.Tests.PhotoMenu;
using Lumora.Wpf.Tests.Shell;

namespace Lumora.Wpf.Tests.Series;

/// <summary>
/// Serien-Oberfläche, Stufe 3 Teil B (ADR-0078 Nachtrag 0.5.57): Probe-Vorschau in der Serien-Leiste (nur Panoramen, auf Abruf, Zustand
/// rechnet / bereit / geht nicht über <see cref="ISeriesProbePreviewService.Changed"/>), Stapel-Dialog mit „aus RAW“, Format und Größe, Arten und
/// Zustand im intelligenten Album, Ergebnis als Titelkachel nur in der Kachel-Ansicht.
/// </summary>
[Collection(UiTestCollection.Name)]
public sealed class SeriesStage3UiTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly string _root = TestImages.CreateTempDirectory();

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

    // ---- Probe-Vorschau ----------------------------------------------------------------------------------------------

    [Fact]
    public Task Probe_Vorschau_nur_fuer_Panoramen_auf_Abruf_mit_Zustand_aus_dem_Dienst() => OnUiAsync(async () =>
    {
        var image = Path.Combine(_root, "probe.jpg");
        TestImages.SaveJpeg(image, TestImages.LeftRedRightBlue(240, 60));
        var service = new FakeSeriesService();
        service.Series[1] = FakeSeriesService.Summary(1);
        service.Series[2] = FakeSeriesService.Summary(2, SeriesKind.Burst, projection: null);
        var probe = new FakeProbe { Result = id => new SeriesProbe(id, SeriesProbeState.Ready, image, 240, 60, UsedThumbnails: 24, TotalPhotos: 26) };
        var vm = new GallerySeriesViewModel(service, new FakeSeriesHost(), probe: probe);

        await vm.OpenSeriesAsync(1);
        await WaitUntilAsync(() => vm.IsProbeReady, "Probe-Vorschau bereit");

        vm.ShowsProbe.Should().BeTrue();
        probe.Requested.Should().Equal(1);
        vm.ProbeImage!.PixelWidth.Should().Be(240);
        vm.ProbeText.Should().Be("Probe-Vorschau aus 24 von 26 Vorschaubildern — ungefähr, das Fenster rechnet genauer");

        // Zustand über das Ereignis (von einem anderen Thread): rechnet, dann geht nicht mit Grund
        probe.RunningIds.Add(1);
        await Task.Run(() => probe.Raise(new SeriesProbe(1, SeriesProbeState.Running)));
        await WaitUntilAsync(() => vm.IsProbeRunning, "rechnet");
        probe.RunningIds.Remove(1);
        await Task.Run(() => probe.Raise(new SeriesProbe(1, SeriesProbeState.Failed, ReasonCode: "thumbnails:3", Reason: "Zu wenige Vorschaubilder im Cache (3 von 26).")));
        await WaitUntilAsync(() => vm.IsProbeFailed, "geht nicht");
        vm.ProbeText.Should().Be("Probe-Vorschau geht nicht: Zu wenige Vorschaubilder im Cache (3 von 26).");
        vm.ProbeImage.Should().BeNull();
        vm.CanRetryProbe.Should().BeTrue();

        // fremde Serie im Ereignis ändert nichts
        await Task.Run(() => probe.Raise(new SeriesProbe(99, SeriesProbeState.Ready, image)));
        await Task.Delay(100);
        vm.IsProbeFailed.Should().BeTrue();

        await vm.RetryProbeCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => vm.IsProbeReady, "wieder bereit");
        probe.Requested.Should().Equal(1, 1);

        // Serienbild: (noch) kein Verfahren mit Probe-Vorschau
        await vm.OpenSeriesAsync(2);
        vm.ShowsProbe.Should().BeFalse();
        probe.Requested.Should().Equal(1, 1);

        await vm.OpenSeriesAsync(1);
        await WaitUntilAsync(() => vm.IsProbeReady);
        await vm.CloseSeriesCommand.ExecuteAsync(null);
        vm.ShowsProbe.Should().BeFalse();
        vm.ProbeImage.Should().BeNull();
    });

    [Fact]
    public Task Probe_Vorschau_fertig_im_Zwischenspeicher_rechnet_nicht_neu() => OnUiAsync(async () =>
    {
        var image = Path.Combine(_root, "cached.jpg");
        TestImages.SaveJpeg(image, TestImages.LeftRedRightBlue(120, 40));
        var service = new FakeSeriesService();
        service.Series[5] = FakeSeriesService.Summary(5);
        var probe = new FakeProbe { Cached = id => new SeriesProbe(id, SeriesProbeState.Ready, image, 120, 40, UsedThumbnails: 26, TotalPhotos: 26) };
        var vm = new GallerySeriesViewModel(service, new FakeSeriesHost(), probe: probe);

        await vm.OpenSeriesAsync(5);
        await WaitUntilAsync(() => vm.IsProbeReady);

        probe.Requested.Should().BeEmpty("fertig und passend — nur abgerufen, nicht gerechnet");
        vm.ProbeText.Should().Be("Probe-Vorschau aus den Vorschaubildern — ungefähr, das Fenster rechnet genauer");
    });

    [Fact]
    public Task Probe_Vorschau_fordert_selbst_neu_an_wenn_eine_abgebrochene_Rechnung_endet() => OnUiAsync(async () =>
    {
        // W9: A → B → A binnen einer Sekunde: der Dienst meldet für A noch „rechnet“ (abgebrochen, nicht beendet) — endet das mit „wartet“,
        // fordert die Leiste selbst neu an, statt „Probe-Vorschau wartet“ stehen zu lassen
        var image = Path.Combine(_root, "neu.jpg");
        TestImages.SaveJpeg(image, TestImages.LeftRedRightBlue(200, 50));
        var service = new FakeSeriesService();
        service.Series[1] = FakeSeriesService.Summary(1);
        var probe = new FakeProbe { Result = id => new SeriesProbe(id, SeriesProbeState.Ready, image, 200, 50, UsedThumbnails: 26, TotalPhotos: 26) };
        probe.RunningIds.Add(1);
        var vm = new GallerySeriesViewModel(service, new FakeSeriesHost(), probe: probe);

        await vm.OpenSeriesAsync(1);
        await WaitUntilAsync(() => vm.IsProbeRunning, "rechnet laut Dienst");
        probe.Requested.Should().BeEmpty();

        probe.RunningIds.Remove(1);
        await Task.Run(() => probe.Raise(new SeriesProbe(1, SeriesProbeState.None)));
        await WaitUntilAsync(() => vm.IsProbeReady, "selbst neu angefordert");
        probe.Requested.Should().Equal(1);
    });

    [Fact]
    public Task Probe_Vorschau_zaehlt_die_selbsttaetigen_Anforderungen_je_Serie() => OnUiAsync(async () =>
    {
        // Review 0.5.59: nach zwei selbsttätigen Anforderungen für eine Serie bekam die nächste Serie keine mehr (Zähler nicht zurückgesetzt)
        var service = new FakeSeriesService();
        service.Series[1] = FakeSeriesService.Summary(1);
        service.Series[2] = FakeSeriesService.Summary(2);
        var probe = new FakeProbe { Result = id => new SeriesProbe(id, SeriesProbeState.Running) };
        probe.RunningIds.UnionWith([1, 2]);
        var vm = new GallerySeriesViewModel(service, new FakeSeriesHost(), probe: probe);

        await vm.OpenSeriesAsync(1);
        await WaitUntilAsync(() => vm.IsProbeRunning);
        probe.RunningIds.Remove(1);
        for (var i = 1; i <= 2; i++)
        {
            await Task.Run(() => probe.Raise(new SeriesProbe(1, SeriesProbeState.None)));
            var expected = i;
            await WaitUntilAsync(() => probe.Requested.Count == expected, "selbst neu angefordert");
        }

        await vm.OpenSeriesAsync(2);
        await WaitUntilAsync(() => vm.IsProbeRunning);
        probe.RunningIds.Remove(2);
        await Task.Run(() => probe.Raise(new SeriesProbe(2, SeriesProbeState.None)));
        await WaitUntilAsync(() => probe.Requested.Contains(2), "neue Serie, neuer Zähler");
    });

    [Fact]
    public Task Probe_Vorschau_ein_altes_Bild_ueberschreibt_kein_spaeteres_rechnet() => OnUiAsync(async () =>
    {
        // W10: das Bild eines „bereit“ lädt abseits des UI-Threads — kam inzwischen „rechnet“, gilt das neuere
        var image = Path.Combine(_root, "alt.jpg");
        TestImages.SaveJpeg(image, TestImages.LeftRedRightBlue(400, 100));
        var service = new FakeSeriesService();
        service.Series[1] = FakeSeriesService.Summary(1);
        var probe = new FakeProbe { Cached = id => new SeriesProbe(id, SeriesProbeState.Ready, image, 400, 100, UsedThumbnails: 26, TotalPhotos: 26) };
        var vm = new GallerySeriesViewModel(service, new FakeSeriesHost(), probe: probe);
        await vm.OpenSeriesAsync(1);
        await WaitUntilAsync(() => vm.IsProbeReady);

        probe.RunningIds.Add(1);
        probe.Cached = null;
        await Task.Run(() =>
        {
            probe.Raise(new SeriesProbe(1, SeriesProbeState.Ready, image, 400, 100, UsedThumbnails: 26, TotalPhotos: 26));
            probe.Raise(new SeriesProbe(1, SeriesProbeState.Running));
        });
        await WaitUntilAsync(() => vm.IsProbeRunning, "rechnet");
        await Task.Delay(300);
        vm.IsProbeRunning.Should().BeTrue("das ältere Bild kommt später an und gilt nicht mehr");
        vm.IsProbeReady.Should().BeFalse();
    });

    // ---- Stapel-Dialog ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Stapel_nennt_aus_RAW_und_gibt_Format_und_Groesse_nur_umgestellt_mit()
    {
        var plan = new SeriesBatchPlan(38, [new SeriesBatchGroup(MergeMethod.Panorama, PanoramaProjection.Spherical360, 38, Enumerable.Range(1, 38).ToList())],
            988, 0, 0, SuggestBackground: true, TimeSpan.FromHours(1), MergeSourceChoice.Auto, FromRaw: 38, FromDng16: 38, MergeOutputFormat.Jpeg, MergeSize.Full);
        var vm = new SeriesBatchDialogViewModel(new FakeBatchMerge(plan), Enumerable.Range(1, 38).ToList());
        await vm.LoadAsync();

        vm.SourceText.Should().Be("Aus RAW: 38 von 38 Serien alle als DNG mit eigener 16-bit-Entwicklung · Quelle „Automatisch“ aus den Einstellungen");
        vm.IsFormatJpeg.Should().BeTrue();
        vm.IsSizeFull.Should().BeTrue();
        vm.EstimateText.Should().Contain("JPEG, Volle Auflösung");
        vm.ConfirmCommand.Execute(null);
        vm.Result!.Format.Should().BeNull("unverändert — die Einstellungen gelten");
        vm.Result.Size.Should().BeNull();

        var changed = new SeriesBatchDialogViewModel(new FakeBatchMerge(plan), Enumerable.Range(1, 38).ToList());
        await changed.LoadAsync();
        changed.IsFormatTiff = true;
        changed.IsSizeK16 = true;
        changed.EstimateText.Should().Contain("TIFF 16 bit, 16K");
        changed.ConfirmCommand.Execute(null);
        changed.Result!.Format.Should().Be(MergeOutputFormat.Tiff16);
        changed.Result.Size.Should().Be(MergeSize.K16);

        SeriesBatchDialogViewModel.DescribeSource(plan with { FromRaw = 0, FromDng16 = 0 }, 38).Should().StartWith("Aus JPEG: 38 Serien");
        SeriesBatchDialogViewModel.DescribeSource(plan with { FromRaw = 30, FromDng16 = 28, Source = MergeSourceChoice.Raw }, 38)
            .Should().Be("Aus RAW: 30 von 38 Serien davon 28 ganz als DNG (16 bit), die übrigen teils über die Raw-Bilderweiterung (8 bit) · 8 aus JPEG · Quelle „RAW“ aus den Einstellungen");
    }

    // ---- Intelligentes Album -----------------------------------------------------------------------------------------

    [Fact]
    public void Arten_und_Zustand_lassen_sich_im_intelligenten_Album_speichern_eine_einzelne_Serie_nicht()
    {
        var filter = new GallerySeriesFilter([SeriesKind.Panorama, SeriesKind.ExposureBracket], SeriesStateFilter.Merged, OneTilePerSeries: false);
        var saved = GalleryViewModel.SmartSeriesOf(filter);
        saved.Should().Be(new SmartAlbumSeries(saved!.Kinds, "Merged", false));
        saved.Kinds.Should().Equal("Panorama", "ExposureBracket");
        saved.Describe().Should().Be("Serien: Panoramen, Belichtungsreihen, zusammengefügt");

        var json = new SmartAlbumFilter { Series = saved }.ToJson();
        var back = SmartAlbumFilter.FromJson(json)!;
        back.IsEmpty.Should().BeFalse("ein Album nur mit dem Serien-Filter ist nicht leer");
        back.Describe().Should().Equal("Serien: Panoramen, Belichtungsreihen, zusammengefügt");
        var missing = 0;
        var restored = GalleryViewModel.SeriesFilterOf(back.Series, ref missing);
        restored.Should().BeEquivalentTo(filter, o => o.ComparingByMembers<GallerySeriesFilter>());
        missing.Should().Be(0);

        var all = GalleryViewModel.SmartSeriesOf(new GallerySeriesFilter(null, SeriesStateFilter.Open, OneTilePerSeries: true))!;
        SmartAlbumFilter.FromJson(new SmartAlbumFilter { Series = all }.ToJson())!.Series.Should().Be(all with { Kinds = null }, "„eine Kachel je Serie“ übersteht das Weglassen von Standardwerten");
        all.Describe().Should().Be("Serien: alle Arten, offen · eine Kachel je Serie");

        GalleryViewModel.SmartSeriesOf(new GallerySeriesFilter(SeriesId: 7)).Should().BeNull("eine geöffnete Serie gilt nur bis zur nächsten Erkennung");
        GalleryViewModel.SmartSeriesOf(null).Should().BeNull();

        var unknown = new SmartAlbumSeries(["Panorama", "Gibtsnicht"], "Neu?", true);
        missing = 0;
        GalleryViewModel.SeriesFilterOf(unknown, ref missing).Should().BeEquivalentTo(new GallerySeriesFilter([SeriesKind.Panorama], SeriesStateFilter.Open, true));
        missing.Should().Be(1);
    }

    // ---- Ergebnis als Titelkachel ------------------------------------------------------------------------------------

    [Fact]
    public Task Ergebnis_einer_Serie_traegt_Rahmen_und_Marke_nur_als_Titelkachel() => OnUiAsync(() =>
    {
        var cover = new SeriesMark(500, 3, SeriesKind.Panorama, PanoramaProjection.Spherical360, 26, IsCover: true, SeriesState.Seen, IsMerged: true, 0.95, IsResult: true);
        var item = new GalleryItem(new GalleryFileDto(500, 1, "DJI_0001_panorama.jpg", ".jpg", 1000, 1_700_000_000, 0, false, null, false, @"C:\Fotos"));

        item.ApplySeries(cover, showDismissed: false, oneTilePerSeries: true);
        item.IsSeriesTile.Should().BeTrue();
        item.SeriesFrame.Should().Be(SeriesFrameKind.Panorama);

        item.ApplySeries(cover, showDismissed: false, oneTilePerSeries: false);
        item.SeriesMark.Should().BeNull("außerhalb der Kachel-Ansicht ist das Ergebnis kein Foto der Serie");
        item.SeriesFrame.Should().Be(SeriesFrameKind.None);
        item.IsSeriesTile.Should().BeFalse();

        item.ApplySeries(cover with { IsCover = false }, showDismissed: false, oneTilePerSeries: true);
        item.SeriesMark.Should().BeNull("ein älteres Ergebnis ist nicht die Titelkachel");
        return Task.CompletedTask;
    });

    // ---- Rechtsklick der Lightbox ----------------------------------------------------------------------------------------

    [Fact]
    public Task Lightbox_Rechtsklick_kennt_die_Serie_wie_Galerie_und_Liste() => OnUiAsync(() =>
    {
        var calls = new List<string>();
        var mark = new SeriesMark(7, 3, SeriesKind.Panorama, PanoramaProjection.Spherical360, 26, false, SeriesState.Seen, false, 0.95);
        var host = PhotoMenuTestKit.GalleryHost() with
        {
            Open = null,
            ApplySearch = null,
            Enhance = () => { },
            Merge = () => calls.Add("frei"),
            Series = mark,
            MergeSeries = () => calls.Add("Serie"),
            ShowSeries = () => calls.Add("zeigen"),
            DismissSeries = () => calls.Add("keine"),
            RestoreSeries = () => calls.Add("wieder"),
        };
        var menu = new System.Windows.Controls.ContextMenu();
        PhotoContextMenuBuilder.Build(menu.Items, new PhotoMenuContext(PhotoMenuSource.Lightbox, PhotoMenuTestKit.Jpeg(), [7]), host, PhotoMenuTestKit.Actions());
        var edit = PhotoMenuTestKit.Item(menu.Items, "Bearbeiten");
        var headers = PhotoMenuTestKit.Headers(edit.Items);
        headers.Should().Contain(SeriesTexts.MenuMerge(26)).And.NotContain("Zusammenfügen…", "das Foto gehört zu einer angebotenen Serie");
        headers.Should().Contain(SeriesTexts.MenuShow).And.Contain(SeriesTexts.MenuDismiss);
        PhotoMenuTestKit.Item(edit.Items, SeriesTexts.MenuMerge(26)).Command.Execute(null);
        PhotoMenuTestKit.Item(edit.Items, SeriesTexts.MenuShow).Command.Execute(null);
        PhotoMenuTestKit.Item(edit.Items, SeriesTexts.MenuDismiss).Command.Execute(null);
        calls.Should().Equal("Serie", "zeigen", "keine");

        // verworfen: „Wieder als Serie zeigen“; ein Ergebnis (ohne „Serie … zusammenfügen“) bietet das freie Zusammenfügen
        PhotoContextMenuBuilder.Build(menu.Items, new PhotoMenuContext(PhotoMenuSource.Lightbox, PhotoMenuTestKit.Jpeg(), [7]), host with { Series = mark with { State = SeriesState.Dismissed } }, PhotoMenuTestKit.Actions());
        PhotoMenuTestKit.Headers(PhotoMenuTestKit.Item(menu.Items, "Bearbeiten").Items).Should().Contain(SeriesTexts.MenuRestore);
        PhotoContextMenuBuilder.Build(menu.Items, new PhotoMenuContext(PhotoMenuSource.Lightbox, PhotoMenuTestKit.Jpeg(), [7]), host with { Series = mark with { IsResult = true, IsMerged = true }, MergeSeries = null }, PhotoMenuTestKit.Actions());
        PhotoMenuTestKit.Headers(PhotoMenuTestKit.Item(menu.Items, "Bearbeiten").Items).Should().Contain("Zusammenfügen…").And.Contain(SeriesTexts.MenuShow);
        return Task.CompletedTask;
    });

    /// <summary>Probe-Dienst mit festen Antworten; <see cref="Raise"/> meldet einen Zustand wie der echte Dienst.</summary>
    private sealed class FakeProbe : ISeriesProbePreviewService
    {
        public Func<int, SeriesProbe>? Cached { get; set; }

        public Func<int, SeriesProbe> Result { get; set; } = id => new SeriesProbe(id, SeriesProbeState.Failed, ReasonCode: "error", Reason: "kein Ergebnis");

        public List<int> Requested { get; } = [];

        /// <summary>Serien, die der Dienst gerade rechnet (GetAsync liefert dann „rechnet“).</summary>
        public HashSet<int> RunningIds { get; } = [];

        public event Action<SeriesProbe>? Changed;

        public void Raise(SeriesProbe probe) => Changed?.Invoke(probe);

        public Task<SeriesProbe> GetAsync(int seriesId, CancellationToken ct = default)
            => Task.FromResult(RunningIds.Contains(seriesId) ? new SeriesProbe(seriesId, SeriesProbeState.Running)
                : Cached?.Invoke(seriesId) ?? new SeriesProbe(seriesId, SeriesProbeState.None, TotalPhotos: 26));

        public Task<SeriesProbe> RequestAsync(int seriesId, CancellationToken ct = default)
        {
            Requested.Add(seriesId);
            Changed?.Invoke(new SeriesProbe(seriesId, SeriesProbeState.Running));
            return Task.FromResult(Result(seriesId));
        }

        public Task<int> CleanupAsync(CancellationToken ct = default) => Task.FromResult(0);
    }
}
