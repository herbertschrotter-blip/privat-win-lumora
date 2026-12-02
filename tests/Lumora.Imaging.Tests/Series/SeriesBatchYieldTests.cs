using System.Reflection;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Series;
using Lumora.Services.Background;
using Lumora.Services.Messaging;
using Lumora.Services.Operations;

namespace Lumora.Imaging.Tests.Series;

/// <summary>
/// Stapel „nebenbei“ weicht einer Vorschau mit Vorrang auch mitten im Ausrichten (ADR-0078 Punkt 12, offener Punkt aus Teil A,
/// gelöst in Teil B 0.5.53): das Ausrichten der laufenden Serie bricht ab, der Stapel wartet, bis der Benutzer nichts mehr rechnen
/// lässt, und beginnt dieselbe Serie neu — gespeichert wird genau einmal. Mit Vorrang (nicht nebenbei) wird nichts unterbrochen.
/// </summary>
public sealed class SeriesBatchYieldTests
{
    [Fact]
    public async Task Nebenbei_bricht_das_Ausrichten_ab_wartet_und_beginnt_dieselbe_Serie_neu()
    {
        var foreground = new ForegroundWork();
        var merge = new FakeMerge();
        var batch = new SeriesBatchMerge(new OneSeries(), merge, new DefaultSettings(), NullProxy<IFileOperationService>.Create(), foreground: foreground);

        var run = batch.RunAsync(new SeriesBatchRequest([1], Background: true));
        await merge.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var claim = foreground.Begin(ForegroundNeed.Cpu, "Zusammenfügen");
        await merge.FirstCanceled.Task.WaitAsync(TimeSpan.FromSeconds(10)); // weicht aus
        await Task.Delay(700);
        merge.Starts.Should().Be(1, "solange der Benutzer wartet, beginnt der Stapel nicht neu");
        claim.Dispose();

        var result = await run.WaitAsync(TimeSpan.FromSeconds(20));
        result.Saved.Should().ContainSingle().Which.ResultFileId.Should().Be(77);
        merge.Starts.Should().Be(2, "dieselbe Serie neu begonnen");
        merge.Saves.Should().Be(1, "genau ein Ergebnis");
    }

    [Fact]
    public async Task Mit_Vorrang_wird_nicht_unterbrochen()
    {
        var foreground = new ForegroundWork();
        var merge = new FakeMerge { FirstWaitsForCancel = false };
        var batch = new SeriesBatchMerge(new OneSeries(), merge, new DefaultSettings(), NullProxy<IFileOperationService>.Create(), foreground: foreground);
        using var claim = foreground.Begin(ForegroundNeed.Cpu, "Lightbox");

        var result = await batch.RunAsync(new SeriesBatchRequest([1], Background: false)).WaitAsync(TimeSpan.FromSeconds(20));

        result.Saved.Should().ContainSingle();
        merge.Starts.Should().Be(1);
    }

    private sealed class OneSeries : ISeriesService
    {
        private static readonly SeriesSummary S = new(1, 1, 1, SeriesKind.Panorama, MergeMethod.Panorama, PanoramaProjection.Cylindrical, 0.95, 3, null, null, null, [], 1, "s", SeriesState.New, false, []);

        public Task<SeriesSummary?> GetAsync(int seriesId, CancellationToken ct = default) => Task.FromResult<SeriesSummary?>(S);

        public Task<MergeRequest?> CreateMergeRequestAsync(int seriesId, bool background = false, CancellationToken ct = default)
            => Task.FromResult<MergeRequest?>(new MergeRequest([1, 2, 3], MergeMethod.Panorama, new MergeOptions(PanoramaProjection.Cylindrical), 1, Quiet: background, Background: background));

        public Task<IReadOnlyDictionary<int, SeriesMark>> GetMarksAsync(IReadOnlyCollection<int> fileIds, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<SeriesSummary>> ListAsync(SeriesQuery query, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<SeriesItemInfo>> GetItemsAsync(int seriesId, bool includeExcluded = false, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<int>> GetSameSeriesAsync(int fileId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<SeriesOverview> GetOverviewAsync(SeriesScope scope, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<int> CountNewAsync(int libraryId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlySet<int>> GetCollapsedSourcesAsync(IReadOnlyCollection<int> fileIds, SeriesScope resultScope, CancellationToken ct = default) => throw new NotSupportedException();

        public Task MarkSeenAsync(int seriesId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task DismissAsync(int seriesId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task RestoreAsync(int seriesId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<int> ExcludeItemsAsync(int seriesId, IReadOnlyCollection<int> fileIds, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<int> AddItemsAsync(int seriesId, IReadOnlyCollection<int> fileIds, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<SeriesSettings> LoadSettingsAsync(CancellationToken ct = default) => Task.FromResult(SeriesSettings.Default);

        public Task SaveSettingsAsync(SeriesSettings settings, CancellationToken ct = default) => throw new NotSupportedException();

        public Task RedetectAsync(int? libraryId = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class DefaultSettings : ISeriesSettingsStore
    {
        public Task<SeriesSettings> LoadAsync(CancellationToken ct = default) => Task.FromResult(SeriesSettings.Default);

        public Task SaveAsync(SeriesSettings settings, CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>Erste Vorschau-Sitzung rechnet „ewig“ (bis abgebrochen), jede weitere ist sofort fertig und speicherbar.</summary>
    private sealed class FakeMerge : IMergeService
    {
        private int _starts;
        private int _saves;

        public bool FirstWaitsForCancel { get; init; } = true;

        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FirstCanceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Starts => Volatile.Read(ref _starts);

        public int Saves => Volatile.Read(ref _saves);

        public IMergePreviewSession OpenPreviewSession(MergeRequest request) => new Session(this, request);

        public Task<MergeAvailability> GetAvailabilityAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<MergeAnalysis> AnalyzeAsync(IReadOnlyList<int> fileIds, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<MergeSettings> LoadSettingsAsync(CancellationToken ct = default) => Task.FromResult(MergeSettings.Default); // Werkzeug des Stapels (0.5.58)

        public Task SaveSettingsAsync(MergeSettings settings, CancellationToken ct = default) => throw new NotSupportedException();

        public Task RememberColorBoostAsync(int percent, CancellationToken ct = default) => throw new NotSupportedException();

        public Task RememberSphereFormAsync(MergeSphereForm form, CancellationToken ct = default) => throw new NotSupportedException();

        private sealed class Session(FakeMerge owner, MergeRequest request) : IMergePreviewSession
        {
            public MergeRequest Request { get; } = request;

            public MergePreview? Current { get; private set; }

            public MergeAnalysis? Analysis => null;

            public MergeOptions Options => Request.Options ?? new MergeOptions();

            public bool IsBusy => false;

            public event Action<MergeProgress>? ProgressChanged
            {
                add { }
                remove { }
            }

            public async Task<MergePreview> StartAsync(CancellationToken ct = default)
            {
                var n = Interlocked.Increment(ref owner._starts);
                if (n == 1 && owner.FirstWaitsForCancel)
                {
                    owner.FirstStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        owner.FirstCanceled.TrySetResult();
                        throw;
                    }
                }

                Current = new MergePreview("x.jpg", 10, 10, 100, 100, PanoramaProjection.Cylindrical, PanoramaProjection.Cylindrical, MergeSphereForm.Band,
                    new MergeQuality(true, [], 1, 1, 1, 3, 3), [], [], TimeSpan.Zero);
                return Current;
            }

            public Task<MergePreview> UpdateAsync(MergeOptions options, CancellationToken ct = default) => throw new NotSupportedException();

            public MergeEstimate Estimate() => throw new NotSupportedException();

            public Task<MergeSaveResult> SaveAsync(MergeSaveOptions? options = null, CancellationToken ct = default)
            {
                Interlocked.Increment(ref owner._saves);
                return Task.FromResult(new MergeSaveResult(true, 77, 5, null, 100, 100, 1, [], null));
            }

            public void ContinueInBackground()
            {
            }

            public void Cancel()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>Schnittstelle, deren Aufrufe nie stattfinden dürfen (Rückgängig wird hier nicht ausgelöst).</summary>
    private class NullProxy<T> : DispatchProxy
        where T : class
    {
        public static T Create() => DispatchProxy.Create<T, NullProxy<T>>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new NotSupportedException(targetMethod?.Name);
    }
}
