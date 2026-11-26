using CommunityToolkit.Mvvm.Messaging;
using Lumora.Domain.Enums;
using Lumora.Gallery.Data;
using Lumora.Gallery.ViewModels;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Series;
using Lumora.SeriesUi;
using Lumora.Services.Messaging;
using Lumora.Wpf.Tests.Fixtures;

namespace Lumora.Wpf.Tests.Series;

/// <summary>
/// Oberfläche der Serien (ADR-0078 Stufe 2 Teil B, 0.5.53): Rahmen aus der Marke, Texte, Flyout-Zahlen, Filter, Serien-Leiste mit
/// Ein-Klick, Anpassen, Keine Serie, Stapel-Dialog und Einstellungen — gegen einen Serien-Dienst mit festen Antworten.
/// </summary>
public sealed class SeriesUiTests
{
    private static SeriesMark Mark(SeriesKind kind = SeriesKind.Panorama, SeriesState state = SeriesState.New, bool merged = false, double confidence = 0.95,
        bool cover = false, PanoramaProjection? projection = PanoramaProjection.Spherical360, int onlineOnly = 0)
        => new(7, 3, kind, projection, 26, cover, state, merged, confidence, onlineOnly);

    // ---- Rahmen und Texte -------------------------------------------------------------------------------------------

    [Fact]
    public void Rahmen_folgt_Art_Zustand_Sicherheit_und_Einstellung()
    {
        SeriesFrame.For(Mark(), showDismissed: false).Should().Be(SeriesFrameKind.Panorama);
        SeriesFrame.For(Mark(SeriesKind.ExposureBracket), false).Should().Be(SeriesFrameKind.ExposureBracket);
        SeriesFrame.For(Mark(SeriesKind.Burst), false).Should().Be(SeriesFrameKind.Burst);
        SeriesFrame.For(Mark(SeriesKind.FocusBracket), false).Should().Be(SeriesFrameKind.FocusBracket);
        SeriesFrame.For(Mark(SeriesKind.Interval), false).Should().Be(SeriesFrameKind.Interval);
        SeriesFrame.For(Mark(merged: true), false).Should().Be(SeriesFrameKind.Panorama, "zusammengefügt bleibt der Rahmen — gedämpft in der Vorlage");
        SeriesFrame.For(Mark(confidence: 0.6), false).Should().Be(SeriesFrameKind.None, "unter 0,7 nur als Vorschlag im Fenster");
        SeriesFrame.For(Mark(state: SeriesState.Dismissed), false).Should().Be(SeriesFrameKind.None, "„Keine Serie“ ohne Rahmen");
        SeriesFrame.For(Mark(state: SeriesState.Dismissed), true).Should().Be(SeriesFrameKind.Dismissed, "„Verworfene zeigen“: grau gepunktet");
        SeriesFrame.For(null, true).Should().Be(SeriesFrameKind.None);

        // Farbschwäche: jede Art hat ein eigenes Strichmuster (Panorama durchgezogen)
        var dashes = Enum.GetValues<SeriesFrameKind>().Where(k => k != SeriesFrameKind.None)
            .Select(k => string.Join(" ", SeriesFrame.Dashes(k).Select(v => v.ToString(System.Globalization.CultureInfo.InvariantCulture)))).ToList();
        dashes.Should().OnlyHaveUniqueItems();
        SeriesFrame.Dashes(SeriesFrameKind.Panorama).Should().BeEmpty();
        SeriesColorDictionary.Light.Keys.Should().BeEquivalentTo(SeriesColorDictionary.Dark.Keys, "jede Art hat eine helle und eine dunkle Farbe");
    }

    [Fact]
    public void Kachel_traegt_Rahmen_Tooltip_und_Titelkachel_Ein_Klick()
    {
        var item = GalleryGridHost.CreateItem(1);
        item.ApplySeries(Mark(cover: true), showDismissed: false, oneTilePerSeries: true);

        item.SeriesFrame.Should().Be(SeriesFrameKind.Panorama);
        item.SeriesToolTip.Should().Be("Panorama · 26 Fotos · neu");
        item.MediaToolTip.Should().StartWith("Aufgenommen: ").And.EndWith("\nPanorama · 26 Fotos · neu");
        item.IsSeriesTile.Should().BeTrue();
        item.SeriesBadgeText.Should().Be("Panorama · Kugel 360° · 26 Fotos");
        item.CanQuickMergeSeries.Should().BeTrue();
        item.QuickMergeText.Should().Be("Panorama 360° zusammenfügen");

        item.ApplySeries(Mark(merged: true, onlineOnly: 3), false, oneTilePerSeries: false);
        item.IsSeriesMerged.Should().BeTrue();
        item.IsSeriesTile.Should().BeFalse("nicht das Titelbild bzw. ohne „eine Kachel je Serie“");
        item.SeriesToolTip.Should().Be("Panorama · 26 Fotos · schon zusammengefügt · 3 nur in OneDrive");

        item.ApplySeries(Mark(projection: PanoramaProjection.Auto, cover: true), false, true);
        item.CanQuickMergeSeries.Should().BeFalse("ohne sichere Aufnahmeart kein Ein-Klick (Abnahme Nr. 18)");

        item.IsSeriesExcluded = true;
        item.ApplySeries(Mark(), false, false);
        item.SeriesFrame.Should().Be(SeriesFrameKind.None, "herausgenommene Fotos tragen keinen Rahmen");
        item.ApplySeries(null, false, false);
        item.HasSeries.Should().BeFalse();
        item.MediaToolTip.Should().Be(item.CaptureDateToolTip);
    }

    [Fact]
    public void Gruende_werden_Chips_ohne_Codes()
    {
        SeriesTexts.Reasons(["dji-folder", "gimbal-rows:8-8-8-2", "yaw-span:360", "pitch-min:-75", "overlap:35", "online-only:3", "motion:pan", "ev-range:4.0", "unbekannt:1"])
            .Should().Equal("DJI-Panorama-Ordner", "Gimbal 8 × 3 + 2", "Gier 360°", "Neigung bis -75°", "Überlappung ≈ 35 %", "3 nur in OneDrive", "seitlicher Schwenk", "Spanne 4 EV");
        SeriesTexts.GimbalRows("8-8-5").Should().Be("8 × 2 + 5");
        SeriesTexts.Chip(12).Should().Be("Serien · 12 neu");
        SeriesTexts.Chip(0).Should().Be("Serien");
        SeriesTexts.FilterCondition([SeriesKind.Panorama], SeriesStateFilter.Open).Should().Be("Serien: Panoramen, offen");
        SeriesTexts.FilterCondition(null, SeriesStateFilter.Merged).Should().Be("Serien: alle Arten, zusammengefügt");
        SeriesTexts.MenuMerge(26).Should().Be("Serie mit 26 Fotos zusammenfügen…");
        SeriesTexts.BatchAll(108).Should().Be("Alle 108 sichtbaren zusammenfügen…");
        SeriesTexts.Duration(TimeSpan.FromSeconds(51)).Should().Be("51 s");
        SeriesTexts.TimeSpanText(FakeSeriesService.Summary(1)).Should().Be("Sa, 14.06.2025 · 10:42:05–10:42:56 (51 s)");
    }

    // ---- Chip, Flyout, Filter ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Flyout_zeigt_Zahlen_je_Art_Aufnahmeart_und_Zustand()
    {
        var service = new FakeSeriesService
        {
            NewCount = 12,
            Overview = new SeriesOverview(
                new Dictionary<SeriesKind, int> { [SeriesKind.Panorama] = 110, [SeriesKind.Burst] = 37 },
                new Dictionary<PanoramaProjection, int> { [PanoramaProjection.Spherical360] = 48, [PanoramaProjection.Cylindrical] = 43, [PanoramaProjection.Auto] = 10 },
                12, 108, 2, 1, 3, new SeriesIndexStatus(true, 31, 100)),
        };
        var vm = new GallerySeriesViewModel(service, new FakeSeriesHost());

        await vm.RefreshAsync();

        vm.ChipText.Should().Be("Serien · 12 neu");
        vm.KindEntries.Single(k => k.Kind == SeriesKind.Panorama).Count.Should().Be(110);
        vm.KindEntries.Single(k => k.Kind == SeriesKind.FocusBracket).IsZero.Should().BeTrue();
        vm.KindEntries.Single(k => k.Kind == SeriesKind.Burst).LegendText.Should().Be("grün, gepunktet");
        vm.ProjectionEntries.Select(p => $"{p.Count} {p.Name}").Should().Equal("48 Kugel 360°", "43 Zylinder", "10 Aufnahmeart unsicher");
        vm.StateOptions.Select(o => o.Label).Should().Equal("Neu · 12", "Offen · 108", "Alle", "Zusammengefügt · 2", "Verworfene · 1");
        vm.DetectionText.Should().Be("Erkennung läuft · 31 %");
        vm.NotLocalText.Should().StartWith("3 Ordner nur in OneDrive");
        vm.HasNotLocal.Should().BeTrue();
    }

    [Fact]
    public async Task Filter_aus_Arten_Zustand_und_Kachel_je_Serie_laedt_neu()
    {
        var service = new FakeSeriesService();
        service.Series[1] = FakeSeriesService.Summary(1);
        service.Series[2] = FakeSeriesService.Summary(2, merged: true);
        var host = new FakeSeriesHost();
        var vm = new GallerySeriesViewModel(service, host, startBatch: _ => Task.CompletedTask);
        vm.Filter.Should().BeNull("ohne Aktivieren kein Filter");

        await vm.ActivateCommand.ExecuteAsync(null);
        vm.Filter.Should().Be(new GallerySeriesFilter(null, SeriesStateFilter.Open, true));
        vm.FilterCondition.Should().Be("Serien: alle Arten, offen · eine Kachel je Serie");
        vm.ShowsSeriesTiles.Should().BeTrue();
        vm.VisibleCount.Should().Be(1, "nur nicht zusammengefügte mit sicherem Vorschlag gehen in den Stapel");
        vm.BatchText.Should().Be("Die sichtbare Serie zusammenfügen…");

        foreach (var kind in vm.KindEntries.Where(k => k.Kind != SeriesKind.Panorama))
        {
            kind.IsChecked = false;
        }

        vm.SelectStateCommand.Execute(vm.StateOptions.Single(o => o.State == SeriesStateFilter.Merged));
        vm.OneTilePerSeries = false;
        vm.Filter!.Kinds.Should().Equal(SeriesKind.Panorama);
        vm.Filter.State.Should().Be(SeriesStateFilter.Merged);
        vm.Filter.OneTilePerSeries.Should().BeFalse();
        vm.FilterCondition.Should().Be("Serien: Panoramen, zusammengefügt");
        host.Reloads.Should().BeGreaterThanOrEqualTo(3);

        await vm.ClearFilterCommand.ExecuteAsync(null);
        vm.Filter.Should().BeNull();
        vm.IsChipActive.Should().BeFalse();
    }

    [Fact]
    public async Task Keine_Art_gewaehlt_heisst_keine_Serie_und_ein_fremder_Filter_schliesst_die_offene_Serie()
    {
        var service = new FakeSeriesService();
        service.Series[1] = FakeSeriesService.Summary(1);
        var host = new FakeSeriesHost();
        var vm = new GallerySeriesViewModel(service, host, startBatch: _ => Task.CompletedTask);

        await vm.ActivateCommand.ExecuteAsync(null);
        foreach (var kind in vm.KindEntries)
        {
            kind.IsChecked = false;
        }

        vm.Filter!.Kinds.Should().BeEmpty("leer ist nicht „alle“");
        vm.FilterCondition.Should().StartWith("Serien: keine Art");
        vm.VisibleCount.Should().Be(0);

        vm.SetFilter(new GallerySeriesFilter([SeriesKind.Burst], SeriesStateFilter.All, false));
        vm.KindEntries.Single(k => k.Kind == SeriesKind.Burst).IsChecked.Should().BeTrue();
        vm.KindEntries.Where(k => k.Kind != SeriesKind.Burst).Should().OnlyContain(k => !k.IsChecked);

        await vm.OpenSeriesAsync(1);
        vm.IsSeriesOpen.Should().BeTrue();
        vm.SetFilter(new GallerySeriesFilter(SeriesId: 1));
        vm.IsSeriesOpen.Should().BeTrue("dieselbe Serie bleibt offen");
        vm.SetFilter(null);
        vm.IsSeriesOpen.Should().BeFalse("ein Filter ohne Serie schließt die Leiste");
        vm.Filter.Should().BeNull();
    }

    [Fact]
    public void Flyout_bleibt_rechtsbuendig_am_Chip_aber_immer_im_Fenster()
    {
        // Nachtrag 0.5.54: Chip rechts in der Zeile (1440 px): rechtsbündig wie bisher
        SeriesFilterDropDown.HorizontalOffsetFor(130, 500, 1240, 1440).Should().Be(-370);
        // schmales Fenster, Zeile umgebrochen: der Chip steht links — das Flyout rückt nach rechts statt über den Fensterrand
        var offset = SeriesFilterDropDown.HorizontalOffsetFor(130, 500, 300, 1100);
        (300 + offset).Should().Be(SeriesFilterDropDown.WindowMargin);
        // Chip ganz rechts, Flyout breiter als der Platz bis zum Rand: bleibt innen
        (1000 + SeriesFilterDropDown.HorizontalOffsetFor(150, 500, 1000, 1100) + 500).Should().BeLessThanOrEqualTo(1100 - SeriesFilterDropDown.WindowMargin);
        SeriesFilterDropDown.HorizontalOffsetFor(130, 500, null, 0).Should().Be(-370, "ohne Fenster nur rechtsbündig");
    }

    // ---- Serien-Leiste ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Serie_zeigen_markiert_gesehen_und_kehrt_zum_Filter_zurueck()
    {
        var service = new FakeSeriesService();
        service.Series[5] = FakeSeriesService.Summary(5, reasons: ["dji-folder", "gimbal-rows:8-8-8-2", "online-only:5"]);
        var host = new FakeSeriesHost();
        var vm = new GallerySeriesViewModel(service, host);
        vm.SetFilter(new GallerySeriesFilter(null, SeriesStateFilter.New, true));

        await vm.OpenSeriesAsync(5);

        service.Seen.Should().Equal(5);
        vm.IsSeriesOpen.Should().BeTrue();
        vm.Filter.Should().Be(new GallerySeriesFilter(SeriesId: 5));
        vm.FilterCondition.Should().Be("Serie: Panorama · 26 Fotos");
        vm.Title.Should().Be("Panorama · Kugel 360° · 26 Fotos");
        vm.Reasons.Should().Equal("DJI-Panorama-Ordner", "Gimbal 8 × 3 + 2", "5 nur in OneDrive");
        vm.HasOnlineOnly.Should().BeTrue();
        vm.OnlineOnlyHint.Should().Contain("lädt nichts von selbst herunter");
        vm.MethodChoices.Should().Contain(c => c.IsSuggested && c.Projection == PanoramaProjection.Spherical360);
        vm.MethodChoices.Last().Header.Should().Be("Alle Verfahren im Fenster…");

        await vm.CloseSeriesCommand.ExecuteAsync(null);
        vm.IsSeriesOpen.Should().BeFalse();
        vm.Filter.Should().Be(new GallerySeriesFilter(null, SeriesStateFilter.New, true), "× an „Serie: …“ führt zum Filter davor zurück");
    }

    [Fact]
    public async Task Ein_Klick_baut_die_Anfrage_aus_dem_Vorschlag_und_der_Pfeil_stellt_um()
    {
        var service = new FakeSeriesService();
        service.Series[5] = FakeSeriesService.Summary(5);
        service.Series[6] = FakeSeriesService.Summary(6, SeriesKind.Burst, projection: null);
        var started = new List<MergeRequest>();
        var host = new FakeSeriesHost();
        var vm = new GallerySeriesViewModel(service, host, startMerge: r =>
        {
            started.Add(r);
            return Task.CompletedTask;
        });
        await vm.OpenSeriesAsync(5);
        vm.CanQuickMerge.Should().BeTrue();
        vm.OneClickText.Should().Be("Panorama 360° zusammenfügen");

        await vm.QuickMergeCommand.ExecuteAsync(null);
        await vm.MergeWithCommand.ExecuteAsync(vm.MethodChoices.Single(c => c.Projection == PanoramaProjection.Cylindrical));

        started.Should().HaveCount(2);
        started[0].SeriesId.Should().Be(5);
        started[0].Options!.Projection.Should().Be(PanoramaProjection.Spherical360);
        started[0].Background.Should().BeFalse("Ein-Klick rechnet mit Vorrang (Benutzer wartet)");
        started[1].Options!.Projection.Should().Be(PanoramaProjection.Cylindrical);

        await vm.MergeSeriesAsync(6);
        started.Should().HaveCount(2, "Serienbild: Verfahren kommt später");
        host.Status.Last().Should().Contain("noch nicht zusammenfügen");
    }

    [Fact]
    public async Task Anpassen_Keine_Serie_und_wieder_herstellen()
    {
        var service = new FakeSeriesService();
        service.Series[5] = FakeSeriesService.Summary(5);
        var host = new FakeSeriesHost();
        var vm = new GallerySeriesViewModel(service, host);
        await vm.OpenSeriesAsync(5);

        await vm.ToggleAdjustCommand.ExecuteAsync(null);
        vm.Filter!.IncludeExcluded.Should().BeTrue("beim Anpassen sind herausgenommene Fotos sichtbar (gedimmt)");
        host.SelectedFileIds = [11, 12];
        await vm.ExcludeSelectedCommand.ExecuteAsync(null);
        service.Excluded.Single().Files.Should().Equal(11, 12);
        vm.OpenSeries!.ItemCount.Should().Be(24);
        await vm.IncludeSelectedCommand.ExecuteAsync(null);
        vm.OpenSeries!.ItemCount.Should().Be(26);
        await vm.AddToSeriesAsync(5, [13]);
        service.Added.Should().HaveCount(2);

        await vm.DismissCommand.ExecuteAsync(null);
        service.Dismissed.Should().Equal(5);
        vm.IsDismissed.Should().BeTrue();
        await vm.RestoreCommand.ExecuteAsync(null);
        service.Restored.Should().Equal(5);
        vm.IsDismissed.Should().BeFalse();

        vm.SelectAllPhotosCommand.Execute(null);
        host.SelectAlls.Should().Be(1);
    }

    // ---- Stapel-Dialog ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Stapel_plant_Gruppen_schaetzt_und_liefert_den_Auftrag()
    {
        var plan = new SeriesBatchPlan(49,
            [new SeriesBatchGroup(MergeMethod.Panorama, PanoramaProjection.Spherical360, 47, Enumerable.Range(1, 47).ToList()), new SeriesBatchGroup(MergeMethod.Panorama, PanoramaProjection.Cylindrical, 1, [48])],
            1248, 78, 1, SuggestBackground: true, TimeSpan.FromHours(2.4));
        var batch = new FakeBatchMerge(plan);
        var vm = new SeriesBatchDialogViewModel(batch, Enumerable.Range(1, 49).ToList());

        await vm.LoadAsync();

        vm.Title.Should().Be("48 Panoramen zusammenfügen");
        vm.Background.Should().BeTrue("Standard ab 3 Serien: nebenbei");
        vm.HasOnlineOnly.Should().BeTrue();
        vm.AllowOnlineOnlyDownload.Should().BeFalse("ohne Haken lädt Lumora nichts herunter");
        vm.NotBuiltText.Should().Contain("1 Serie wird übersprungen");
        vm.EstimateText.Should().StartWith("1.248 Fotos · Zeit ≈ ");
        vm.Groups.Should().HaveCount(2);
        vm.Groups[0].Selected!.Label.Should().Be("Kugel 360° (Vorschlag)");

        vm.Groups[1].Selected = vm.Groups[1].Choices.Single(c => c.Projection == PanoramaProjection.Perspective);
        vm.WithPriority = true;
        vm.ConfirmCommand.Execute(null);

        vm.Result.Should().NotBeNull();
        vm.Result!.SeriesIds.Should().HaveCount(48, "die nicht gebaute bleibt draußen");
        vm.Result.Background.Should().BeFalse();
        vm.Result.Projections.Should().BeEquivalentTo(new Dictionary<int, PanoramaProjection> { [48] = PanoramaProjection.Perspective }, "nur die umgestellte Gruppe");
        vm.Result.AllowOnlineOnlyDownload.Should().BeFalse();

        var cancel = new SeriesBatchDialogViewModel(batch, [1]);
        await cancel.LoadAsync();
        cancel.CancelCommand.Execute(null);
        cancel.Result.Should().BeNull();
    }

    [Fact]
    public async Task Stapel_ohne_sicheren_Vorschlag_bietet_Automatisch_und_zaehlt_nur_Umgestelltes()
    {
        var plan = new SeriesBatchPlan(4,
            [new SeriesBatchGroup(MergeMethod.Panorama, null, 3, [1, 2, 3]), new SeriesBatchGroup(MergeMethod.Panorama, PanoramaProjection.Cylindrical, 1, [4])],
            40, 0, 0, SuggestBackground: true, TimeSpan.FromMinutes(5));
        var vm = new SeriesBatchDialogViewModel(new FakeBatchMerge(plan), [1, 2, 3, 4]);

        await vm.LoadAsync();

        var auto = vm.Groups[0];
        auto.Selected!.Projection.Should().Be(PanoramaProjection.Auto, "ohne sicheren Vorschlag nie still eine Aufnahmeart erzwingen");
        auto.Selected.Label.Should().EndWith("(Vorschlag)");
        vm.Groups[1].Choices.Should().NotContain(c => c.Projection == PanoramaProjection.Auto, "mit sicherem Vorschlag kein „Automatisch“");

        auto.Selected = auto.Choices.Single(c => c.Projection == PanoramaProjection.Perspective);
        auto.IsChanged.Should().BeTrue();
        auto.Selected = auto.Choices.Single(c => c.Projection == PanoramaProjection.Auto);
        auto.IsChanged.Should().BeFalse("zurück auf den Vorschlag ist keine Umstellung");

        vm.ConfirmCommand.Execute(null);
        vm.Result!.Projections.Should().BeNullOrEmpty("nichts umgestellt — der Dienst nimmt je Serie ihren Vorschlag");
    }

    // ---- Einstellungen ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Einstellungen_Serien_laden_speichern_und_melden_der_Galerie()
    {
        var service = new FakeSeriesService
        {
            Settings = new SeriesSettings(Enabled: true, Kinds: new HashSet<SeriesKind> { SeriesKind.Panorama, SeriesKind.Burst }, BurstGapSeconds: 1.5, MinPhotos: 4, ShowDismissed: true, CollapseSources: false, StackBackgroundFrom: 5),
        };
        var messenger = new WeakReferenceMessenger();
        var received = 0;
        messenger.Register<SeriesSettingsChangedMessage>(this, (_, _) => received++);
        using var vm = new SeriesSettingsViewModel(service, messenger: messenger);

        await vm.RefreshAsync();

        vm.Kinds.Where(k => k.IsChecked).Select(k => k.Kind).Should().BeEquivalentTo([SeriesKind.Panorama, SeriesKind.Burst]);
        (vm.BurstGapSeconds, vm.MinPhotos, vm.ShowDismissed, vm.CollapseSources, vm.StackBackgroundFrom).Should().Be((1.5, 4, true, false, 5));
        vm.BurstGapText.Should().Be("1,5 s");
        vm.StackText.Should().Be("ab 5 Serien");
        service.Saved.Should().BeEmpty("Laden speichert nicht");

        foreach (var kind in vm.Kinds)
        {
            kind.IsChecked = true;
        }

        vm.CollapseSources = true;
        await vm.SaveNowAsync();
        service.Saved.Last().Kinds.Should().BeNull("alle Arten = keine Einschränkung");
        service.Saved.Last().CollapseSources.Should().BeTrue();
        received.Should().BeGreaterThan(0);

        await vm.RedetectCommand.ExecuteAsync(null);
        service.Redetects.Should().Be(1);
    }
}
