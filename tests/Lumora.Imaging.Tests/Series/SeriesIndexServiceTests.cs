using CommunityToolkit.Mvvm.Messaging;
using Microsoft.EntityFrameworkCore;
using Lumora.Domain.Entities;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Series;
using Lumora.Services.Background;
using Lumora.Services.Messaging;
using Lumora.Services.Metadata;
using Lumora.Services.Scanning;
using Lumora.Tests.Fixtures;
using Lumora.Tests.Metadata;

namespace Lumora.Imaging.Tests.Series;

/// <summary>
/// Serien-Erkennung gegen einen echten Katalog (ADR-0078 Punkt 4/13/14, Abnahme Nr. 18): DJI-Ordner mit Gimbal (DNG, XMP in Tag 700)
/// und ohne Gimbal nach Bildzahl, OneDrive-Platzhalter werden nie geöffnet, keine Serie über einen Ordner hinaus, ein schon
/// vorhandenes Ergebnis wird zugeordnet, inkrementell nach Ordner-Signatur, Benutzerzustand bleibt über „neu erkennen“; dazu die
/// Abfragen und Aktionen für Teil B (<see cref="SeriesService"/>) und der Vorrang im Planer.
/// </summary>
[Collection(SoloTestCollection.Name)]
public sealed class SeriesIndexServiceTests : IAsyncLifetime
{
    private static readonly DateTime T0 = SeriesTestData.T0;
    private TempLibraryFixture _fx = null!;
    private int _libraryId;
    private readonly SpyProbe _probe = new();
    private readonly List<SeriesChangedMessage> _changed = [];
    private readonly List<string> _offline = [];

    public async Task InitializeAsync()
    {
        _fx = await TempLibraryFixture.CreateAsync();
        _libraryId = (await _fx.CreateLibraryAsync()).Id;
        _fx.Messenger.Register<SeriesChangedMessage>(this, (_, m) =>
        {
            lock (_changed)
            {
                _changed.Add(m);
            }
        });

        // DJI 360° als DNG mit Gimbal im XMP (Tag 700)
        var pattern = SeriesTestData.DjiPattern(26);
        Write("Drohne/100_0001", 26, i => CaptureTestFiles.Dng("Hasselblad", "L1D-20c", T0.AddSeconds(2 * i), new CaptureTestFiles.Exposure(Time: 1 / 1000.0, FNumber: 5.6, Iso: 100), pattern[i]), ".dng");
        // DJI 180° als JPEG ohne Gimbal → nach Bildzahl
        Write("Drohne/100_0002", 21, i => CaptureTestFiles.Jpeg("DJI", "FC3170", T0.AddMinutes(10).AddSeconds(2 * i)), ".jpg");
        // DJI 3 × 3, nur in OneDrive (Platzhalter) → nie geöffnet, nur Katalogdaten
        Write("Drohne/100_0003", 9, i => CaptureTestFiles.Jpeg("DJI", "FC3170", T0.AddMinutes(20).AddSeconds(2 * i)), ".jpg");
        // ein Serienbild, über zwei Ordner verteilt (je 2 Fotos) — keine Serie über einen Ordner hinaus
        Write("Handy/A", 2, i => CaptureTestFiles.Jpeg("TestPhone", "X1", T0.AddMinutes(30).AddSeconds(i)), ".jpg");
        Write("Handy/B", 2, i => CaptureTestFiles.Jpeg("TestPhone", "X1", T0.AddMinutes(30).AddSeconds(2 + i)), ".jpg");
        // ein breites, schon vorhandenes Panorama derselben Kamera in einem anderen Ordner (Zeit wie das erste Bild)
        Write("Export", 1, _ => CaptureTestFiles.Jpeg("Hasselblad", "L1D-20c", T0), ".jpg", prefix: "x_");
        await _fx.ScanAsync(_libraryId);

        foreach (var file in Directory.GetFiles(Path.Combine(_fx.LibraryRoot, "Drohne", "100_0003")))
        {
            File.SetAttributes(file, FileAttributes.Offline); // „nur online“ wie ein OneDrive-Platzhalter (ADR-0077)
            _offline.Add(file);
        }

        // Katalogwerte wie nach Datum/Orte-Durchgang: Zeit, Kamera, Maße
        await using var ctx = _fx.CreateContext();
        var files = await ctx.Files.ToListAsync();
        var folders = await ctx.Folders.AsNoTracking().ToDictionaryAsync(d => d.Id, d => d.Path);
        foreach (var f in files)
        {
            var index = int.Parse(Path.GetFileNameWithoutExtension(f.Name)[2..], System.Globalization.CultureInfo.InvariantCulture);
            var folder = Path.GetRelativePath(_fx.LibraryRoot, folders[f.FolderId]).Replace('\\', '/');
            (f.CapturedAt, f.CameraModel, f.Width, f.Height) = folder switch
            {
                "Drohne/100_0001" => (T0.AddSeconds(2 * index), "Hasselblad L1D-20c", 960, (int?)640),
                "Drohne/100_0002" => (T0.AddMinutes(10).AddSeconds(2 * index), "DJI FC3170", 4000, 3000),
                "Drohne/100_0003" => (T0.AddMinutes(20).AddSeconds(2 * index), (string?)null, 4000, 3000),
                "Handy/A" => (T0.AddMinutes(30).AddSeconds(index), "TestPhone X1", 4000, 3000),
                "Handy/B" => (T0.AddMinutes(30).AddSeconds(2 + index), "TestPhone X1", 4000, 3000),
                _ => (T0.AddSeconds(1), "Hasselblad L1D-20c", 16000, 3000),
            };
            f.CapturedAtSource = CaptureDateSource.Exif;
        }

        await ctx.SaveChangesAsync();
    }

    public Task DisposeAsync()
    {
        foreach (var file in _offline)
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        _fx.Messenger.UnregisterAll(this);
        _fx.Dispose();
        return Task.CompletedTask;
    }

    private void Write(string folder, int count, Func<int, byte[]> content, string extension, string prefix = "p_")
    {
        var dir = Path.Combine(_fx.LibraryRoot, folder.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(dir);
        for (var i = 0; i < count; i++)
        {
            File.WriteAllBytes(Path.Combine(dir, $"{prefix}{i:000}{extension}"), content(i));
        }
    }

    private SeriesIndexService Index(IBackgroundPlanner? planner = null) => new(
        _fx.ContextFactory, new SeriesSettingsStore(_fx.ContextFactory), null, planner, _probe, overlap: null, thumbnails: null, _fx.Messenger);

    private SeriesService Service(ISeriesIndexService? index = null) => new(_fx.ContextFactory, new SeriesSettingsStore(_fx.ContextFactory), index, _fx.Messenger);

    private async Task<List<PhotoSeries>> AllSeriesAsync()
    {
        await using var ctx = _fx.CreateContext();
        return await ctx.PhotoSeries.AsNoTracking().OrderBy(s => s.Id).ToListAsync();
    }

    private async Task<int> FolderIdAsync(string relative)
        => (await _fx.FindFolderAsync(Path.Combine(_fx.LibraryRoot, relative.Replace('/', Path.DirectorySeparatorChar))))!.Id;

    private async Task<PhotoSeries> SeriesInAsync(string relative)
    {
        var folder = await FolderIdAsync(relative);
        return (await AllSeriesAsync()).Single(s => s.FolderId == folder);
    }

    [Fact]
    public async Task Erkennt_DJI_Ordner_mit_und_ohne_Gimbal_oeffnet_keinen_Platzhalter_und_bleibt_im_Ordner()
    {
        using var index = Index();

        var report = await index.RunPassAsync();

        report.NotLocal.Should().Be(9, "die 9 Platzhalter zählen nur mit Katalogdaten");
        _probe.Paths.Should().NotContain(p => _offline.Contains(p, StringComparer.OrdinalIgnoreCase), "Platzhalter werden nie geöffnet — kein Download");
        _offline.Should().OnlyContain(f => (File.GetAttributes(f) & FileAttributes.Offline) != 0);
        _probe.Paths.Should().HaveCount(26 + 21, "nur Kandidaten, jede lokale Datei einmal");

        var kugel = await SeriesInAsync("Drohne/100_0001");
        (kugel.Kind, kugel.SuggestedProjection, kugel.Confidence, kugel.ItemCount).Should().Be((SeriesKind.Panorama, PanoramaProjection.Spherical360, 0.95, 26));
        kugel.ReasonsJson.Should().Contain("gimbal-rows:8-8-8-2");
        var zylinder = await SeriesInAsync("Drohne/100_0002");
        (zylinder.SuggestedProjection, zylinder.Confidence).Should().Be((PanoramaProjection.Cylindrical, 0.8));
        var online = await SeriesInAsync("Drohne/100_0003");
        (online.SuggestedProjection, online.Confidence).Should().Be((PanoramaProjection.Perspective, 0.7));
        online.ReasonsJson.Should().Contain("online-only:9");
        (await AllSeriesAsync()).Should().HaveCount(3, "zwei Fotos je Handy-Ordner sind keine Serie — auch nicht über den Ordner hinaus");

        await using var ctx = _fx.CreateContext();
        (await ctx.FileCaptureDetails.CountAsync()).Should().Be(47);
        (await ctx.FileCaptureDetails.CountAsync(d => d.GimbalYaw != null)).Should().Be(26);
        (await ctx.SeriesFolderScans.CountAsync()).Should().Be(6);
        _changed.Should().Contain(m => m.Kind == SeriesChangeKind.Detected && m.SeriesIds.Count == 3);
    }

    [Fact]
    public async Task Schon_vorhandenes_Ergebnis_wird_zugeordnet_und_die_Serie_gilt_als_zusammengefuegt()
    {
        using var index = Index();
        var report = await index.RunPassAsync();
        var service = Service(index);
        var kugel = await SeriesInAsync("Drohne/100_0001");
        var export = (await _fx.FindFileAsync("x_000.jpg"))!;

        report.ExistingResults.Should().Be(1);
        await using (var ctx = _fx.CreateContext())
        {
            var merged = await ctx.MergedPhotos.AsNoTracking().SingleAsync();
            (merged.FileId, merged.SeriesId, merged.Tools, merged.SourceCount).Should().Be((export.Id, kugel.Id, "extern", 26));
            (await ctx.MergedPhotoSources.CountAsync()).Should().Be(26);
        }

        var summary = (await service.GetAsync(kugel.Id))!;
        summary.IsMerged.Should().BeTrue("ein Ergebnis mit dieser Serie — die Serie wird nicht mehr angeboten");
        summary.ResultFileIds.Should().Equal(export.Id);
        (await service.ListAsync(new SeriesQuery(new SeriesScope(_libraryId)))).Should().NotContain(s => s.Id == kugel.Id, "„offen“ ohne Zusammengefügte");
        (await service.ListAsync(new SeriesQuery(new SeriesScope(_libraryId), State: SeriesStateFilter.Merged))).Select(s => s.Id).Should().Equal(kugel.Id);
        var items = (await service.GetItemsAsync(kugel.Id)).Select(i => i.FileId).ToList();
        (await service.GetCollapsedSourcesAsync(items, new SeriesScope(_libraryId))).Should().HaveCount(26, "Quellen einklappen, das Ergebnis liegt im Bereich");
        (await service.GetCollapsedSourcesAsync(items, new SeriesScope(_libraryId, kugel.FolderId, IncludeSubfolders: false))).Should().BeEmpty("das Ergebnis liegt nicht im gefilterten Ordner");
        _changed.Should().Contain(m => m.Kind == SeriesChangeKind.ExistingResult && m.SeriesIds.Contains(kugel.Id));
    }

    [Fact]
    public async Task Inkrementell_nur_geaenderte_Ordner_und_Benutzerzustand_bleibt_ueber_neu_erkennen()
    {
        using var index = Index();
        await index.RunPassAsync();
        var service = Service(index);
        var zylinder = await SeriesInAsync("Drohne/100_0002");
        var online = await SeriesInAsync("Drohne/100_0003");
        var first = (await service.GetItemsAsync(zylinder.Id))[0].FileId;

        (await index.RunPassAsync()).Folders.Should().Be(0, "nichts geändert");

        await service.DismissAsync(online.Id);
        (await service.ExcludeItemsAsync(zylinder.Id, [first])).Should().Be(1);
        await service.RedetectAsync(_libraryId);
        var again = await index.RunPassAsync();

        again.Folders.Should().Be(6);
        var all = await AllSeriesAsync();
        all.Single(s => s.Id == online.Id).State.Should().Be(SeriesState.Dismissed, "„Keine Serie“ bleibt über die neue Erkennung");
        all.Single(s => s.Id == zylinder.Id).ItemCount.Should().Be(20);
        (await service.GetItemsAsync(zylinder.Id, includeExcluded: true)).Single(i => i.FileId == first).Origin.Should().Be(SeriesItemOrigin.Excluded);

        // ein neues Foto im Ordner: nur dieser Ordner wird neu erkannt
        File.WriteAllBytes(Path.Combine(_fx.LibraryRoot, "Drohne", "100_0002", "p_021.jpg"), CaptureTestFiles.Jpeg("DJI", "FC3170", T0.AddMinutes(10).AddSeconds(42)));
        await _fx.CreateScanService().ScanAsync(_libraryId, ScanMode.Incremental, null, CancellationToken.None);
        await using (var ctx = _fx.CreateContext())
        {
            var added = await ctx.Files.SingleAsync(f => f.Name == "p_021.jpg");
            (added.CapturedAt, added.CameraModel) = (T0.AddMinutes(10).AddSeconds(42), "DJI FC3170");
            await ctx.SaveChangesAsync();
        }

        var third = await index.RunPassAsync();
        third.Folders.Should().Be(1);
        (await AllSeriesAsync()).Single(s => s.Id == zylinder.Id).ItemCount.Should().Be(21, "22 Fotos, eines ausgenommen");
    }

    [Fact]
    public async Task Abfragen_und_Aktionen_fuer_Teil_B()
    {
        using var index = Index();
        await index.RunPassAsync();
        var service = Service(index);
        var zylinder = await SeriesInAsync("Drohne/100_0002");
        var online = await SeriesInAsync("Drohne/100_0003");
        var items = (await service.GetItemsAsync(zylinder.Id)).Select(i => i.FileId).ToList();

        var marks = await service.GetMarksAsync([.. items, 999_999]);
        marks.Should().HaveCount(21);
        marks[items[0]].Should().Match<SeriesMark>(m => m.IsCover && m.IsOffered && m.Kind == SeriesKind.Panorama && m.ItemCount == 21 && m.Projection == PanoramaProjection.Cylindrical);
        marks[items[1]].IsCover.Should().BeFalse();
        (await service.GetSameSeriesAsync(items[5])).Should().Equal(items);

        var overview = await service.GetOverviewAsync(new SeriesScope(_libraryId));
        overview.ByKind[SeriesKind.Panorama].Should().Be(3);
        overview.PanoramaByProjection.Should().Contain(new KeyValuePair<PanoramaProjection, int>(PanoramaProjection.Spherical360, 1));
        (overview.New, overview.Open, overview.Merged, overview.FoldersNotLocal).Should().Be((2, 2, 1, 1));
        (await service.CountNewAsync(_libraryId)).Should().Be(2);

        await service.MarkSeenAsync(zylinder.Id);
        (await service.CountNewAsync(_libraryId)).Should().Be(1, "gesehen zählt nicht mehr als neu");
        await service.DismissAsync(online.Id);
        (await service.ListAsync(new SeriesQuery(new SeriesScope(_libraryId), State: SeriesStateFilter.Dismissed))).Select(s => s.Id).Should().Equal(online.Id);
        var dismissedItems = await service.GetSameSeriesAsync((await service.GetItemsAsync(online.Id))[0].FileId);
        (await service.GetMarksAsync(dismissedItems)).Values.Should().OnlyContain(m => !m.IsOffered, "verworfen: kein Rahmen, kein Ein-Klick");
        await service.RestoreAsync(online.Id);
        (await service.GetAsync(online.Id))!.State.Should().Be(SeriesState.Seen);

        var other = (await _fx.FindFileAsync("x_000.jpg"))!.Id; // Export-Ordner: nicht im Ordner der Serie
        (await service.AddItemsAsync(zylinder.Id, [other])).Should().Be(0, "eine Serie bleibt in einem Ordner");
        (await service.ExcludeItemsAsync(zylinder.Id, [items[0]])).Should().Be(1);
        (await service.GetAsync(zylinder.Id))!.CoverFileId.Should().Be(items[1], "das Titelbild rückt nach");
        (await service.AddItemsAsync(zylinder.Id, [items[0]])).Should().Be(1, "ein herausgenommenes kommt als „hinzugefügt“ zurück");
        (await service.GetItemsAsync(zylinder.Id, includeExcluded: true)).Single(i => i.FileId == items[0]).Origin.Should().Be(SeriesItemOrigin.Added);

        var request = (await service.CreateMergeRequestAsync(zylinder.Id))!;
        request.FileIds.Should().BeEquivalentTo(items);
        (request.Method, request.Options!.Projection, request.SeriesId, request.Quiet, request.Background).Should().Be((MergeMethod.Panorama, PanoramaProjection.Cylindrical, zylinder.Id, false, false));
        (await service.CreateMergeRequestAsync(zylinder.Id, background: true))!.Background.Should().BeTrue();
        _changed.Should().Contain(m => m.Kind == SeriesChangeKind.State).And.Contain(m => m.Kind == SeriesChangeKind.Items);
    }

    [Fact]
    public async Task Gibt_die_Spur_nach_jedem_Ordner_ab_wenn_Wichtigeres_wartet_und_ruht_bei_Vorrang_des_Benutzers()
    {
        var foreground = new ForegroundWork();
        using var planner = new BackgroundPlanner(foreground: foreground);
        using var index = Index(planner);

        // Benutzer wartet auf eine Arbeit (Lightbox): die Erkennung beginnt nicht
        var claim = foreground.Begin(ForegroundNeed.Cpu, "Lightbox");
        var pass = index.RunPassAsync();
        await Task.Delay(700);
        pass.IsCompleted.Should().BeFalse();
        _probe.Paths.Should().BeEmpty("kein Dateikopf, solange der Benutzer Vorrang hat");
        planner.GetState(BackgroundJob.Series).Wait.Should().Be(BackgroundWait.Foreground);
        claim.Dispose();

        // eine wichtigere Dateiaufgabe meldet sich: nach dem laufenden Ordner gibt die Erkennung ab
        var dates = planner.AcquireAsync(BackgroundJob.CaptureDates, CancellationToken.None);
        var lease = await dates.WaitAsync(TimeSpan.FromSeconds(30));
        lease.Dispose();
        var report = await pass.WaitAsync(TimeSpan.FromSeconds(60));
        report.Folders.Should().Be(6);
        report.LongestStretch.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Einstellungen_Serien_bleiben_auch_ohne_jede_Art_erhalten_und_steuern_die_Erkennung()
    {
        var store = new SeriesSettingsStore(_fx.ContextFactory);
        (await store.LoadAsync()).Should().Be(SeriesSettings.Default);

        await store.SaveAsync(SeriesSettings.Default with { Kinds = new HashSet<SeriesKind>(), MinPhotos = 4, BurstGapSeconds = 1.5 });
        var none = await store.LoadAsync();
        none.Kinds.Should().BeEmpty("„keine Art“ ist nicht „alle“");
        (none.MinPhotos, none.BurstGapSeconds).Should().Be((4, 1.5));
        using (var index = Index())
        {
            (await index.RunPassAsync()).SeriesChanged.Should().Be(0, "keine Art eingeschaltet");
        }

        await store.SaveAsync(SeriesSettings.Default with { Kinds = new HashSet<SeriesKind> { SeriesKind.Panorama } });
        (await store.LoadAsync()).Kinds.Should().BeEquivalentTo([SeriesKind.Panorama]);
        using (var index = Index())
        {
            (await index.RunPassAsync()).Folders.Should().Be(6, "andere Regeln = andere Ordner-Signatur: alles neu erkennen");
        }

        (await AllSeriesAsync()).Should().HaveCount(3).And.OnlyContain(s => s.Kind == SeriesKind.Panorama);
        await store.SaveAsync(SeriesSettings.Default with { Enabled = false });
        using var off = Index();
        await off.RedetectAsync();
        (await off.RunPassAsync()).Should().Be(SeriesPassReport.Empty, "ausgeschaltet");
    }
    // ------------------------------------------------------------------ Befunde der Prüfung (Nachtrag 0.5.54)

    /// <summary>Hand-Ordner mit Fotos zu den Zeiten <paramref name="offsets"/> (Sekunden ab <paramref name="start"/>), eingelesen, Katalogwerte gesetzt.</summary>
    private async Task<List<int>> AddHandFolderAsync(string folder, IReadOnlyList<double> offsets, DateTime start)
    {
        Write(folder, offsets.Count, i => CaptureTestFiles.Jpeg("TestPhone", "X1", start.AddSeconds(offsets[i])), ".jpg");
        await _fx.CreateScanService().ScanAsync(_libraryId, ScanMode.Incremental, null, CancellationToken.None);
        var folderId = await FolderIdAsync(folder);
        await using var ctx = _fx.CreateContext();
        var files = await ctx.Files.Where(f => f.FolderId == folderId).OrderBy(f => f.Name).ToListAsync();
        for (var i = 0; i < files.Count; i++)
        {
            (files[i].CapturedAt, files[i].CameraModel, files[i].Width, files[i].Height, files[i].CapturedAtSource) =
                (start.AddSeconds(offsets[i]), "TestPhone X1", 4000, 3000, CaptureDateSource.Exif);
        }

        await ctx.SaveChangesAsync();
        return files.Select(f => f.Id).ToList();
    }

    private SeriesIndexService Index(IFileMetadataProbe probe, IThumbnailOverlapProbe? overlap = null) => new(
        _fx.ContextFactory, new SeriesSettingsStore(_fx.ContextFactory), null, null, probe, overlap, thumbnails: null, _fx.Messenger);

    [Fact]
    public async Task Ein_wieder_aufgenommenes_Foto_das_spaeter_fehlt_stoppt_die_Erkennung_nicht()
    {
        using var index = Index();
        await index.RunPassAsync();
        var service = Service(index);
        var kugel = await SeriesInAsync("Drohne/100_0001");
        var photo = (await service.GetItemsAsync(kugel.Id))[3].FileId;
        await service.ExcludeItemsAsync(kugel.Id, [photo]);
        (await service.AddItemsAsync(kugel.Id, [photo])).Should().Be(1, "wieder aufgenommen = „hinzugefügt“ (Origin 1)");
        await using (var ctx = _fx.CreateContext())
        {
            (await ctx.Files.FindAsync(photo))!.Missing = true;
            await ctx.SaveChangesAsync();
        }

        await service.RedetectAsync(_libraryId);
        var report = await index.RunPassAsync();

        report.Folders.Should().Be(6, "die Ergebnis-Suche überspringt das fehlende Foto statt mit KeyNotFoundException alle weiteren Ordner aufzuhalten");
        (await AllSeriesAsync()).Should().HaveCount(3);
    }

    [Fact]
    public async Task Ein_unerwarteter_Fehler_in_einem_Ordner_haelt_die_uebrigen_nicht_auf_und_der_Ordner_kommt_spaeter_wieder()
    {
        var kugelFolder = Path.Combine(_fx.LibraryRoot, "Drohne", "100_0001") + Path.DirectorySeparatorChar;
        var probe = new HookProbe { OnRead = path => path.StartsWith(kugelFolder, StringComparison.OrdinalIgnoreCase) ? throw new InvalidOperationException("Testfehler") : (object?)null };
        using var index = Index(probe);

        var first = await index.RunPassAsync();

        first.Folders.Should().Be(6, "der Fehler bleibt im Ordner, die übrigen laufen weiter");
        (await AllSeriesAsync()).Should().HaveCount(2, "100_0002 und 100_0003 erkannt, 100_0001 nicht");
        await using (var ctx = _fx.CreateContext())
        {
            (await ctx.SeriesFolderScans.CountAsync()).Should().Be(5, "der gescheiterte Ordner bekommt keinen Stand");
        }

        (await index.RunPassAsync()).Folders.Should().Be(1, "der nächste Durchgang versucht ihn noch einmal — und nur ihn");
        probe.OnRead = null;
        (await index.RunPassAsync()).Folders.Should().Be(1);
        (await SeriesInAsync("Drohne/100_0001")).SuggestedProjection.Should().Be(PanoramaProjection.Spherical360);
        (await index.RunPassAsync()).Folders.Should().Be(0, "keine Endlosschleife");
    }

    [Fact]
    public async Task Ein_Ordner_der_immer_wieder_scheitert_ruht_bis_zur_naechsten_Sitzung()
    {
        var kugelFolder = Path.Combine(_fx.LibraryRoot, "Drohne", "100_0001") + Path.DirectorySeparatorChar;
        var probe = new HookProbe { OnRead = path => path.StartsWith(kugelFolder, StringComparison.OrdinalIgnoreCase) ? throw new InvalidOperationException("Testfehler") : (object?)null };
        using (var index = Index(probe))
        {
            for (var pass = 1; pass <= SeriesIndexService.MaxFolderFailures; pass++)
            {
                await index.RunPassAsync();
            }

            (await index.RunPassAsync()).Folders.Should().Be(0, "nach drei Fehlschlägen kein Dauer-Neuversuch in dieser Sitzung");
        }

        probe.OnRead = null;
        using var next = Index(probe); // neue Sitzung
        (await next.RunPassAsync()).Folders.Should().Be(2, "der ruhende Ordner (ohne Stand) und der Ordner mit Platzhaltern");
        (await SeriesInAsync("Drohne/100_0001")).SuggestedProjection.Should().Be(PanoramaProjection.Spherical360);
    }

    [Fact]
    public async Task Hinzufuegen_nimmt_nur_vorhandene_Einzelbilder_und_nicht_Ergebnisse_oder_Fassungen()
    {
        using var index = Index();
        await index.RunPassAsync();
        var service = Service(index);
        var zylinder = await SeriesInAsync("Drohne/100_0002");
        var items = (await service.GetItemsAsync(zylinder.Id)).Select(i => i.FileId).ToList();
        await service.ExcludeItemsAsync(zylinder.Id, [items[0], items[1], items[2]]);
        await using (var ctx = _fx.CreateContext())
        {
            (await ctx.Files.FindAsync(items[0]))!.Missing = true;
            ctx.PhotoVariants.Add(new PhotoVariant { FileId = items[1], OriginalFileId = items[5], Tools = "upscale", CreatedAtUtc = DateTime.UtcNow, BatchId = 0 });
            ctx.MergedPhotos.Add(new MergedPhoto { FileId = items[2], Method = MergeMethod.Panorama, SourceCount = 2, Tools = "merge:panorama", RecipeJson = "{}", CreatedAtUtc = DateTime.UtcNow, BatchId = 0 });
            await ctx.SaveChangesAsync();
        }

        (await service.AddItemsAsync(zylinder.Id, [items[0], items[1], items[2]])).Should().Be(0, "fehlende Datei, Fassung und Ergebnis gehören in keine Serie");
        (await service.GetItemsAsync(zylinder.Id, includeExcluded: true)).Where(i => i.Origin == SeriesItemOrigin.Excluded).Should().HaveCount(3);
    }

    [Fact]
    public async Task Hinzufuegen_nimmt_das_Foto_aus_der_anderen_Serie_und_neu_erkennen_laesst_es_dort()
    {
        var ids = await AddHandFolderAsync("Handy/Serien", [0, 1, 2, 100, 101, 102], T0.AddHours(2));
        using var index = Index();
        await index.RunPassAsync();
        var service = Service(index);
        var marks = await service.GetMarksAsync(ids);
        var a = marks[ids[0]].SeriesId;
        var b = marks[ids[3]].SeriesId;
        a.Should().NotBe(b, "zwei Serienbilder im selben Ordner");

        (await service.AddItemsAsync(b, [ids[0]])).Should().Be(1);

        (await service.GetItemsAsync(a)).Select(i => i.FileId).Should().Equal([ids[1], ids[2]], "ein Foto gehört höchstens einer Serie — aus A herausgenommen");
        (await service.GetAsync(a))!.ItemCount.Should().Be(2);
        (await service.GetAsync(b))!.ItemCount.Should().Be(4);

        await service.RedetectAsync(_libraryId);
        await index.RunPassAsync();

        (await service.GetMarksAsync([ids[0]]))[ids[0]].SeriesId.Should().Be(b, "„hinzugefügt“ geht vor „erkannt“ — die Handarbeit bleibt");
        (await service.GetItemsAsync(a)).Select(i => i.FileId).Should().NotContain(ids[0]);
        (await service.GetItemsAsync(b)).Select(i => i.FileId).Should().Contain(ids[0]);
    }

    [Fact]
    public async Task Fuer_eine_verworfene_Serie_wird_kein_vorhandenes_Ergebnis_verknuepft()
    {
        using var index = Index();
        await index.RunPassAsync();
        var service = Service(index);
        var kugel = await SeriesInAsync("Drohne/100_0001");
        await using (var ctx = _fx.CreateContext())
        {
            ctx.MergedPhotoSources.RemoveRange(ctx.MergedPhotoSources);
            ctx.MergedPhotos.RemoveRange(ctx.MergedPhotos);
            await ctx.SaveChangesAsync();
        }

        await service.DismissAsync(kugel.Id);
        await service.RedetectAsync(_libraryId);
        var report = await index.RunPassAsync();

        report.ExistingResults.Should().Be(0, "„Keine Serie“ — das breite Bild bleibt ein gewöhnliches Foto");
        await using (var ctx = _fx.CreateContext())
        {
            (await ctx.MergedPhotos.CountAsync()).Should().Be(0);
        }
    }

    [Fact]
    public async Task Eine_gesperrte_Datei_holt_die_naechste_Sitzung_nach()
    {
        var locked = Path.Combine(_fx.LibraryRoot, "Drohne", "100_0002", "p_005.jpg");
        using (var first = Index())
        {
            using var hold = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            await first.RunPassAsync();
        }

        await using (var ctx = _fx.CreateContext())
        {
            (await ctx.FileCaptureDetails.CountAsync()).Should().Be(46, "die gesperrte Datei wird nicht als „nichts gefunden“ gemerkt");
        }

        using var next = Index(); // neue Sitzung
        var report = await next.RunPassAsync();

        report.Folders.Should().Be(2, "der Ordner mit Platzhaltern (wie bisher) und der mit der gesperrten Datei");
        await using (var ctx = _fx.CreateContext())
        {
            (await ctx.FileCaptureDetails.CountAsync()).Should().Be(47);
        }

        (await next.RunPassAsync()).Folders.Should().Be(0, "in derselben Sitzung nicht noch einmal");
    }

    [Fact]
    public async Task Eine_ausgefallene_Bildpruefung_holt_die_naechste_Sitzung_nach()
    {
        await AddHandFolderAsync("Handy/Burst", [0, 1, 2, 3], T0.AddHours(3));

        // ganz ohne Bildprüfung (kein Dienst) gibt es nichts nachzuholen
        using (var without = Index())
        {
            await without.RunPassAsync();
        }

        using (var again = Index())
        {
            (await again.RunPassAsync()).Folders.Should().Be(1, "nur der Ordner mit Platzhaltern");
        }

        using (var reset = Index())
        {
            await reset.RedetectAsync(_libraryId);
        }

        var offline = new OffOverlapProbe();
        using (var first = Index(_probe, offline))
        {
            await first.RunPassAsync();
        }

        offline.Calls.Should().Be(0, "Hilfsprozess nicht verfügbar");
        using var next = Index(_probe, offline); // neue Sitzung
        var report = await next.RunPassAsync();

        report.Folders.Should().Be(2, "der Ordner mit Platzhaltern (wie bisher) und der ohne Bildprüfung");
        (await next.RunPassAsync()).Folders.Should().Be(0, "in derselben Sitzung nicht noch einmal");
    }

    [Fact]
    public async Task Eine_gleichzeitige_Aenderung_des_Benutzers_ueberschreibt_der_Abgleich_nicht()
    {
        using var index = Index();
        await index.RunPassAsync();
        var service = Service(index);
        var zylinder = await SeriesInAsync("Drohne/100_0002");
        var first = (await service.GetItemsAsync(zylinder.Id))[0].FileId;
        var folderId = zylinder.FolderId;
        await using (var ctx = _fx.CreateContext())
        {
            // Dateiköpfe neu lesen lassen, damit der Probe im Ordner wieder gerufen wird
            ctx.FileCaptureDetails.RemoveRange(ctx.FileCaptureDetails.Where(d => ctx.Files.Any(f => f.Id == d.FileId && f.FolderId == folderId)));
            await ctx.SaveChangesAsync();
        }

        await service.RedetectAsync(_libraryId);
        var last = Path.Combine(_fx.LibraryRoot, "Drohne", "100_0002", "p_020.jpg");
        Task? user = null;
        var probe = new HookProbe
        {
            OnRead = path =>
            {
                if (user is null && string.Equals(path, last, StringComparison.OrdinalIgnoreCase))
                {
                    // „herausnehmen“ des Benutzers ist schon unterwegs (hält die Schreibsperre), als die Erkennung den Ordner abgleicht
                    var connection = _fx.ContextFactory.OpenSqliteConnection();
                    var tx = connection.BeginTransaction();
                    user = Task.Run(async () =>
                    {
                        await Task.Delay(1500);
                        using (var cmd = connection.CreateCommand())
                        {
                            cmd.Transaction = tx;
                            cmd.CommandText = $"UPDATE PhotoSeriesItems SET Origin = 2 WHERE SeriesId = {zylinder.Id} AND FileId = {first};";
                            cmd.ExecuteNonQuery();
                        }

                        tx.Commit();
                        tx.Dispose();
                        connection.Dispose();
                    });
                }

                return null;
            },
        };
        using var racing = Index(probe);

        await racing.RunPassAsync();
        await user!;

        (await service.GetItemsAsync(zylinder.Id, includeExcluded: true)).Single(i => i.FileId == first).Origin
            .Should().Be(SeriesItemOrigin.Excluded, "der Abgleich liest den gespeicherten Stand in seiner Schreib-Transaktion");
    }

    [Fact]
    public async Task Herausnehmen_zieht_die_Zeitspanne_nach_und_der_Stapel_plant_nur_offene_Serien()
    {
        using var index = Index();
        await index.RunPassAsync();
        var service = Service(index);
        var kugel = await SeriesInAsync("Drohne/100_0001"); // mit vorhandenem Ergebnis: zusammengefügt
        var zylinder = await SeriesInAsync("Drohne/100_0002");
        var online = await SeriesInAsync("Drohne/100_0003");
        var items = (await service.GetItemsAsync(zylinder.Id)).Select(i => i.FileId).ToList();

        await service.ExcludeItemsAsync(zylinder.Id, [items[0], items[^1]]);

        var after = (await service.GetAsync(zylinder.Id))!;
        (after.FirstCapturedAt, after.LastCapturedAt).Should().Be((T0.AddMinutes(10).AddSeconds(2), T0.AddMinutes(10).AddSeconds(38)), "erstes und letztes Foto herausgenommen");

        await service.DismissAsync(online.Id);
        var batch = new SeriesBatchMerge(service, new SettingsOnlyMerge(), new SeriesSettingsStore(_fx.ContextFactory), null!);
        var plan = await batch.PlanAsync([kugel.Id, zylinder.Id, online.Id]);

        plan.Series.Should().Be(1, "zusammengefügte und verworfene Serien zählen nicht mit");
        plan.Groups.Sum(g => g.Count).Should().Be(1);
        plan.Photos.Should().Be(19);
        (plan.Source, plan.FromRaw, plan.Format, plan.Size).Should().Be((MergeSourceChoice.Auto, 0, MergeOutputFormat.Jpeg, MergeSize.Full), "JPEG-Serie, Vorauswahl aus den Einstellungen");
    }

    [Fact]
    public async Task Geloestes_eigenes_Ergebnis_ist_wieder_ein_gewoehnliches_Foto_und_wird_nicht_wieder_zugeordnet()
    {
        using var index = Index();
        await index.RunPassAsync();
        var service = Service(index);
        var kugel = await SeriesInAsync("Drohne/100_0001");
        var export = (await _fx.FindFileAsync("x_000.jpg"))!;
        (await service.GetAsync(kugel.Id))!.IsMerged.Should().BeTrue();
        _changed.Clear();

        (await service.DetachExternalResultAsync(export.Id)).Should().BeTrue();

        (await service.GetAsync(kugel.Id))!.IsMerged.Should().BeFalse("die Serie ist sofort wieder offen");
        _changed.Should().Contain(m => m.Kind == SeriesChangeKind.State && m.SeriesIds.Contains(kugel.Id));
        await index.RedetectAsync();
        var again = await index.RunPassAsync();
        again.ExistingResults.Should().Be(0, "die gelöste Datei kommt nie wieder als vorhandenes Ergebnis");
        await using var ctx = _fx.CreateContext();
        var tomb = await ctx.MergedPhotos.AsNoTracking().SingleAsync();
        (tomb.FileId, tomb.SeriesId, tomb.Tools).Should().Be((export.Id, (int?)null, Lumora.Services.Merge.MergedPhotoInfo.RejectedExternalTools));
        (await ctx.MergedPhotoSources.CountAsync()).Should().Be(0);
        (await service.GetAsync((await SeriesInAsync("Drohne/100_0001")).Id))!.IsMerged.Should().BeFalse();

        // wieder ein gewöhnliches Foto: Stufe A der Erkennung sieht es wieder (nur die Suche nach vorhandenen Ergebnissen lässt es aus)
        using var connection = _fx.ContextFactory.OpenSqliteConnection();
        var exportFolder = Path.Combine(_fx.LibraryRoot, "Export");
        SeriesCatalog.LoadPhotos(connection, await FolderIdAsync("Export"), exportFolder).Should().Contain(r => r.Photo.FileId == export.Id);
    }

    /// <summary>Merge-Dienst nur mit Einstellungen (der Stapel-Plan fragt Quelle, Format und Größe ab; ohne lesbare Dateien bleibt es JPEG).</summary>
    private sealed class SettingsOnlyMerge : Lumora.Imaging.Merge.IMergeService
    {
        public Task<MergeAvailability> GetAvailabilityAsync(CancellationToken ct = default) => Task.FromResult(new MergeAvailability(false, "Test", null));

        public Task<MergeAnalysis> AnalyzeAsync(IReadOnlyList<int> fileIds, CancellationToken ct = default)
            => Task.FromResult(new MergeAnalysis([], [], 1, false, [], MergeMethod.Panorama, PanoramaProjection.Auto, [], 0, 0,
                new MergeSourceSummary(MergeSourceChoice.Auto, MergeSourceChoice.Jpeg, fileIds.Count, 0, 0, fileIds.Count, new MergeNote("source:jpeg-only", "Nur JPEG"))));

        public IMergePreviewSession OpenPreviewSession(MergeRequest request) => throw new NotSupportedException();

        public Task<MergeSettings> LoadSettingsAsync(CancellationToken ct = default) => Task.FromResult(MergeSettings.Default);

        public Task SaveSettingsAsync(MergeSettings settings, CancellationToken ct = default) => Task.CompletedTask;

        public Task RememberColorBoostAsync(int percent, CancellationToken ct = default) => Task.CompletedTask;

        public Task RememberSphereFormAsync(MergeSphereForm form, CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>Probe mit Haken vor dem Lesen (Fehler einspeisen, gleichzeitige Änderung auslösen).</summary>
    private sealed class HookProbe : IFileMetadataProbe
    {
        private readonly FileMetadataProbe _inner = new();

        public Func<string, object?>? OnRead { get; set; }

        public FileMetadata Read(string path)
        {
            OnRead?.Invoke(path);
            return _inner.Read(path);
        }
    }

    /// <summary>Bildprüfung ohne Hilfsprozess.</summary>
    private sealed class OffOverlapProbe : IThumbnailOverlapProbe
    {
        public int Calls { get; private set; }

        public bool IsAvailable => false;

        public Task<IReadOnlyList<Lumora.Imaging.Protocol.OverlapMeasurement?>> MeasureAsync(IReadOnlyList<Lumora.Imaging.Protocol.OverlapPair> pairs, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<Lumora.Imaging.Protocol.OverlapMeasurement?>>([.. pairs.Select(_ => (Lumora.Imaging.Protocol.OverlapMeasurement?)null)]);
        }

        public Task ReleaseAsync() => Task.CompletedTask;
    }

    /// <summary>Probe, der nur mitschreibt, welche Dateien gelesen werden (und dann wirklich liest).</summary>
    private sealed class SpyProbe : IFileMetadataProbe
    {
        private readonly FileMetadataProbe _inner = new();

        public List<string> Paths { get; } = [];

        public FileMetadata Read(string path)
        {
            lock (Paths)
            {
                Paths.Add(path);
            }

            return _inner.Read(path);
        }
    }
}
