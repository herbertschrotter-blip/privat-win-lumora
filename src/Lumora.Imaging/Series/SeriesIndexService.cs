using System.Collections.Concurrent;
using System.Diagnostics;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Lumora.Domain.Enums;
using Lumora.Imaging.Protocol;
using Lumora.Services.Background;
using Lumora.Services.Cloud;
using Lumora.Services.Database;
using Lumora.Services.Messaging;
using Lumora.Services.Metadata;
using Lumora.Services.Scanning;
using Lumora.Services.Thumbnails;

namespace Lumora.Imaging.Series;

/// <summary>Ergebnis eines Durchgangs der Serien-Erkennung (Tests, Abnahme-Messung, Protokoll — nur Zahlen).</summary>
/// <param name="Folders">Bearbeitete Ordner (geänderte Signatur).</param>
/// <param name="Photos">Fotos dieser Ordner.</param>
/// <param name="SeriesChanged">Angelegte, geänderte oder entfernte Serien.</param>
/// <param name="DetailsRead">Dateiköpfe gelesen (Stufe B; ohne Treffer im Gedächtnis des Probes zählt jeder mit).</param>
/// <param name="NotLocal">Kandidaten, die nicht gelesen werden durften (nur online bzw. nicht erreichbar).</param>
/// <param name="OverlapPairs">Bildpaare der Bildprüfung (Stufe C).</param>
/// <param name="ExistingResults">Zugeordnete schon vorhandene Ergebnisse (eigene Dateien).</param>
/// <param name="LongestFolder">Längste Bearbeitung eines Ordners — so lange dauert es höchstens, bis die Erkennung dem Vordergrund bzw.
/// einer wichtigeren Dateiaufgabe Platz macht (geprüft wird nach jedem Ordner).</param>
/// <param name="Yields">So oft wurde die Spur mitten im Durchgang abgegeben (Vorrang, Pause, Einlesen, wichtigere Aufgabe).</param>
/// <param name="LongestStretch">Längste Zeit ohne Rückfrage beim Planer — so spät reagiert die Erkennung höchstens auf Vorrang des Benutzers.</param>
public sealed record SeriesPassReport(int Folders, int Photos, int SeriesChanged, int DetailsRead, int NotLocal, int OverlapPairs, int ExistingResults, TimeSpan Elapsed,
    TimeSpan LongestFolder = default, int Yields = 0, TimeSpan LongestStretch = default)
{
    public static SeriesPassReport Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, TimeSpan.Zero);
}

/// <summary>
/// Serien-Erkennung im Hintergrund (ADR-0078 Punkt 4, <c>SeriesIndexService</c>, Stufe 2). Eine Aufgabe der Datei-Spur mit
/// Vorrang 3 (<see cref="BackgroundJob.Series"/>, vor Prüfsummen und Vorrat): je Ordner mit geänderter Signatur Stufe A aus dem
/// Katalog, Stufe B nur für Kandidaten und nur lokale Dateien (Dateikopf über den gemeinsamen <see cref="IFileMetadataProbe"/>),
/// Stufe C nur für Handserien ohne Gimbal (ORB auf Vorschaubildern im Hilfsprozess), danach Abgleich mit den gespeicherten Serien
/// und Zuordnung schon vorhandener Ergebnisse. OneDrive-Platzhalter und Dateien unter nicht erreichbaren Wurzeln werden nie
/// geöffnet — sie zählen nur mit ihren Katalogdaten. Nach jedem Ordner prüft die Erkennung, ob sie weiter darf (Pause, Einlesen,
/// Katalog-Umzug, Vorrang des Benutzers, eine wichtigere Dateiaufgabe wartet — <see cref="IBackgroundPlanner.HasWaitingAhead"/>),
/// und gibt sonst die Spur ab. Still: nur ein Eintrag in der Aktivitäts-Anzeige, solange sie läuft.
/// </summary>
public interface ISeriesIndexService
{
    SeriesIndexStatus Status { get; }

    /// <summary>Nach der DB-Initialisierung: Nachrichten abonnieren, ersten Durchgang nach <c>StartDelay</c> planen.</summary>
    Task StartAsync(CancellationToken ct = default);

    /// <summary>Stößt einen Durchgang an; kehrt sofort zurück.</summary>
    void RequestPass();

    /// <summary>Ein Durchgang über alle Ordner mit geänderter Signatur (öffentlich für Tests, Rauchtest und Messung).</summary>
    Task<SeriesPassReport> RunPassAsync(CancellationToken ct = default);

    /// <summary>„Serien neu erkennen“: Stand der Ordner vergessen (Benutzerzustand bleibt über den Abgleich) und neu erkennen.</summary>
    Task RedetectAsync(int? libraryId = null, CancellationToken ct = default);
}

/// <inheritdoc cref="ISeriesIndexService"/>
public sealed class SeriesIndexService : ISeriesIndexService, IDisposable
{
    public const BackgroundJob Job = BackgroundJob.Series;

    private static readonly TimeSpan BusyDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StatusInterval = TimeSpan.FromMilliseconds(500);

    private readonly ILibraryContextFactory _factory;
    private readonly ISeriesSettingsStore _settings;
    private readonly ILogger _logger;
    private readonly IBackgroundPlanner? _planner;
    private readonly IFileMetadataProbe? _probe;
    private readonly IThumbnailOverlapProbe? _overlap;
    private readonly IThumbnailService? _thumbnails;
    private readonly IScanGate? _scanGate;
    private readonly IMessenger _messenger;
    private readonly SemaphoreSlim _passLock = new(1, 1);
    private readonly SemaphoreSlim _runSignal = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _statusLock = new();
    private readonly ConcurrentDictionary<int, byte> _forced = new();
    private readonly ConcurrentDictionary<int, int> _failures = new(); // Fehlschläge je Ordner in dieser Sitzung

    /// <summary>So oft darf ein Ordner in einer Sitzung scheitern; danach ruht er bis zum nächsten Start (Nachtrag 0.5.54).</summary>
    internal const int MaxFolderFailures = 3;
    private SeriesIndexStatus _status = SeriesIndexStatus.Idle;
    private DateTime _lastStatusUtc;
    private int _started;
    private int _runRequested;
    private int _firstPassDone;

    public SeriesIndexService(
        ILibraryContextFactory factory,
        ISeriesSettingsStore settings,
        ILogger<SeriesIndexService>? logger = null,
        IBackgroundPlanner? planner = null,
        IFileMetadataProbe? probe = null,
        IThumbnailOverlapProbe? overlap = null,
        IThumbnailService? thumbnails = null,
        IMessenger? messenger = null,
        IScanGate? scanGate = null)
    {
        _factory = factory;
        _settings = settings;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _planner = planner;
        _probe = probe;
        _overlap = overlap;
        _thumbnails = thumbnails;
        _scanGate = scanGate;
        _messenger = messenger ?? WeakReferenceMessenger.Default;
    }

    /// <summary>Wartezeit vom Start bis zum ersten Durchgang — Start, erste Galerie-Seite und Datum/Orte gehen vor.</summary>
    public TimeSpan StartDelay { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>Wartezeit nach einem Auslöser, damit viele Meldungen (Datum, Orte, Einlesen) einen Durchgang ergeben.</summary>
    public TimeSpan RequestDelay { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Wartezeit, wenn die Katalog-DB gerade gesperrt war (Umzug).</summary>
    public TimeSpan SuspendedRetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    public SeriesIndexStatus Status => Volatile.Read(ref _status);

    public Task StartAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return Task.CompletedTask;
        }

        _messenger.Register<SeriesIndexService, ScanCompletedMessage>(this, static (r, _) => r.RequestPass());
        _messenger.Register<SeriesIndexService, FilesChangedMessage>(this, static (r, m) =>
        {
            if (m.Kind != FilesChangeKind.Metadata)
            {
                r.RequestPass();
            }
        });
        _messenger.Register<SeriesIndexService, CaptureDatesChangedMessage>(this, static (r, _) => r.RequestPass());
        _messenger.Register<SeriesIndexService, GeoAccuracyChangedMessage>(this, static (r, _) => r.RequestPass()); // Kamera aus dem EXIF
        _messenger.Register<SeriesIndexService, CloudFilesChangedMessage>(this, static (r, m) =>
        {
            if (m.BecameLocal)
            {
                r.ForceFoldersOf(m.FileIds); // jetzt lokal: Dateikopf und Bildprüfung nachholen (Ordner-Signatur ändert sich dabei nicht)
            }
        });

        var token = _stop.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(StartDelay, token).ConfigureAwait(false);
                RequestPass();
                while (!token.IsCancellationRequested)
                {
                    await _runSignal.WaitAsync(token).ConfigureAwait(false);
                    await Task.Delay(RequestDelay, token).ConfigureAwait(false);
                    while (Interlocked.Exchange(ref _runRequested, 0) == 1)
                    {
                        await RunPassSafelyAsync(token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Beenden
            }
            catch (ObjectDisposedException)
            {
                // Beenden
            }
        }, CancellationToken.None);
        return Task.CompletedTask;
    }

    public void RequestPass()
    {
        Interlocked.Exchange(ref _runRequested, 1);
        try
        {
            if (_runSignal.CurrentCount == 0)
            {
                _runSignal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // Ein Signal steht schon aus.
        }
        catch (ObjectDisposedException)
        {
            // Dienst beendet.
        }
    }

    public async Task RedetectAsync(int? libraryId = null, CancellationToken ct = default)
    {
        await Task.Run(async () =>
        {
            using var connection = _factory.OpenSqliteConnection();
            using var tx = await _factory.BusyRetry.BeginTransactionAsync(connection, ct).ConfigureAwait(false);
            if (libraryId is { } lib)
            {
                SeriesCatalog.Execute(connection, tx, "DELETE FROM SeriesFolderScans WHERE FolderId IN (SELECT Id FROM Folders WHERE LibraryId = $lib);", ("$lib", lib));
            }
            else
            {
                SeriesCatalog.Execute(connection, tx, "DELETE FROM SeriesFolderScans;");
            }

            tx.Commit();
        }, ct).ConfigureAwait(false);
        _logger.LogInformation("Serien: neu erkennen angefordert");
        RequestPass();
    }

    private void ForceFoldersOf(IReadOnlyList<int> fileIds)
    {
        if (fileIds.Count == 0)
        {
            return;
        }

        try
        {
            using var connection = _factory.OpenSqliteConnection();
            foreach (var chunk in fileIds.Distinct().Chunk(400))
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = $"SELECT DISTINCT FolderId FROM Files WHERE Id IN ({string.Join(',', chunk)});";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    _forced[r.GetInt32(0)] = 0;
                }
            }

            RequestPass();
        }
        catch (Exception ex) when (ex is SqliteException or DatabaseSuspendedException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Serien: Ordner lokal gewordener Dateien nicht ermittelt");
        }
    }

    private async Task RunPassSafelyAsync(CancellationToken token)
    {
        try
        {
            await RunPassAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is DatabaseSuspendedException || ex.InnerException is DatabaseSuspendedException || SqliteBusyRetry.IsBusy(ex))
        {
            _logger.LogInformation("Serien: Katalog gerade nicht verfügbar — neuer Versuch in {Seconds:N0} s", SuspendedRetryDelay.TotalSeconds);
            PublishStatus(new SeriesIndexStatus(false, 0, 0, "wartet auf den Katalog"), force: true);
            await Task.Delay(SuspendedRetryDelay, token).ConfigureAwait(false);
            Interlocked.Exchange(ref _runRequested, 1);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Serien: Durchgang abgebrochen");
            PublishStatus(SeriesIndexStatus.Idle, force: true);
        }
    }

    public async Task<SeriesPassReport> RunPassAsync(CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        var token = linked.Token;
        await _passLock.WaitAsync(token).ConfigureAwait(false);
        var counts = new PassCounts();
        var clock = Stopwatch.StartNew();
        var changedByLibrary = new Dictionary<int, HashSet<int>>();
        var existingByLibrary = new Dictionary<int, HashSet<int>>();
        try
        {
            var settings = await _settings.LoadAsync(token).ConfigureAwait(false);
            if (!settings.Enabled)
            {
                return SeriesPassReport.Empty;
            }

            await WaitWhileSuspendedAsync(token).ConfigureAwait(false);
            using var reader = _factory.OpenSqliteConnection();
            var offline = await LoadOfflineRootsAsync(token).ConfigureAwait(false);
            var states = await Task.Run(() => SeriesCatalog.LoadFolderStates(reader, settings.DetectionFingerprint), token).ConfigureAwait(false);
            var first = Volatile.Read(ref _firstPassDone) == 0; // erst nach einem vollständigen Durchgang gesetzt (unten)
            // erster Durchgang der Sitzung: auch Ordner mit Fotos nur online („|o“) und mit lokal Nachzuholendem („|r“: gesperrte Datei,
            // Bildprüfung ausgefallen — Nachtrag 0.5.54)
            var todo = states.Where(s => s.StoredBase != s.Signature || (first && (s.StoredNotLocal > 0 || s.StoredIncomplete > 0)) || _forced.ContainsKey(s.FolderId))
                .Where(s => _failures.GetValueOrDefault(s.FolderId) < MaxFolderFailures) // nach mehreren Fehlschlägen ruht der Ordner bis zur nächsten Sitzung
                .ToList();
            if (todo.Count == 0)
            {
                Volatile.Write(ref _firstPassDone, 1);
                return SeriesPassReport.Empty;
            }

            var total = Math.Max(1, todo.Sum(s => s.Images));
            PublishStatus(new SeriesIndexStatus(true, 0, total), force: true);
            var index = 0;
            while (index < todo.Count)
            {
                token.ThrowIfCancellationRequested();
                await WaitWhileSuspendedAsync(token).ConfigureAwait(false);
                await WaitWhileScanningAsync(todo[index].LibraryId, token).ConfigureAwait(false);
                using var turn = await TurnAsync(token).ConfigureAwait(false);
                counts.SinceCheck.Restart(); // Warten auf die Spur ist keine Arbeit
                var files = 0;
                while (index < todo.Count && files < SeriesLimits.MaxBatchFiles)
                {
                    counts.Checked();
                    if (files > 0 && !MayContinue(todo[index].LibraryId))
                    {
                        counts.Yields++;
                        break; // Spur abgeben (Vorrang, Pause, Einlesen) — oben wird neu gewartet
                    }

                    var folder = todo[index];
                    var folderClock = Stopwatch.StartNew();
                    try
                    {
                        var outcome = await ProcessFolderAsync(reader, folder, settings, offline, counts, token).ConfigureAwait(false);
                        if (outcome.Changed.Count > 0)
                        {
                            Collect(changedByLibrary, folder.LibraryId, outcome.Changed);
                        }

                        if (outcome.Existing.Count > 0)
                        {
                            Collect(existingByLibrary, folder.LibraryId, outcome.Existing);
                        }

                        _forced.TryRemove(folder.FolderId, out _);
                        _failures.TryRemove(folder.FolderId, out _);
                    }
                    catch (FolderInterruptedException)
                    {
                        counts.Yields++;
                        break; // pausiert mitten im Ordner: Spur abgeben, derselbe Ordner kommt später noch einmal (nichts geschrieben)
                    }
                    catch (Exception ex) when (IsFolderFailure(ex, token))
                    {
                        // ein Ordner scheitert (z. B. Fremdschlüssel nach gleichzeitigem Löschen, unerwarteter Fehler): nichts geschrieben,
                        // kein neuer Stand — ein späterer Durchgang versucht ihn noch einmal (vorgemerkt), dieser läuft mit den übrigen
                        // Ordnern weiter (Nachtrag 0.5.54); nach MaxFolderFailures ruht er bis zur nächsten Sitzung (kein Dauer-Neuversuch)
                        _forced[folder.FolderId] = 0;
                        var failures = _failures.AddOrUpdate(folder.FolderId, 1, (_, n) => n + 1);
                        _logger.Log(failures is 1 or MaxFolderFailures ? LogLevel.Warning : LogLevel.Debug,
                            "Serien: Ordner {FolderId} nicht erkannt ({Error}, {Count}. Mal) — {Next}", folder.FolderId, ex.GetType().Name, failures,
                            failures >= MaxFolderFailures ? "ruht bis zum nächsten Start" : "später neu");
                        _logger.LogDebug(ex, "Serien: Fehler im Ordner {FolderId}", folder.FolderId); // Meldung kann Pfade enthalten: nur Debug
                    }

                    counts.LongestFolder = TimeSpan.FromTicks(Math.Max(counts.LongestFolder.Ticks, folderClock.Elapsed.Ticks));
                    index++;
                    files += Math.Max(1, folder.Images);
                    counts.Folders++;
                    counts.Photos += folder.Images;
                    PublishStatus(new SeriesIndexStatus(true, Math.Min(total, counts.Photos), total));
                }
            }

            Volatile.Write(ref _firstPassDone, 1);
            var changed = changedByLibrary.Values.Sum(s => s.Count);
            _logger.LogInformation(
                "Serien: {Folders} Ordner ({Photos} Fotos) in {Seconds:N1} s — {Changed} Serien geändert, {Read} Dateiköpfe gelesen, {NotLocal} nicht lokal, {Pairs} Bildpaare, {Existing} vorhandene Ergebnisse",
                counts.Folders, counts.Photos, clock.Elapsed.TotalSeconds, changed, counts.DetailsRead, counts.NotLocal, counts.OverlapPairs, counts.Existing);
            return new SeriesPassReport(counts.Folders, counts.Photos, changed, counts.DetailsRead, counts.NotLocal, counts.OverlapPairs, counts.Existing, clock.Elapsed,
                counts.LongestFolder, counts.Yields, counts.LongestStretch);
        }
        finally
        {
            try
            {
                if (_overlap is not null)
                {
                    await _overlap.ReleaseAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug(ex, "Serien: Hilfsprozess der Bildprüfung nicht sauber beendet");
            }

            if (Status.IsRunning || Status.Message is not null)
            {
                PublishStatus(SeriesIndexStatus.Idle, force: true);
            }

            foreach (var (library, ids) in changedByLibrary)
            {
                Send(new SeriesChangedMessage(library, SeriesChangeKind.Detected, ids.Order().ToList()));
            }

            foreach (var (library, ids) in existingByLibrary)
            {
                Send(new SeriesChangedMessage(library, SeriesChangeKind.ExistingResult, ids.Order().ToList()));
            }

            _passLock.Release();
        }
    }

    private static void Collect(Dictionary<int, HashSet<int>> map, int libraryId, IEnumerable<int> ids)
    {
        if (!map.TryGetValue(libraryId, out var set))
        {
            map[libraryId] = set = [];
        }

        set.UnionWith(ids);
    }

    private sealed record FolderOutcome(List<int> Changed, List<int> Existing);

    /// <summary>Ein Ordner: Stufe A–C, Abgleich, Schreiben in einer Transaktion.</summary>
    private async Task<FolderOutcome> ProcessFolderAsync(SqliteConnection reader, SeriesFolderState folder, SeriesSettings settings,
        IReadOnlyList<string> offline, PassCounts counts, CancellationToken ct)
    {
        var rows = await Task.Run(() => SeriesCatalog.LoadPhotos(reader, folder.FolderId, folder.Path), ct).ConfigureAwait(false);
        var byId = rows.ToDictionary(r => r.Photo.FileId);
        var stageA = SeriesDetector.FindRuns(folder.Name, rows.Select(r => r.Photo).ToList(), settings);
        var candidates = stageA.Runs.SelectMany(r => r.Photos).Select(p => p.FileId).Distinct().ToList();

        // Stufe B: nur Kandidaten, nur lokale Dateien — Platzhalter und nicht erreichbare Wurzeln werden nie geöffnet
        var rootOffline = offline.Count > 0 && IsUnderAny(Path.TrimEndingDirectorySeparator(folder.Path) + Path.DirectorySeparatorChar, offline);
        var newDetails = new List<(int FileId, DateTime Modified, CaptureDetails Details)>();
        var updated = new Dictionary<int, SeriesPhoto>(candidates.Count);
        var incomplete = 0; // lokal Nachzuholendes (gesperrte Datei, Bildprüfung ausgefallen): Anhang „|r“ — die nächste Sitzung prüft neu
        foreach (var chunk in candidates.Chunk(YieldEvery))
        {
            await YieldToForegroundAsync(counts, ct).ConfigureAwait(false); // Vorrang auch mitten in einem großen Ordner (Dateiköpfe einer Festplatte)
            await Task.Run(() => RunLowPriority(() => ReadChunk(chunk)), ct).ConfigureAwait(false);
        }

        int ReadChunk(int[] chunk)
        {
            foreach (var id in chunk)
            {
                ct.ThrowIfCancellationRequested();
                var row = byId[id];
                var access = rootOffline ? SeriesPhotoAccess.Unreachable : AccessOf(row.FullPath);
                var details = row.Photo.Details;
                if (access == SeriesPhotoAccess.Local && !row.DetailsValid)
                {
                    var (read, opened) = ReadDetails(row.FullPath);
                    counts.DetailsRead++;
                    if (read is not null || opened)
                    {
                        // gelesen — auch „nichts gefunden“ merken
                        details = read ?? CaptureDetails.Empty;
                        newDetails.Add((id, row.ModifiedAtUtc, details.Value));
                    }
                    else
                    {
                        incomplete++; // nicht lesbar (gesperrt, Fehler): nichts merken, die nächste Sitzung versucht es noch einmal
                    }
                }
                else if (access != SeriesPhotoAccess.Local)
                {
                    counts.NotLocal++;
                }

                updated[id] = row.Photo with { Access = access, Details = details };
            }

            return chunk.Length;
        }

        var runs = stageA.Runs.Select(r => r with { Photos = r.Photos.Select(p => updated.GetValueOrDefault(p.FileId, p)).ToList() }).ToList();
        var detected = new List<DetectedSeries>();
        foreach (var run in runs)
        {
            ct.ThrowIfCancellationRequested();
            if (run.Kind != SeriesRunKind.Tight)
            {
                if (SeriesClassifier.Classify(run, null, settings) is { } direct)
                {
                    detected.Add(direct);
                }

                continue;
            }

            // Belichtungs- bzw. Fokusreihe braucht keine Bildprüfung; sonst Stufe C (Schwenk oder Stand?)
            var pre = SeriesClassifier.Classify(run, null, settings);
            if (pre is { Kind: SeriesKind.ExposureBracket or SeriesKind.FocusBracket })
            {
                detected.Add(pre);
                continue;
            }

            await YieldToForegroundAsync(counts, ct).ConfigureAwait(false);
            var (pairs, retry) = await OverlapAsync(reader, folder.LibraryId, run, byId, counts, ct).ConfigureAwait(false);
            if (retry)
            {
                incomplete++; // Bildprüfung ausgefallen, obwohl lokal möglich (Hilfsprozess aus, Vorschaubilder fehlen bzw. unlesbar)
            }

            var result = pairs is null ? pre : SeriesClassifier.Classify(run, pairs, settings);
            if (result is not null)
            {
                detected.Add(result);
            }
        }

        var notLocal = updated.Values.Count(p => p.Access != SeriesPhotoAccess.Local);
        return await Task.Run(async () =>
        {
            var now = DateTime.UtcNow;
            using var writer = _factory.OpenSqliteConnection();
            using var tx = await _factory.BusyRetry.BeginTransactionAsync(writer, ct).ConfigureAwait(false);

            // gespeicherte Serien und Ordnerinhalt erst in der Schreib-Transaktion lesen (Nachtrag 0.5.54): eine gleichzeitige Änderung
            // des Benutzers („herausnehmen“, „hinzufügen“, „Keine Serie“, Rückgängig) ist dann entweder schon da oder wartet auf uns —
            // ein älterer Stand kann sie nicht mehr überschreiben. Kosten: zwei kleine Abfragen über Indizes, der Abgleich ist rein.
            var stored = SeriesCatalog.LoadStored(writer, folder.FolderId, tx);
            var inFolder = SeriesCatalog.LoadFolderFileIds(writer, folder.FolderId, tx); // auch „fehlt“ (Handarbeit bleibt)
            var plan = SeriesReconciler.Plan(stored.Select(s => s.Series).ToList(), detected, inFolder);
            var before = stored.ToDictionary(s => s.Series.Id, s => s.Fields);
            SeriesCatalog.WriteDetails(writer, tx, newDetails, now);
            var (changed, written) = SeriesCatalog.WritePlan(writer, tx, folder, plan, before, now);
            var existing = new List<int>();
            foreach (var (planned, id) in written)
            {
                // schon vorhandene Ergebnisse nur für offene Panoramen — nicht für „Keine Serie“ (Nachtrag 0.5.54)
                if (planned.State != SeriesState.Dismissed && planned.Detected is { Kind: SeriesKind.Panorama } d && d.Camera is { } camera && d.First is { } from && d.Last is { } to)
                {
                    // Quellen: nur Fotos, die die Erkennung im Ordner kennt — ohne „fehlt“-markierte, Ergebnisse und Fassungen, die
                    // über „hinzufügen“ in der Serie stehen können (sonst KeyNotFoundException, Nachtrag 0.5.54)
                    var reference = planned.Items.Where(i => i.Origin != SeriesItemOrigin.Excluded).OrderBy(i => i.Position)
                        .Select(i => updated.TryGetValue(i.FileId, out var p) ? p : byId.GetValueOrDefault(i.FileId)?.Photo)
                        .OfType<SeriesPhoto>().ToList();
                    var sources = reference.Select(p => p.FileId).ToList();
                    if (sources.Count < 2)
                    {
                        continue;
                    }

                    foreach (var candidate in SeriesCatalog.LoadResultCandidates(writer, tx, folder.LibraryId, camera, from - SeriesLimits.ExistingResultSlack, to + SeriesLimits.ExistingResultSlack))
                    {
                        if (IsWideResult(candidate, reference, () => SeriesCatalog.CountSameDimensions(writer, tx, folder.LibraryId, camera, candidate.Width ?? 0, candidate.Height ?? 0, candidate.FileId))
                            && SeriesCatalog.LinkExistingResult(writer, tx, candidate.FileId, id, d.Projection, sources, now))
                        {
                            existing.Add(id);
                            counts.Existing++;
                        }
                    }
                }
            }

            SeriesCatalog.WriteFolderScan(writer, tx, folder.FolderId, folder.Signature, notLocal, now, incomplete);
            tx.Commit();
            return new FolderOutcome(changed, existing);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Schon vorhandenes Ergebnis? Seitenverhältnis ≥ 2 : 1 (lange durch kurze Kante; auch hochkant) oder ≥ 1,5 × die Pixel eines
    /// Einzelbilds — Letzteres nur gegen Nicht-RAW-Quellen (der Katalog kennt bei DNG nur die eingebettete Vorschau) und nur, wenn
    /// die Maße kein Sensor-Format der Kamera sind (<paramref name="sameDimensions"/>: andere Bilder derselben Kamera mit genau diesen
    /// Maßen — eine hochauflösende Aufnahme in derselben Minute ist kein zusammengefügtes Ergebnis).
    /// </summary>
    internal static bool IsWideResult(SeriesPhoto candidate, IReadOnlyList<SeriesPhoto> sources, Func<int>? sameDimensions = null)
    {
        if (candidate.Aspect is { } aspect && aspect >= SeriesLimits.WideAspect
            && !(sources.Select(s => s.Aspect).Where(a => a is not null).Select(a => a!.Value).DefaultIfEmpty(1).Max() >= SeriesLimits.WideAspect * 0.95))
        {
            return true;
        }

        var pixels = sources.Where(s => !s.IsRaw).Select(s => s.Pixels).Where(p => p is not null).Select(p => p!.Value).Order().ToList();
        return pixels.Count > 0 && candidate.Pixels is { } px && px >= SeriesLimits.WidePixelFactor * pixels[pixels.Count / 2]
               && (sameDimensions is null || sameDimensions() < SeriesLimits.SensorFormatMinFiles);
    }

    /// <summary>
    /// Stufe C für einen Lauf: Vorschaubilder der Nachbarn (fehlende auf Vorrat erzeugen, nur lokal) und ORB-Abgleich; <c>Pairs</c> null =
    /// nicht möglich. <c>Retry</c> (Nachtrag 0.5.54): ausgefallen, obwohl ein Nachbarpaar lokal liegt (Hilfsprozess aus, Vorschaubilder
    /// fehlen bzw. unlesbar) — die nächste Sitzung prüft neu; nicht, wenn kein Nachbarpaar lokal liegt (das holt „|o“ nach) bzw. ohne
    /// Bildprüfung überhaupt.
    /// </summary>
    private async Task<(IReadOnlyList<OverlapMeasurement?>? Pairs, bool Retry)> OverlapAsync(SqliteConnection reader, int libraryId, SeriesRun run,
        Dictionary<int, SeriesPhotoRow> rows, PassCounts counts, CancellationToken ct)
    {
        var localPair = Enumerable.Range(1, Math.Max(0, run.Photos.Count - 1))
            .Any(i => run.Photos[i - 1].Access == SeriesPhotoAccess.Local && run.Photos[i].Access == SeriesPhotoAccess.Local);
        if (_overlap is null || !localPair)
        {
            return (null, false);
        }

        if (!_overlap.IsAvailable)
        {
            return (null, true);
        }

        var local = run.Photos.Where(p => p.Access == SeriesPhotoAccess.Local).Select(p => p.FileId).ToList();

        var thumbs = await Task.Run(() => SeriesCatalog.LoadThumbnails(reader, local, ThumbnailService.Size), ct).ConfigureAwait(false);
        var missing = local.Where(id => !thumbs.TryGetValue(id, out var path) || !File.Exists(path)).ToList();
        if (missing.Count > 0 && _thumbnails is not null)
        {
            foreach (var id in missing)
            {
                ct.ThrowIfCancellationRequested();
                if (!rows.TryGetValue(id, out var row) || !CloudFiles.IsLocallyAvailable(row.FullPath))
                {
                    continue; // inzwischen nur online: nie das Original lesen
                }

                await _thumbnails.CreateStockAsync(new ThumbnailRequest(libraryId, id, row.FullPath, MediaType.Image, row.ModifiedAtUtc), ct).ConfigureAwait(false);
            }

            foreach (var (id, path) in await Task.Run(() => SeriesCatalog.LoadThumbnails(reader, missing, ThumbnailService.Size), ct).ConfigureAwait(false))
            {
                thumbs[id] = path;
            }
        }

        var pairs = new List<OverlapPair>();
        var slots = new List<int>();
        for (var i = 1; i < run.Photos.Count; i++)
        {
            if (thumbs.TryGetValue(run.Photos[i - 1].FileId, out var a) && thumbs.TryGetValue(run.Photos[i].FileId, out var b) && File.Exists(a) && File.Exists(b))
            {
                pairs.Add(new OverlapPair { PathA = a, PathB = b });
                slots.Add(i - 1);
            }
        }

        if (pairs.Count == 0)
        {
            return (null, true); // Vorschaubilder fehlen
        }

        var measured = await _overlap.MeasureAsync(pairs, ct).ConfigureAwait(false);
        if (measured.All(m => m is null || m.Unreadable))
        {
            return (null, true); // nicht prüfbar (Vorschaubilder unlesbar, Hilfsprozess weg) — wie ohne Stufe C
        }

        counts.OverlapPairs += pairs.Count;
        var result = new OverlapMeasurement?[run.Photos.Count - 1];
        for (var k = 0; k < slots.Count; k++)
        {
            result[slots[k]] = measured[k];
        }

        return (result, false);
    }

    /// <summary>
    /// Dateikopf über den gemeinsamen Probe; <c>Opened</c> unterscheidet „gelesen, nichts gefunden“ (Datei lässt sich öffnen) von
    /// „nicht lesbar“ (gesperrt, Fehler) — Letzteres wird nicht gespeichert, damit ein späterer Durchgang es noch einmal versucht.
    /// </summary>
    private (CaptureDetails? Details, bool Opened) ReadDetails(string path)
    {
        var details = _probe is not null ? _probe.Read(path).Capture : CaptureDetailsReader.Read(path);
        return details is not null ? (details, true) : (null, CanOpen(path));
    }

    private static bool CanOpen(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Darf eine Datei gelesen werden? Nur über die Attribute (kein Download): Platzhalter = nur online, fehlt = nicht erreichbar.</summary>
    internal static SeriesPhotoAccess AccessOf(string path)
    {
        var attributes = CloudFiles.TryGetAttributes(path);
        if (attributes is null || (attributes.Value & FileAttributes.Directory) != 0)
        {
            return SeriesPhotoAccess.Unreachable;
        }

        return CloudFiles.IsOnlineOnly(attributes.Value) ? SeriesPhotoAccess.OnlineOnly : SeriesPhotoAccess.Local;
    }

    private static T RunLowPriority<T>(Func<T> work)
    {
        var thread = Thread.CurrentThread;
        var previous = thread.Priority;
        try
        {
            thread.Priority = ThreadPriority.BelowNormal;
            return work();
        }
        finally
        {
            thread.Priority = previous;
        }
    }

    private async Task<IReadOnlyList<string>> LoadOfflineRootsAsync(CancellationToken ct)
    {
        List<string> roots;
        await using (var ctx = _factory.Create())
        {
            roots = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(ctx.LibraryRoots.Select(r => r.Path), ct).ConfigureAwait(false);
        }

        var offline = new List<string>();
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!await RootAvailabilityProbe.IsAvailableAsync(root, ct).ConfigureAwait(false))
            {
                offline.Add(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar);
            }
        }

        return offline;
    }

    private static bool IsUnderAny(string path, IReadOnlyList<string> roots)
        => roots.Any(root => path.StartsWith(root, StringComparison.OrdinalIgnoreCase));

    /// <summary>So viele Dateiköpfe liest die Erkennung, bevor sie wieder nach dem Vorrang fragt.</summary>
    private const int YieldEvery = 16;

    /// <summary>Wie oft die Erkennung mitten in einem Ordner nachsieht, ob der Vordergrund wieder frei ist.</summary>
    private static readonly TimeSpan YieldPollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>Pause bzw. „Alle pausieren“ mitten in einem Ordner: Spur abgeben (der Ordner kommt später noch einmal).</summary>
    private sealed class FolderInterruptedException : Exception;

    /// <summary>
    /// Abgabestelle mitten in einem Ordner: solange der Planer die Aufgabe anhält (Vorrang des Benutzers, Einlesen, Umzug), wartet sie
    /// hier — alle Dateiaufgaben sind dann ohnehin angehalten. Ist sie pausiert, bricht sie den Ordner ab und gibt die Spur frei.
    /// </summary>
    private async Task YieldToForegroundAsync(PassCounts counts, CancellationToken ct)
    {
        counts.Checked();
        if (_planner is null)
        {
            return;
        }

        var waited = false;
        while (!_planner.CanRun(Job))
        {
            if (_planner.IsPaused(Job) || _planner.AllPaused)
            {
                throw new FolderInterruptedException();
            }

            waited = true;
            await Task.Delay(YieldPollInterval, ct).ConfigureAwait(false);
        }

        if (waited)
        {
            counts.SinceCheck.Restart();
        }
    }

    /// <summary>
    /// Scheitert nur dieser Ordner (Nachtrag 0.5.54)? Alles außer Abbruch, gesperrtem bzw. umziehendem Katalog und Speichermangel — die
    /// beenden bzw. wiederholen den ganzen Durchgang (<see cref="RunPassSafelyAsync"/>).
    /// </summary>
    private static bool IsFolderFailure(Exception ex, CancellationToken token)
        => !(ex is OperationCanceledException && token.IsCancellationRequested)
           && ex is not (FolderInterruptedException or DatabaseSuspendedException or OutOfMemoryException)
           && ex.InnerException is not DatabaseSuspendedException
           && !SqliteBusyRetry.IsBusy(ex);

    /// <summary>Darf der nächste Ordner beginnen? Planer (Pause, Einlesen, Umzug, Vorrang, wichtigere Dateiaufgabe wartet), sonst Scan-Sperre.</summary>
    private bool MayContinue(int libraryId)
    {
        if (_planner is not null)
        {
            return _planner.CanRun(Job) && !_planner.HasWaitingAhead(Job);
        }

        return (_factory as IDatabaseAccessGate)?.IsSuspended != true && _scanGate?.IsBusy(libraryId) != true;
    }

    private async ValueTask<IDisposable?> TurnAsync(CancellationToken token)
        => _planner is null ? null : await _planner.AcquireAsync(Job, token).ConfigureAwait(false);

    private async Task WaitWhileSuspendedAsync(CancellationToken token)
    {
        while ((_factory as IDatabaseAccessGate)?.IsSuspended == true)
        {
            await Task.Delay(BusyDelay, token).ConfigureAwait(false);
        }
    }

    /// <summary>Ohne Planer (Tests): warten, solange die Bibliothek eingelesen wird; mit Planer wartet <see cref="TurnAsync"/>.</summary>
    private async Task WaitWhileScanningAsync(int libraryId, CancellationToken token)
    {
        while (_planner is null && _scanGate?.IsBusy(libraryId) == true)
        {
            await Task.Delay(BusyDelay, token).ConfigureAwait(false);
        }
    }

    private void PublishStatus(SeriesIndexStatus status, bool force = false)
    {
        lock (_statusLock)
        {
            var now = DateTime.UtcNow;
            Volatile.Write(ref _status, status);
            if (!force && now - _lastStatusUtc < StatusInterval)
            {
                return;
            }

            _lastStatusUtc = now;
        }

        Send(new SeriesIndexStatusMessage(status));
    }

    private void Send<TMessage>(TMessage message)
        where TMessage : class
    {
        try
        {
            _messenger.Send(message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Empfänger der {Message} warf eine Ausnahme", typeof(TMessage).Name);
        }
    }

    public void Dispose()
    {
        _messenger.UnregisterAll(this);
        _stop.Cancel();
        _stop.Dispose();
        _runSignal.Dispose();
    }

    /// <summary>Zähler eines Durchgangs (ein Ordner zur Zeit, daher ohne Sperre).</summary>
    private sealed class PassCounts
    {
        public int Folders { get; set; }

        public int Photos { get; set; }

        public int DetailsRead { get; set; }

        public int NotLocal { get; set; }

        public int OverlapPairs { get; set; }

        public int Existing { get; set; }

        public TimeSpan LongestFolder { get; set; }

        public int Yields { get; set; }

        public TimeSpan LongestStretch { get; set; }

        /// <summary>Seit der letzten Rückfrage beim Planer.</summary>
        public Stopwatch SinceCheck { get; } = Stopwatch.StartNew();

        /// <summary>Rückfrage beim Planer: längste Strecke ohne Rückfrage merken, Uhr neu starten.</summary>
        public void Checked()
        {
            LongestStretch = TimeSpan.FromTicks(Math.Max(LongestStretch.Ticks, SinceCheck.Elapsed.Ticks));
            SinceCheck.Restart();
        }
    }
}
