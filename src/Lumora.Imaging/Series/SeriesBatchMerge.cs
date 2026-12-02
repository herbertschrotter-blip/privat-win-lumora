using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Services.Activity;
using Lumora.Services.Background;
using Lumora.Services.Operations;

namespace Lumora.Imaging.Series;

/// <summary>Auftrag für den Stapel (ADR-0078 Punkt 12, Abnahme Nr. 16).</summary>
/// <param name="Background">„Nebenbei“ (halbe Kerne, Hintergrund läuft weiter) — Standard ab <see cref="SeriesSettings.StackBackgroundFrom"/> Serien — oder „Mit Vorrang“.</param>
/// <param name="Projections">Aufnahmeart je Serie (umgestellt im Dialog); fehlt eine, gilt der Vorschlag.</param>
/// <param name="AllowOnlineOnlyDownload">Fotos nur in OneDrive herunterladen (Rückfrage im Dialog); sonst bleiben sie draußen.</param>
/// <param name="Format">JPEG oder TIFF 16 bit (Stufe 3 Teil B, Dialog); null = Einstellung <c>merge.format</c>.</param>
/// <param name="Size">Voll, 16K, 8K (Stufe 3 Teil B, Dialog); null = Einstellung <c>merge.size</c>. Reicht der Speicher nicht, nimmt jedes
/// Ergebnis die größte passende Stufe (Hinweis „size-reduced“).</param>
/// <param name="Tool">Werkzeug (Stufe 3 Teil C); null = Vorauswahl <c>merge.tool</c>. Hugin nur, wenn es bereit ist — sonst die eigene Kette.</param>
public sealed record SeriesBatchRequest(
    IReadOnlyList<int> SeriesIds,
    bool Background = true,
    IReadOnlyDictionary<int, PanoramaProjection>? Projections = null,
    bool AllowOnlineOnlyDownload = false,
    MergeOutputFormat? Format = null,
    MergeSize? Size = null,
    MergeTool? Tool = null);

/// <summary>Eine Gruppe im Stapel-Dialog („48 Panoramen · Kugel 360°“).</summary>
/// <param name="SeriesIds">Serien der Gruppe (der Dialog stellt die Aufnahmeart je Gruppe um, Teil B 0.5.53).</param>
public sealed record SeriesBatchGroup(MergeMethod Method, PanoramaProjection? Projection, int Count, IReadOnlyList<int>? SeriesIds = null)
{
    public IReadOnlyList<int> Ids => SeriesIds ?? [];
}

/// <summary>Vorschau des Stapel-Dialogs: Gruppen, Fotos, OneDrive, grobe Dauer, Vorschlag „nebenbei“.</summary>
/// <param name="NotBuilt">Serien, deren Verfahren noch nicht gebaut ist (werden übersprungen).</param>
/// <param name="Source">Quelle aus den Einstellungen (<c>merge.source</c>), mit der der Stapel rechnet (Stufe 3 Teil B).</param>
/// <param name="FromRaw">Serien, die mit dieser Quelle aus RAW gerechnet werden (Analyse wie im Fenster).</param>
/// <param name="FromDng16">Davon ganz als DNG mit eigener 16-bit-Entwicklung (die übrigen ganz oder teils über die Raw-Bilderweiterung).</param>
/// <param name="Format">Format aus den Einstellungen (Vorauswahl im Dialog).</param>
/// <param name="Size">Größe aus den Einstellungen (Vorauswahl im Dialog).</param>
/// <param name="FromRawPhotos">Fotos der Serien aus RAW (Lesen und Entwickeln dauert länger — Zeitschätzung des Dialogs).</param>
/// <param name="Tool">Werkzeug, mit dem der Stapel rechnet (Vorauswahl; Hugin nur, wenn bereit — Stufe 3 Teil C).</param>
/// <param name="ToolName">„Hugin 2026.0.0“ bzw. „Lumora (eigene Kette)“.</param>
/// <param name="ToolNote">Hugin ist vorausgewählt, aber nicht bereit: Grund (es rechnet die eigene Kette); sonst null.</param>
public sealed record SeriesBatchPlan(
    int Series,
    IReadOnlyList<SeriesBatchGroup> Groups,
    int Photos,
    int OnlineOnlyPhotos,
    int NotBuilt,
    bool SuggestBackground,
    TimeSpan EstimatedDuration,
    MergeSourceChoice Source = MergeSourceChoice.Auto,
    int FromRaw = 0,
    int FromDng16 = 0,
    MergeOutputFormat Format = MergeOutputFormat.Jpeg,
    MergeSize Size = MergeSize.Full,
    int FromRawPhotos = 0,
    MergeTool Tool = MergeTool.Lumora,
    string? ToolName = null,
    string? ToolNote = null);

/// <summary>Ein gespeichertes Ergebnis des Stapels (eigener Batch).</summary>
public sealed record SeriesBatchSaved(int SeriesId, int ResultFileId, int BatchId);

/// <summary>Eine übersprungene Serie mit Code (<c>merged</c>, <c>not-built</c>, <c>too-few</c>, <c>check-failed</c>, <c>error</c>) und Text.</summary>
public sealed record SeriesBatchSkipped(int SeriesId, string Code, string Reason);

/// <summary>Fortschritt („Zusammenfügen · 12 / 48“).</summary>
public sealed record SeriesBatchProgress(int Index, int Count, int Saved, int Skipped);

/// <summary>Ergebnis des Stapels.</summary>
public sealed record SeriesBatchResult(IReadOnlyList<SeriesBatchSaved> Saved, IReadOnlyList<SeriesBatchSkipped> Skipped, bool Canceled);

/// <summary>
/// Stapel (ADR-0078 Punkt 12, Abnahme Nr. 16): mehrere Serien nacheinander, je Serie eine Vorschau-Sitzung mit dem Vorschlag, die
/// Prüfung vor dem Speichern läuft trotzdem — ohne Einzelvorschau für den Benutzer. Jedes Ergebnis wird sofort in einem eigenen
/// Batch gespeichert (bei einem Absturz geht nichts verloren); „Rückgängig“ am Vorgang nimmt alle Batches des Laufs zurück. Vor
/// jeder Serie wird ihr Zustand neu geprüft (inzwischen zusammengefügt → übersprungen). Unsichere Ergebnisse (Prüfung nicht
/// bestanden) werden nicht gespeichert, sondern mit Grund gemeldet. „Nebenbei“: ohne Vorrang und mit halben Kernen; wartet vor
/// jeder Serie, solange der Benutzer auf ein Rechnen wartet. Der ganze Lauf ist EIN Vorgang in der Aktivitäts-Anzeige.
/// </summary>
public interface ISeriesBatchMerge
{
    bool IsRunning { get; }

    bool IsPaused { get; }

    Task<SeriesBatchPlan> PlanAsync(IReadOnlyList<int> seriesIds, CancellationToken ct = default);

    Task<SeriesBatchResult> RunAsync(SeriesBatchRequest request, IProgress<SeriesBatchProgress>? progress = null, CancellationToken ct = default);

    /// <summary>Hält vor der nächsten Serie an.</summary>
    void Pause();

    void Resume();
}

/// <inheritdoc cref="ISeriesBatchMerge"/>
public sealed class SeriesBatchMerge(
    ISeriesService series,
    IMergeService merge,
    ISeriesSettingsStore settings,
    IFileOperationService fileOps,
    IActivityCenter? activities = null,
    IForegroundWork? foreground = null,
    ILogger<SeriesBatchMerge>? logger = null) : ISeriesBatchMerge
{
    /// <summary>Grobe Dauer je Foto (Ausrichten + volle Auflösung, Nachtrag 0.5.46/0.5.50: Drohne ≈ 3,6 s, Handy ≈ 2,5 s); nebenbei doppelt.</summary>
    public static readonly TimeSpan PerPhoto = TimeSpan.FromSeconds(3.5);

    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;
    private readonly SemaphoreSlim _run = new(1, 1);
    private volatile bool _paused;

    /// <summary>Werkzeug des laufenden Stapels (Stufe 3 Teil C).</summary>
    private MergeTool _tool = MergeTool.Lumora;
    private TaskCompletionSource _resumed = CompletedSource();

    public bool IsRunning => _run.CurrentCount == 0;

    public bool IsPaused => _paused;

    public void Pause()
    {
        if (!_paused)
        {
            _resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _paused = true;
        }
    }

    public void Resume()
    {
        _paused = false;
        _resumed.TrySetResult();
    }

    public async Task<SeriesBatchPlan> PlanAsync(IReadOnlyList<int> seriesIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(seriesIds);
        var config = await settings.LoadAsync(ct).ConfigureAwait(false);
        var mergeSettings = await merge.LoadSettingsAsync(ct).ConfigureAwait(false);
        var groups = new Dictionary<(MergeMethod, PanoramaProjection?), List<int>>();
        int photos = 0, online = 0, notBuilt = 0, count = 0, fromRaw = 0, fromDng = 0, rawPhotos = 0;
        foreach (var id in seriesIds.Distinct())
        {
            var s = await series.GetAsync(id, ct).ConfigureAwait(false);
            if (s is null || s.IsMerged || s.State == SeriesState.Dismissed)
            {
                continue; // nur offene Serien planen — gewählte Titelkacheln können zusammengefügte bzw. verworfene sein (Nachtrag 0.5.54)
            }

            count++;
            if (!SeriesService.IsBuilt(s.SuggestedMethod))
            {
                notBuilt++;
                continue;
            }

            var key = (s.SuggestedMethod, s.SuggestedProjection);
            if (!groups.TryGetValue(key, out var members))
            {
                groups[key] = members = [];
            }

            members.Add(s.Id);
            photos += s.ItemCount;
            online += s.OnlineOnlyCount;

            // Stufe 3 Teil B: aus RAW? — dieselbe Analyse wie im Fenster (nur Katalog und Dateiköpfe lokaler DNG, nie ein Download); eine
            // nicht lesbare Serie zählt nur nicht mit — der Lauf prüft sie ohnehin neu
            try
            {
                // aus RAW, sobald eine lesbare Quelle als RAW gelesen wird — auch unter „JPEG“, wenn ein Foto nur als RAW vorliegt
                if (await series.CreateMergeRequestAsync(s.Id, false, ct).ConfigureAwait(false) is { } request
                    && (await merge.AnalyzeAsync(request.FileIds, mergeSettings.Source, ct).ConfigureAwait(false)).Sources.Where(x => x.IsUsable || x.State == MergeSourceState.OnlineOnly).ToList() is { Count: > 0 } usable
                    && usable.Any(x => x.IsRaw))
                {
                    fromRaw++;
                    rawPhotos += s.ItemCount;
                    fromDng += usable.All(x => x.Decode == MergeSourceDecode.Dng16) ? 1 : 0;
                }
            }
            catch (Exception ex) when (ex is MergeException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _logger.LogDebug("Zusammenfügen (Stapel): Quelle der Serie {Series} nicht geprüft ({Error})", s.Id, ex.GetType().Name);
            }
        }

        var background = count - notBuilt >= config.StackBackgroundFrom; // nur Serien, die wirklich zusammengefügt werden
        var (tool, toolVersion, toolNote) = await ResolveToolAsync(null, mergeSettings, ct).ConfigureAwait(false);
        var duration = TimeSpan.FromSeconds(PerPhoto.TotalSeconds * photos * (background ? 2 : 1) * (tool == MergeTool.Hugin ? HuginFactor : 1));
        return new SeriesBatchPlan(count, groups.Select(g => new SeriesBatchGroup(g.Key.Item1, g.Key.Item2, g.Value.Count, g.Value)).OrderByDescending(g => g.Count).ToList(),
            photos, online, notBuilt, background, duration, mergeSettings.Source, fromRaw, fromDng, mergeSettings.Format, mergeSettings.Size, rawPhotos,
            tool, MergeTexts.ToolName(tool, toolVersion), toolNote);
    }

    /// <summary>
    /// Hugin rechnet je Foto viel länger als die eigene Kette — Faktor auf <see cref="PerPhoto"/> für die Zeitschätzung des Dialogs (Messung
    /// Teil C, ADR-0078 Nachtrag 0.5.58 Nr. 13: Ausrichten, Vorschau und Speichern je Foto 29 s beim Handy-Schwenk, 40 s beim Drohnen-Zylinder,
    /// 73 s bei der Drohnen-Kugel — 8- bis 21-mal <see cref="PerPhoto"/>).
    /// </summary>
    public const double HuginFactor = 12;

    /// <summary>
    /// Werkzeug des Stapels (Stufe 3 Teil C): gewünscht bzw. Vorauswahl; Hugin nur, wenn bereit — sonst die eigene Kette mit Grund.
    /// </summary>
    private async Task<(MergeTool Tool, string? Version, string? Note)> ResolveToolAsync(MergeTool? wanted, MergeSettings mergeSettings, CancellationToken ct)
    {
        var tool = wanted ?? mergeSettings.Tool;
        if (tool != MergeTool.Hugin)
        {
            return (MergeTool.Lumora, null, null);
        }

        var hugin = await merge.GetHuginStatusAsync(ct).ConfigureAwait(false);
        return hugin.IsReady ? (MergeTool.Hugin, hugin.Version, null) : (MergeTool.Lumora, null, (hugin.Reason ?? MergeTexts.HuginNotInstalled) + " Es rechnet die eigene Kette.");
    }

    public async Task<SeriesBatchResult> RunAsync(SeriesBatchRequest request, IProgress<SeriesBatchProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await _run.WaitAsync(0, ct).ConfigureAwait(false))
        {
            throw new MergeException("Ein Stapel „Zusammenfügen“ läuft schon.");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ids = request.SeriesIds.Distinct().ToList();
        try
        {
            var settings = request.Tool is null ? await merge.LoadSettingsAsync(ct).ConfigureAwait(false) : MergeSettings.Default;
            _tool = (await ResolveToolAsync(request.Tool, settings, ct).ConfigureAwait(false)).Tool;
        }
        catch
        {
            _run.Release();
            throw;
        }

        var saved = new List<SeriesBatchSaved>();
        var skipped = new List<SeriesBatchSkipped>();
        var de = CultureInfo.GetCultureInfo("de-DE");
        var activity = activities?.Start(new ActivityStartInfo(
            ActivityKind.Merge,
            "Zusammenfügen",
            string.Create(de, $"0 / {ids.Count:N0}"),
            UserInitiated: true,
            Cancel: cts.Cancel,
            Pause: Pause,
            Resume: Resume));
        try
        {
            for (var i = 0; i < ids.Count; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                await WaitWhilePausedAsync(activity, cts.Token).ConfigureAwait(false);
                if (request.Background)
                {
                    await WaitForForegroundAsync(activity, cts.Token).ConfigureAwait(false);
                }

                activity?.Report(i, ids.Count, string.Create(de, $"{i + 1:N0} / {ids.Count:N0}{(request.Background ? " · nebenbei" : " · Vorrang")}"));
                var outcome = await MergeOneAsync(ids[i], request, activity, cts.Token).ConfigureAwait(false);
                if (outcome.Saved is { } ok)
                {
                    saved.Add(ok);
                }
                else if (outcome.Skipped is { } skip)
                {
                    skipped.Add(skip);
                }

                progress?.Report(new SeriesBatchProgress(i + 1, ids.Count, saved.Count, skipped.Count));
            }

            Complete(activity, saved, skipped, canceled: false);
            return new SeriesBatchResult(saved, skipped, false);
        }
        catch (OperationCanceledException)
        {
            Complete(activity, saved, skipped, canceled: true);
            return new SeriesBatchResult(saved, skipped, true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // unerwarteter Fehler (z. B. Katalog gesperrt): der Vorgang endet sichtbar, „Rückgängig“ bleibt für die schon gespeicherten
            _logger.LogWarning("Zusammenfügen (Stapel): abgebrochen nach {Saved} Ergebnissen ({Error})", saved.Count, ex.GetType().Name);
            Complete(activity, saved, skipped, canceled: false, failed: ex.GetType().Name);
            throw;
        }
        finally
        {
            Resume();
            _run.Release();
        }
    }

    private async Task<(SeriesBatchSaved? Saved, SeriesBatchSkipped? Skipped)> MergeOneAsync(int seriesId, SeriesBatchRequest request, IActivityHandle? activity, CancellationToken ct)
    {
        var current = await series.GetAsync(seriesId, ct).ConfigureAwait(false);
        if (current is null)
        {
            return (null, new SeriesBatchSkipped(seriesId, "gone", "Serie gibt es nicht mehr."));
        }

        if (current.IsMerged)
        {
            return (null, new SeriesBatchSkipped(seriesId, "merged", "Inzwischen schon zusammengefügt."));
        }

        if (current.State == SeriesState.Dismissed)
        {
            return (null, new SeriesBatchSkipped(seriesId, "dismissed", "„Keine Serie“."));
        }

        var mergeRequest = await series.CreateMergeRequestAsync(seriesId, request.Background, ct).ConfigureAwait(false);
        var tool = _tool;
        if (mergeRequest is null)
        {
            return (null, new SeriesBatchSkipped(seriesId, SeriesService.IsBuilt(current.SuggestedMethod) ? "too-few" : "not-built",
                SeriesService.IsBuilt(current.SuggestedMethod) ? "Zu wenige Fotos." : "Verfahren kommt später."));
        }

        var projection = request.Projections?.GetValueOrDefault(seriesId) is { } chosen ? chosen : mergeRequest.Options?.Projection ?? PanoramaProjection.Auto;
        if (tool == MergeTool.Hugin && projection == PanoramaProjection.ShiftOnly)
        {
            projection = PanoramaProjection.Auto; // „Nur verschieben“ rechnet nur die eigene Kette
        }

        mergeRequest = mergeRequest with
        {
            Options = (mergeRequest.Options ?? new MergeOptions()) with { Projection = projection },
            Tool = tool,
            Quiet = true,
            Background = request.Background,
            AllowOnlineOnlyDownload = request.AllowOnlineOnlyDownload,
        };
        IMergePreviewSession? session = null;
        try
        {
            // „Nebenbei“ weicht einer Vorschau mit Vorrang auch mitten im Ausrichten (Teil B 0.5.53): Ausrichten abbrechen, warten,
            // dieselbe Serie neu beginnen. Das Speichern selbst wird nie unterbrochen — so entsteht kein halbes und kein doppeltes Ergebnis.
            MergePreview preview;
            while (true)
            {
                session = merge.OpenPreviewSession(mergeRequest);
                using var yieldCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var watch = request.Background ? WatchForeground(yieldCts) : null;
                try
                {
                    preview = await session.StartAsync(yieldCts.Token).ConfigureAwait(false);
                    break;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && yieldCts.IsCancellationRequested)
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                    session = null;
                    _logger.LogInformation("Zusammenfügen (Stapel): Serie {Series} weicht einer Vorschau mit Vorrang", seriesId);
                    await WaitForForegroundAsync(activity, ct).ConfigureAwait(false);
                }
            }

            if (!preview.CanSave)
            {
                // unsicher (Prüfung nicht bestanden): nicht speichern, Marke bleibt; „Einzeln öffnen“ in den Details
                return (null, new SeriesBatchSkipped(seriesId, "check-failed", string.Join(" ", preview.Quality.Problems.Select(p => p.Text))));
            }

            var result = await session.SaveAsync(request.Format is null && request.Size is null ? null : new MergeSaveOptions(Format: request.Format, Size: request.Size), ct).ConfigureAwait(false);
            return result.Success
                ? (new SeriesBatchSaved(seriesId, result.ResultFileId, result.BatchId), null)
                : (null, new SeriesBatchSkipped(seriesId, "check-failed", result.Error ?? "Nicht gespeichert."));
        }
        catch (MergeException ex)
        {
            return (null, new SeriesBatchSkipped(seriesId, "error", ex.Message));
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private void Complete(IActivityHandle? activity, List<SeriesBatchSaved> saved, List<SeriesBatchSkipped> skipped, bool canceled, string? failed = null)
    {
        _logger.LogInformation("Zusammenfügen (Stapel): {Saved} gespeichert, {Skipped} übersprungen{Canceled}", saved.Count, skipped.Count, canceled ? ", abgebrochen" : string.Empty);
        if (activity is null)
        {
            return;
        }

        var de = CultureInfo.GetCultureInfo("de-DE");
        var actions = new List<ActivityAction>();
        if (saved.Count > 0)
        {
            actions.Add(ActivityAction.ShowResult(saved.Select(s => s.ResultFileId).ToList()));
            var batches = saved.Select(s => s.BatchId).Where(b => b > 0).ToList();
            if (batches.Count > 0)
            {
                actions.Add(ActivityAction.Undo(async t =>
                {
                    var done = 0;
                    foreach (var batch in batches)
                    {
                        if ((await MergeUndo.UndoAsync(fileOps, batch, "Ergebnis", t).ConfigureAwait(false)).Succeeded)
                        {
                            done++;
                        }
                    }

                    return done == batches.Count ? string.Create(de, $"{done:N0} {(done == 1 ? "Ergebnis" : "Ergebnisse")} in den Papierkorb — die Einzelbilder sind unverändert.")
                        : throw new InvalidOperationException(string.Create(de, $"Nur {done:N0} von {batches.Count:N0} Ergebnissen rückgängig gemacht."));
                }));
            }
        }

        var text = string.Create(de, $"{saved.Count:N0} {(saved.Count == 1 ? "Ergebnis" : "Ergebnisse")} gespeichert");
        if (skipped.Count > 0)
        {
            text += string.Create(de, $" · {skipped.Count:N0} übersprungen");
        }

        var details = skipped.Count == 0 ? null : string.Join(Environment.NewLine, skipped.Select(s => string.Create(de, $"Serie {s.SeriesId}: {s.Reason}")));
        var (prefix, state) = failed is not null ? ("Fehler (" + failed + ") · ", ActivityState.Failed)
            : canceled ? ("Abgebrochen · ", ActivityState.Canceled)
            : (string.Empty, skipped.Count > 0 ? ActivityState.Warning : ActivityState.Succeeded);
        activity.Complete(new ActivityCompletion(prefix + text, state, actions, details));
    }

    private async Task WaitWhilePausedAsync(IActivityHandle? activity, CancellationToken ct)
    {
        if (!_paused)
        {
            return;
        }

        activity?.SetPaused(true);
        await _resumed.Task.WaitAsync(ct).ConfigureAwait(false);
        activity?.SetPaused(false);
    }

    /// <summary>„Nebenbei“: vor der nächsten Serie warten, solange der Benutzer auf ein Rechnen wartet (Vorschau, Lightbox, Verbessern).</summary>
    private async Task WaitForForegroundAsync(IActivityHandle? activity, CancellationToken ct)
    {
        if (foreground is null || !foreground.Need.HasFlag(ForegroundNeed.Cpu))
        {
            return;
        }

        activity?.Wait(foreground.What is { } what ? $"wartet — Vorrang für „{what}“" : "wartet — Vorrang für deine Arbeit");
        while (foreground.Need.HasFlag(ForegroundNeed.Cpu))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
        }

        activity?.Resume();
    }

    /// <summary>Bricht <paramref name="yield"/> ab, sobald der Benutzer auf ein Rechnen wartet (Abfrage alle 250 ms, nur „nebenbei“).</summary>
    private IDisposable? WatchForeground(CancellationTokenSource yield)
    {
        if (foreground is null)
        {
            return null;
        }

        return new Timer(_ =>
        {
            try
            {
                if (foreground.Need.HasFlag(ForegroundNeed.Cpu))
                {
                    yield.Cancel();
                }
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                // Rückmeldungen am Token (Hilfsprozess beenden …) dürfen den Zeitgeber-Thread nie mitreißen
                _logger.LogDebug(ex, "Zusammenfügen (Stapel): Ausweichen nicht sauber abgebrochen");
            }
        }, null, YieldPoll, YieldPoll);
    }

    /// <summary>Abfrage-Takt für „Nebenbei weicht einer Vorschau mit Vorrang“.</summary>
    internal static readonly TimeSpan YieldPoll = TimeSpan.FromMilliseconds(250);

    private static TaskCompletionSource CompletedSource()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }
}
