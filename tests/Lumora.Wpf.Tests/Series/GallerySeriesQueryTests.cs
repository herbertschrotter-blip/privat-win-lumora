using System.IO;
using Microsoft.EntityFrameworkCore;
using Lumora.Domain.Entities;
using Lumora.Domain.Enums;
using Lumora.Gallery.Data;
using Lumora.Imaging.Series;
using Lumora.Wpf.Tests.ArchiveTarget;

namespace Lumora.Wpf.Tests.Series;

/// <summary>
/// Serien in der Galerie-SQL (ADR-0078 Punkt 9, Stufe 2 Teil B): Filter „Serien“ (Mitglieder bzw. eine Kachel je Serie, Zustand
/// abgeleitet), geöffnete Serie (mit/ohne herausgenommene), „Quellen einklappen“ nur mit Ergebnis im Bereich — und ohne Ergebnisse
/// bleibt der Abfrageplan wie vor Stufe 2.
/// </summary>
public sealed class GallerySeriesQueryTests : IAsyncLifetime
{
    private ArchiveTestDb _db = null!;
    private GalleryPageSource _source = null!;
    private Folder _folder = null!;
    private Folder _other = null!;
    private readonly List<int> _files = [];
    private int _seriesId;

    public async Task InitializeAsync()
    {
        _db = await ArchiveTestDb.CreateAsync();
        _folder = await _db.AddFolderAsync(_db.ArchiveRootId, Path.Combine(_db.ArchiveDir, "100_0001"));
        _other = await _db.AddFolderAsync(_db.ArchiveRootId, Path.Combine(_db.ArchiveDir, "Export"));
        for (var i = 0; i < 5; i++)
        {
            _files.Add((await _db.AddFileAsync(_folder, $"p_{i}.jpg")).Id);
        }

        await using var ctx = _db.Factory.Create();
        var series = new PhotoSeries
        {
            LibraryId = _db.LibraryId,
            FolderId = _folder.Id,
            Kind = SeriesKind.Panorama,
            SuggestedMethod = MergeMethod.Panorama,
            SuggestedProjection = PanoramaProjection.Vertical,
            Confidence = 0.8,
            ReasonsJson = "[\"dji-folder\"]",
            ItemCount = 3,
            CoverFileId = _files[0],
            Signature = "test",
            State = SeriesState.New,
            DetectorVersion = SeriesLimits.DetectorVersion,
            DetectedAtUtc = DateTime.UtcNow,
            ChangedAtUtc = DateTime.UtcNow,
        };
        ctx.PhotoSeries.Add(series);
        await ctx.SaveChangesAsync();
        _seriesId = series.Id;
        for (var i = 0; i < 4; i++)
        {
            ctx.PhotoSeriesItems.Add(new PhotoSeriesItem { SeriesId = series.Id, FileId = _files[i], Position = i, Origin = i == 3 ? SeriesItemOrigin.Excluded : SeriesItemOrigin.Detected });
        }

        await ctx.SaveChangesAsync();
        _source = new GalleryPageSource(_db.Factory);
        _source.Open();
    }

    public Task DisposeAsync()
    {
        _source.Dispose();
        _db.Dispose();
        return Task.CompletedTask;
    }

    private GalleryQuery Query(GallerySeriesFilter? series = null, bool collapse = false, int? folderId = null, bool subfolders = true)
        => new(_db.LibraryId, new GalleryFilterState { Series = series }, null, folderId, subfolders) { CollapseMergedSources = collapse };

    private async Task<List<int>> IdsAsync(GalleryQuery query)
        => (await _source.LoadPageAsync(query, 0, 100, 0, CancellationToken.None)).Select(r => r.Id).OrderBy(i => i).ToList();

    private async Task AddResultAsync(Folder folder)
    {
        var result = await _db.AddFileAsync(folder, "p_0_panorama.jpg");
        await using var ctx = _db.Factory.Create();
        ctx.MergedPhotos.Add(new MergedPhoto { FileId = result.Id, Method = MergeMethod.Panorama, SourceCount = 3, SeriesId = null, Tools = "lumora", RecipeJson = "{}", CreatedAtUtc = DateTime.UtcNow, BatchId = 0 });
        for (var i = 0; i < 3; i++)
        {
            ctx.MergedPhotoSources.Add(new MergedPhotoSource { ResultFileId = result.Id, SourceFileId = _files[i], Position = i });
        }

        await ctx.SaveChangesAsync();
    }

    [Fact]
    public async Task Filter_zeigt_Mitglieder_bzw_das_Titelbild_im_abgeleiteten_Zustand()
    {
        (await IdsAsync(Query(new GallerySeriesFilter(null, SeriesStateFilter.Open, OneTilePerSeries: false)))).Should().Equal(_files.Take(3), "die herausgenommene vierte zählt nicht");
        (await IdsAsync(Query(new GallerySeriesFilter(null, SeriesStateFilter.Open, OneTilePerSeries: true)))).Should().Equal(_files[0]);
        (await IdsAsync(Query(new GallerySeriesFilter([SeriesKind.Burst], SeriesStateFilter.All, false)))).Should().BeEmpty("andere Art");
        (await IdsAsync(Query(new GallerySeriesFilter([], SeriesStateFilter.All, false)))).Should().BeEmpty("keine Art gewählt = keine Serie, nicht alle");
        (await IdsAsync(Query(new GallerySeriesFilter(null, SeriesStateFilter.Merged, false)))).Should().BeEmpty();
        (await _source.GetTotalCountAsync(Query(new GallerySeriesFilter(null, SeriesStateFilter.New, true)), CancellationToken.None)).Should().Be(1);

        await AddResultAsync(_other);

        (await IdsAsync(Query(new GallerySeriesFilter(null, SeriesStateFilter.Open, false)))).Should().BeEmpty("„zusammengefügt“ ist abgeleitet (≥ die Hälfte als Quellen)");
        (await IdsAsync(Query(new GallerySeriesFilter(null, SeriesStateFilter.Merged, true)))).Should().Equal(_files[0]);

        // geöffnete Serie: ihre Fotos, beim Anpassen auch die herausgenommenen
        (await IdsAsync(Query(new GallerySeriesFilter(SeriesId: _seriesId)))).Should().Equal(_files.Take(3));
        (await IdsAsync(Query(new GallerySeriesFilter(SeriesId: _seriesId, IncludeExcluded: true)))).Should().Equal(_files.Take(4));

        await using var ctx = _db.Factory.Create();
        var s = await ctx.PhotoSeries.FindAsync(_seriesId);
        s!.State = SeriesState.Dismissed;
        await ctx.SaveChangesAsync();
        (await IdsAsync(Query(new GallerySeriesFilter(null, SeriesStateFilter.All, false)))).Should().BeEmpty("„Alle“ ohne verworfene");
        (await IdsAsync(Query(new GallerySeriesFilter(null, SeriesStateFilter.Dismissed, false)))).Should().Equal(_files.Take(3));
    }

    [Fact]
    public async Task Quellen_einklappen_nur_mit_Ergebnis_im_Bereich_und_nicht_neben_dem_Serien_Filter()
    {
        await AddResultAsync(_other);
        var all = await IdsAsync(Query());
        all.Should().HaveCount(6);

        var collapsed = await IdsAsync(Query(collapse: true));
        collapsed.Should().NotContain(_files.Take(3), "Quellen eines Ergebnisses im Bereich (Bibliothek)").And.HaveCount(3);
        (await _source.GetTotalCountAsync(Query(collapse: true), CancellationToken.None)).Should().Be(3, "Zählung und Seite stimmen überein");

        (await IdsAsync(Query(collapse: true, folderId: _folder.Id, subfolders: false))).Should().HaveCount(5, "das Ergebnis liegt in einem anderen Ordner — nichts einklappen");
        (await IdsAsync(Query(collapse: true, folderId: _other.Id, subfolders: false))).Should().HaveCount(1);
        (await IdsAsync(Query(new GallerySeriesFilter(null, SeriesStateFilter.Merged, false), collapse: true))).Should().Equal(_files.Take(3), "der Filter „Serien“ zeigt die Quellen immer");
    }

    [Fact]
    public async Task Quellen_einklappen_versteckt_keine_Treffer_von_Suche_und_Filtern_die_das_Ergebnis_nicht_teilt()
    {
        // Nachtrag 0.5.54: den Dateinamen eines Einzelbilds suchen ergab mit „Quellen einklappen“ (Standard an) 0 Treffer
        await AddResultAsync(_other);
        var search = new GalleryQuery(_db.LibraryId, GalleryFilterState.None, "p_1") { CollapseMergedSources = true };
        (await IdsAsync(search)).Should().Contain(_files[1], "der Suchbegriff trifft die Quelle, nicht das Ergebnis");
        (await _source.GetTotalCountAsync(search, CancellationToken.None)).Should().BeGreaterThan(0);

        // „Nur Favoriten“: die Quelle ist Favorit, das Ergebnis nicht — nicht einklappen; ist das Ergebnis auch Favorit, schon
        await using (var ctx = _db.Factory.Create())
        {
            var source = await ctx.Files.FindAsync(_files[1]);
            source!.IsFavorite = true;
            await ctx.SaveChangesAsync();
        }

        var favorites = new GalleryQuery(_db.LibraryId, new GalleryFilterState(FavoritesOnly: true), null) { CollapseMergedSources = true };
        (await IdsAsync(favorites)).Should().Equal(_files[1]);
        await using (var ctx = _db.Factory.Create())
        {
            var result = await ctx.Files.SingleAsync(f => f.Name == "p_0_panorama.jpg");
            result.IsFavorite = true;
            await ctx.SaveChangesAsync();
        }

        (await IdsAsync(favorites)).Should().NotContain(_files[1], "jetzt steht das Ergebnis an ihrer Stelle").And.HaveCount(1);
    }

    [Fact]
    public void Quellen_einklappen_nie_neben_Tag_Personen_Kategorie_Motiv_und_Ortsfilter()
    {
        var plain = Query(collapse: true);
        GalleryPageSource.CollapsesSources(plain).Should().BeTrue();
        GalleryPageSource.CollapsesSources(plain with { SearchTerm = "p_1" }).Should().BeFalse();
        GalleryPageSource.CollapsesSources(plain with { TagIds = [1] }).Should().BeFalse();
        GalleryPageSource.CollapsesSources(plain with { TagMode = GalleryTagMode.None }).Should().BeFalse();
        GalleryPageSource.CollapsesSources(plain with { PersonFilter = new GalleryPersonFilter([1], GalleryPersonMode.Any) }).Should().BeFalse();
        GalleryPageSource.CollapsesSources(plain with { CategoryFilters = [new GalleryCategoryFilter(1, [2], false)] }).Should().BeFalse();
        GalleryPageSource.CollapsesSources(plain with { MotifFilter = new GalleryMotifFilter([3]) }).Should().BeFalse();
        GalleryPageSource.CollapsesSources(plain with { ContentSearchIds = [] }).Should().BeFalse();
        GalleryPageSource.CollapsesSources(plain with { Filter = new GalleryFilterState { Place = new GalleryPlaceFilter([4], false) } }).Should().BeFalse();
        GalleryPageSource.CollapsesSources(plain with { Filter = new GalleryFilterState(Location: GalleryLocation.Inbox) }).Should().BeFalse("im Zweifel nicht");
        GalleryPageSource.CollapsesSources(plain with { Filter = new GalleryFilterState(GalleryMediaKind.Images, MinRating: 3) }).Should().BeTrue("das Ergebnis kann sie ebenso erfüllen");
    }

    [Fact]
    public async Task Ohne_Ergebnisse_bleibt_der_Abfrageplan_wie_ohne_Einklappen()
    {
        var plain = await _source.ExplainAsync(Query(), count: false, CancellationToken.None);
        var collapse = await _source.ExplainAsync(Query(collapse: true), count: false, CancellationToken.None);
        collapse.Should().Equal(plain, "ohne MergedPhotoSources hängt die Abfrage nichts an");

        var withSeries = await _source.ExplainAsync(Query(new GallerySeriesFilter(null, SeriesStateFilter.Open, true)), count: true, CancellationToken.None);
        withSeries.Should().NotContain(l => l.Contains("SCAN f", StringComparison.Ordinal) && l.Contains("PhotoSeries", StringComparison.Ordinal),
            "die Serien-Bedingung läuft nicht korreliert je Datei über die Serien-Tabelle");
    }
}
