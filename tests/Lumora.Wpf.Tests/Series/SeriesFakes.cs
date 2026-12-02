using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Series;
using Lumora.SeriesUi;
using Lumora.Services.Messaging;

namespace Lumora.Wpf.Tests.Series;

/// <summary>Serien-Dienst für die ViewModel-Tests der Oberfläche (ADR-0078 Stufe 2 Teil B): feste Antworten, Aufrufe gemerkt.</summary>
internal sealed class FakeSeriesService : ISeriesService
{
    public Dictionary<int, SeriesSummary> Series { get; } = new();

    public SeriesOverview Overview { get; set; } = new(new Dictionary<SeriesKind, int>(), new Dictionary<PanoramaProjection, int>(), 0, 0, 0, 0, 0, SeriesIndexStatus.Idle);

    public int NewCount { get; set; }

    public SeriesSettings Settings { get; set; } = SeriesSettings.Default;

    public List<int> Seen { get; } = [];

    public List<int> Dismissed { get; } = [];

    public List<int> Restored { get; } = [];

    public List<(int Series, IReadOnlyCollection<int> Files)> Excluded { get; } = [];

    public List<(int Series, IReadOnlyCollection<int> Files)> Added { get; } = [];

    public List<SeriesSettings> Saved { get; } = [];

    public List<SeriesQuery> Queries { get; } = [];

    public int Redetects { get; private set; }

    public static SeriesSummary Summary(int id, SeriesKind kind = SeriesKind.Panorama, PanoramaProjection? projection = PanoramaProjection.Spherical360, int count = 26,
        SeriesState state = SeriesState.New, bool merged = false, double confidence = 0.95, IReadOnlyList<string>? reasons = null)
        => new(id, 1, 10, kind, kind == SeriesKind.Panorama ? MergeMethod.Panorama : MergeMethod.Denoise, projection, confidence, count,
            new DateTime(2025, 6, 14, 10, 42, 5), new DateTime(2025, 6, 14, 10, 42, 56), "Testkamera X1",
            reasons ?? ["dji-folder", "gimbal-rows:8-8-8-2", "yaw-span:360", "same-camera"], 100 + id, "sig", state, merged, merged ? [999] : []);

    /// <summary>Serien-Marken je Datei (Lightbox-Rechtsklick, Nachtrag 0.5.59 W20).</summary>
    public Dictionary<int, SeriesMark> Marks { get; } = new();

    public Task<IReadOnlyDictionary<int, SeriesMark>> GetMarksAsync(IReadOnlyCollection<int> fileIds, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyDictionary<int, SeriesMark>>(Marks.Where(m => fileIds.Contains(m.Key)).ToDictionary(m => m.Key, m => m.Value));

    public Task<IReadOnlyList<SeriesSummary>> ListAsync(SeriesQuery query, CancellationToken ct = default)
    {
        Queries.Add(query);
        return Task.FromResult<IReadOnlyList<SeriesSummary>>(Series.Values.Where(s => query.Kinds is null || query.Kinds.Contains(s.Kind)).ToList());
    }

    public Task<SeriesSummary?> GetAsync(int seriesId, CancellationToken ct = default) => Task.FromResult(Series.GetValueOrDefault(seriesId));

    public Task<IReadOnlyList<SeriesItemInfo>> GetItemsAsync(int seriesId, bool includeExcluded = false, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SeriesItemInfo>>([new SeriesItemInfo(1, 0, null, SeriesItemOrigin.Detected), new SeriesItemInfo(2, 1, null, SeriesItemOrigin.Detected)]);

    public Task<IReadOnlyList<int>> GetSameSeriesAsync(int fileId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<int>>([1, 2]);

    public Task<SeriesOverview> GetOverviewAsync(SeriesScope scope, CancellationToken ct = default) => Task.FromResult(Overview);

    public Task<int> CountNewAsync(int libraryId, CancellationToken ct = default) => Task.FromResult(NewCount);

    public Task<IReadOnlySet<int>> GetCollapsedSourcesAsync(IReadOnlyCollection<int> fileIds, SeriesScope resultScope, CancellationToken ct = default)
        => Task.FromResult<IReadOnlySet<int>>(new HashSet<int>());

    public Task MarkSeenAsync(int seriesId, CancellationToken ct = default)
    {
        Seen.Add(seriesId);
        Series[seriesId] = Series[seriesId] with { State = SeriesState.Seen };
        return Task.CompletedTask;
    }

    public Task DismissAsync(int seriesId, CancellationToken ct = default)
    {
        Dismissed.Add(seriesId);
        Series[seriesId] = Series[seriesId] with { State = SeriesState.Dismissed };
        return Task.CompletedTask;
    }

    public Task RestoreAsync(int seriesId, CancellationToken ct = default)
    {
        Restored.Add(seriesId);
        Series[seriesId] = Series[seriesId] with { State = SeriesState.Seen };
        return Task.CompletedTask;
    }

    public Task<int> ExcludeItemsAsync(int seriesId, IReadOnlyCollection<int> fileIds, CancellationToken ct = default)
    {
        Excluded.Add((seriesId, fileIds));
        Series[seriesId] = Series[seriesId] with { ItemCount = Series[seriesId].ItemCount - fileIds.Count };
        return Task.FromResult(fileIds.Count);
    }

    public Task<int> AddItemsAsync(int seriesId, IReadOnlyCollection<int> fileIds, CancellationToken ct = default)
    {
        Added.Add((seriesId, fileIds));
        Series[seriesId] = Series[seriesId] with { ItemCount = Series[seriesId].ItemCount + fileIds.Count };
        return Task.FromResult(fileIds.Count);
    }

    public Task<MergeRequest?> CreateMergeRequestAsync(int seriesId, bool background = false, CancellationToken ct = default)
        => Task.FromResult<MergeRequest?>(Series.TryGetValue(seriesId, out var s) && SeriesService.IsBuilt(s.SuggestedMethod)
            ? new MergeRequest([1, 2, 3], s.SuggestedMethod, new MergeOptions(s.SuggestedProjection ?? PanoramaProjection.Auto), seriesId, Quiet: background, Background: background)
            : null);

    public Task<SeriesSettings> LoadSettingsAsync(CancellationToken ct = default) => Task.FromResult(Settings);

    public Task SaveSettingsAsync(SeriesSettings settings, CancellationToken ct = default)
    {
        Saved.Add(settings);
        Settings = settings;
        return Task.CompletedTask;
    }

    public Task RedetectAsync(int? libraryId = null, CancellationToken ct = default)
    {
        Redetects++;
        return Task.CompletedTask;
    }
}

/// <summary>Galerie-Seite für <see cref="GallerySeriesViewModel"/>.</summary>
internal sealed class FakeSeriesHost : ISeriesGalleryHost
{
    public int LibraryId { get; set; } = 1;

    public int? FolderId { get; set; }

    public bool IncludeSubfolders { get; set; } = true;

    public IReadOnlyList<int> SelectedFileIds { get; set; } = [];

    public (int? Id, string? Name) Album { get; set; }

    public int Reloads { get; private set; }

    public int SelectAlls { get; private set; }

    public List<string> Status { get; } = [];

    public Task ReloadAsync()
    {
        Reloads++;
        return Task.CompletedTask;
    }

    public void SelectAll() => SelectAlls++;

    public void ShowStatus(string text) => Status.Add(text);
}

/// <summary>Stapel mit festem Plan.</summary>
internal sealed class FakeBatchMerge(SeriesBatchPlan plan) : ISeriesBatchMerge
{
    public bool IsRunning => false;

    public bool IsPaused => false;

    public IReadOnlyList<int>? Planned { get; private set; }

    public Task<SeriesBatchPlan> PlanAsync(IReadOnlyList<int> seriesIds, CancellationToken ct = default)
    {
        Planned = seriesIds;
        return Task.FromResult(plan);
    }

    public Task<SeriesBatchResult> RunAsync(SeriesBatchRequest request, IProgress<SeriesBatchProgress>? progress = null, CancellationToken ct = default)
        => Task.FromResult(new SeriesBatchResult([], [], false));

    public void Pause()
    {
    }

    public void Resume()
    {
    }
}
