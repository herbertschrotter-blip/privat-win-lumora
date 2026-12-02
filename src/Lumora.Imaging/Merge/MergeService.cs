using System.Globalization;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge.Panorama;
using Lumora.Imaging.Merge.Panorama.Hugin;
using Lumora.Imaging.Protocol;
using Lumora.Imaging.Protocol.Raw;
using Lumora.Imaging.Worker;
using Lumora.Services.Activity;
using Lumora.Services.Albums;
using Lumora.Services.Background;
using Lumora.Services.Cloud;
using Lumora.Services.Database;
using Lumora.Services.Infrastructure;
using Lumora.Services.Operations;

namespace Lumora.Imaging.Merge;

/// <summary>
/// Merge-Dienst (ADR-0078, Bau Stufe 1 Teil A): Analyse der Auswahl aus dem Katalog, Vorschau-Sitzungen über den Hilfsprozess,
/// Einstellungen. Das Rechnen und Speichern steckt in <see cref="MergePreviewSession"/>. Kennt seine offenen Sitzungen: Ende der
/// Katalog-Sitzung (<see cref="DisposeAsync"/>, vor dem Entsorgen der Dienste bzw. dem Aushängen) bricht alle ab — auch ein
/// laufendes Speichern — und wartet, bis ihre Hilfsprozesse beendet sind (0.5.48).
/// </summary>
public sealed class MergeService : IMergeService, IAsyncDisposable, IDisposable
{
    /// <summary>Zeit-Nachbarn: gleicher Ordner, gleiche Kamera, ± 2 min (ADR-0078 Punkt 7).</summary>
    public static readonly TimeSpan NeighborWindow = TimeSpan.FromMinutes(2);

    /// <summary>Endungen der Begleitfassung eines RAW in Reihenfolge des Vorzugs (JPEG zuerst), je klein, groß und mit großem Anfang (S6).</summary>
    private static readonly string[] CompanionSiblingNames = [.. new[] { ".jpg", ".jpeg", ".jpe", ".heic", ".heif", ".tif", ".tiff", ".png" }
        .SelectMany(e => new[] { e, e.ToUpperInvariant(), "." + char.ToUpperInvariant(e[1]) + e[2..] }).Distinct()];

    private readonly ILibraryContextFactory _factory;
    private readonly IImagingWorkerHost _host;
    private readonly IPanoramaStitcher _stitcher;
    private readonly IFileOperationService _fileOps;
    private readonly IMergeSettingsStore _settings;
    private readonly ICatalogStoragePaths _storage;
    private readonly IAlbumService? _albums;
    private readonly IActivityCenter? _activities;
    private readonly IForegroundWork? _foreground;
    private readonly IMessenger _messenger;
    private readonly ILogger _logger;
    private readonly IMergeInpainter? _inpainter;
    private readonly IPanoramaStitcher? _hugin;
    private readonly IHuginRuntime? _huginRuntime;
    private readonly SemaphoreSlim _availabilityLock = new(1, 1);
    private readonly Lock _sessionsLock = new();
    private readonly HashSet<MergePreviewSession> _sessions = [];
    private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private MergeAvailability? _availability;
    private DateTime _availabilityAtUtc;

    /// <summary>
    /// Wie lange eine Prüfung ohne Raw-Bilderweiterung (bzw. mit gescheiterter Abfrage) gilt (Nachtrag 0.5.59 S4): bis 0.5.58 blieb „fehlt“ bis
    /// zum Neustart, auch wenn die Erweiterung inzwischen aus dem Store kam.
    /// </summary>
    internal static TimeSpan RawCodecRecheck { get; set; } = TimeSpan.FromSeconds(30);

    private bool IsFresh(MergeAvailability a) => !a.Available || a.RawCodec == true || DateTime.UtcNow - _availabilityAtUtc < RawCodecRecheck;
    private int _tempCleaned;
    private int _disposing;

    public MergeService(
        ILibraryContextFactory factory,
        IImagingWorkerHost host,
        IPanoramaStitcher stitcher,
        IFileOperationService fileOps,
        IMergeSettingsStore settings,
        ICatalogStoragePaths storage,
        IAlbumService? albums = null,
        IActivityCenter? activities = null,
        IForegroundWork? foreground = null,
        IMessenger? messenger = null,
        ILogger<MergeService>? logger = null,
        IMergeInpainter? inpainter = null,
        IPanoramaStitcher? hugin = null,
        IHuginRuntime? huginRuntime = null)
    {
        _inpainter = inpainter;
        _hugin = hugin;
        _huginRuntime = huginRuntime;
        _factory = factory;
        _host = host;
        _stitcher = stitcher;
        _fileOps = fileOps;
        _settings = settings;
        _storage = storage;
        _albums = albums;
        _activities = activities;
        _foreground = foreground;
        _messenger = messenger ?? WeakReferenceMessenger.Default;
        _logger = logger ?? (ILogger)NullLogger.Instance;
    }

    internal ILibraryContextFactory Factory => _factory;

    internal IImagingWorkerHost Host => _host;

    internal IPanoramaStitcher Stitcher => _stitcher;

    /// <summary>Werkzeug einer Sitzung (Stufe 3 Teil C): eigene Kette oder Hugin (nur wenn bereit, sonst Fehler mit Grund).</summary>
    internal IPanoramaStitcher StitcherFor(MergeTool tool)
    {
        if (tool != MergeTool.Hugin)
        {
            return _stitcher;
        }

        var status = HuginStatusNow();
        return status.IsReady && _hugin is not null ? _hugin : throw new MergeException(status.Reason ?? MergeTexts.HuginNotInstalled);
    }

    /// <summary>Hugin-Version für Rezept und Fertig-Ansicht.</summary>
    internal string? HuginVersion => _huginRuntime?.GetStatus().Version;

    /// <summary>
    /// Zustand von Hugin; in der versteckten Bibliothek nur, solange belegt ist, dass Hugin nichts außerhalb des Containers schreibt
    /// (ADR-0078 Punkt 13, Nachtrag 0.5.58).
    /// </summary>
    private HuginStatus HuginStatusNow()
    {
        if (_hugin is null || _huginRuntime is null)
        {
            return new HuginStatus(HuginState.NotInstalled, null, MergeTexts.HuginNotInstalled);
        }

        var status = _huginRuntime.GetStatus();
        return status.IsReady && _storage.IsHidden && !HuginPanoramaStitcher.AllowedInHiddenLibrary
            ? status with { State = HuginState.BlockedHidden, Reason = MergeTexts.HuginHidden }
            : status;
    }

    public Task<HuginStatus> GetHuginStatusAsync(CancellationToken ct = default) => Task.Run(HuginStatusNow, ct);

    public Task RememberToolAsync(MergeTool tool, CancellationToken ct = default) => _settings.RememberToolAsync(tool, ct);

    internal IFileOperationService FileOps => _fileOps;

    internal IMergeSettingsStore SettingsStore => _settings;

    internal ICatalogStoragePaths Storage => _storage;

    internal IAlbumService? Albums => _albums;

    internal IActivityCenter? Activities => _activities;

    internal IForegroundWork? Foreground => _foreground;

    internal IMessenger Messenger => _messenger;

    internal ILogger Logger => _logger;

    /// <summary>Lücken mit LaMa füllen (Stufe 3), null = nur OpenCV im Hilfsprozess.</summary>
    internal IMergeInpainter? Inpainter => _inpainter;

    /// <summary>
    /// Verfügbarkeit; gemerkt wird nur, was sich in dieser Sitzung nicht mehr ändert (Programmdatei fehlt bzw. OpenCV geladen) —
    /// ein einmaliger Startfehler (Virenscanner, zu wenig Speicher, Zeitgrenze) wird beim nächsten Versuch neu geprüft (0.5.48).
    /// </summary>
    public async Task<MergeAvailability> GetAvailabilityAsync(CancellationToken ct = default)
    {
        if (_availability is { } known && IsFresh(known))
        {
            return known;
        }

        await _availabilityLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_availability is { } again && IsFresh(again))
            {
                return again;
            }

            if (!_host.IsInstalled)
            {
                return _availability = new MergeAvailability(false, "Der Rechen-Prozess für „Zusammenfügen“ fehlt im Programmordner.", null);
            }

            try
            {
                await using var probe = await _host.StartAsync(1, ct).ConfigureAwait(false);
                // Stufe 3: Raw-Bilderweiterung vorhanden? (für Rohformate ohne eigene Entwicklung)
                bool? codec = null;
                string? codecVersion = null;
                try
                {
                    var caps = await probe.RunAsync<CapabilitiesResult>(id => new CapabilitiesRequest { Id = id }, null, ct).ConfigureAwait(false);
                    codec = caps.RawCodec;
                    codecVersion = caps.RawCodecVersion;
                }
                catch (ImagingWorkerException ex)
                {
                    _logger.LogDebug("Zusammenfügen: Fähigkeiten nicht abgefragt ({Failure})", ex.Failure);
                }

                _availabilityAtUtc = DateTime.UtcNow;
                return _availability = new MergeAvailability(true, null, probe.OpenCvVersion, RawCodec: codec, RawCodecVersion: codecVersion);
            }
            catch (ImagingWorkerException ex) when (ex.Failure == ImagingFailure.NotFound)
            {
                return _availability = new MergeAvailability(false, ex.Message, null);
            }
            catch (ImagingWorkerException ex)
            {
                _logger.LogWarning("Zusammenfügen: OpenCV nicht verfügbar ({Failure})", ex.Failure);
                return new MergeAvailability(false, "OpenCV ließ sich nicht laden (VC-Laufzeit oder Virenscanner?) — „Zusammenfügen“ ist gerade nicht verfügbar.", null, Transient: true);
            }
        }
        finally
        {
            _availabilityLock.Release();
        }
    }

    public Task<MergeSettings> LoadSettingsAsync(CancellationToken ct = default) => _settings.LoadAsync(ct);

    public Task SaveSettingsAsync(MergeSettings settings, CancellationToken ct = default) => _settings.SaveAsync(settings, ct);

    public Task RememberColorBoostAsync(int percent, CancellationToken ct = default) => _settings.RememberColorBoostAsync(percent, ct);

    public Task RememberSphereFormAsync(MergeSphereForm form, CancellationToken ct = default) => _settings.RememberSphereFormAsync(form, ct);

    public Task RememberChoicesAsync(MergeSourceChoice? source, MergeOutputFormat? format, MergeSize? size, CancellationToken ct = default)
        => _settings.RememberChoicesAsync(source, format, size, ct);

    public async Task<bool> IsInpaintModelReadyAsync(CancellationToken ct = default)
    {
        if (_inpainter is null)
        {
            return false;
        }

        try
        {
            return await _inpainter.IsAvailableAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            _logger.LogDebug("Zusammenfügen: LaMa-Modell nicht prüfbar ({Error})", ex.GetType().Name);
            return false;
        }
    }

    public IMergePreviewSession OpenPreviewSession(MergeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        CleanStaleTempOnce();
        var session = new MergePreviewSession(this, request);
        lock (_sessionsLock)
        {
            // unter der Sperre: DisposeAsync setzt das Ende vor seinem Schnappschuss — keine Sitzung rutscht durch
            if (Volatile.Read(ref _disposing) != 0)
            {
                throw new MergeException("„Zusammenfügen“ ist beendet — die Bibliothek wird gerade geschlossen.");
            }

            _sessions.Add(session);
        }

        return session;
    }

    // ------------------------------------------------------------------ Sitzungen und Ende

    /// <summary>true, solange eine Sitzung speichert (auch nach „Im Hintergrund weiterrechnen“, Fenster zu).</summary>
    public bool IsSaving
    {
        get
        {
            lock (_sessionsLock)
            {
                return _sessions.Any(s => s.IsSaving);
            }
        }
    }

    /// <summary>Bricht laufende Speichern ab (Rückfrage „Abbrechen und …“ beim Zusperren, Wechseln, Beenden).</summary>
    public void CancelSaves()
    {
        foreach (var session in Snapshot().Where(s => s.IsSaving))
        {
            session.CancelSave();
        }
    }

    internal void Forget(MergePreviewSession session)
    {
        lock (_sessionsLock)
        {
            _sessions.Remove(session);
        }
    }

    private List<MergePreviewSession> Snapshot()
    {
        lock (_sessionsLock)
        {
            return [.. _sessions];
        }
    }

    /// <summary>
    /// Ende der Katalog-Sitzung: keine neuen Sitzungen, alle offenen abbrechen (auch ein Speichern) und warten, bis sie
    /// aufgeräumt und ihre Hilfsprozesse beendet sind. Mehrfach aufrufbar.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposing, 1) != 0)
        {
            await _disposed.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            var sessions = Snapshot();
            if (sessions.Count > 0)
            {
                _logger.LogInformation("Zusammenfügen: Sitzungsende — {Count} offene Sitzung(en) werden abgebrochen", sessions.Count);
            }

            foreach (var session in sessions)
            {
                session.Abandon();
            }

            await Task.WhenAll(sessions.Select(s => s.DisposeAsync().AsTask())).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Zusammenfügen: Sitzungsende nicht sauber ({Error})", ex.GetType().Name);
        }
        finally
        {
            _disposed.TrySetResult();
        }
    }

    /// <summary>Synchron für den DI-Container (Beenden): wie <see cref="DisposeAsync"/>, höchstens 20 s.</summary>
    public void Dispose()
    {
        if (_disposed.Task.IsCompleted)
        {
            return;
        }

        if (!DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(20)))
        {
            _logger.LogWarning("Zusammenfügen: Sitzungsende dauerte zu lange");
        }
    }

    // ------------------------------------------------------------------ Analyse

    internal sealed record SourceRow(int Id, int LibraryId, int FolderId, string FolderPath, string Name, string Extension, MediaType MediaType, bool Missing,
        long Size, int? Width, int? Height, DateTime? CapturedAt, DateTime ModifiedAtUtc, string? CameraModel)
    {
        public string FullPath => Path.Combine(FolderPath, Name);

        public DateTime SortTime => CapturedAt ?? ModifiedAtUtc;
    }

    public Task<MergeAnalysis> AnalyzeAsync(IReadOnlyList<int> fileIds, CancellationToken ct = default)
        => AnalyzeAsync(fileIds, MergeSourceChoice.Auto, ct);

    /// <summary>Ein Foto der Auswahl: JPEG- und/oder RAW-Fassung (Geschwister im selben Ordner mit gleichem Namensstamm).</summary>
    private sealed class Photo
    {
        public SourceRow? Jpeg { get; set; }

        public SourceRow? Raw { get; set; }

        public RawProbe? RawInfo { get; set; }
    }

    /// <summary>Wie ein RAW gelesen würde (Vorhersage für die Analyse; der Hilfsprozess entscheidet endgültig).</summary>
    internal sealed record RawProbe(MergeSourceDecode Decode, string? Reason, bool Readable);

    public Task<MergeAnalysis> AnalyzeAsync(IReadOnlyList<int> fileIds, MergeSourceChoice choice, CancellationToken ct = default)
        => AnalyzeAsync(fileIds, choice, rawOnlineAllowed: true, ct);

    /// <param name="rawOnlineAllowed">false (Sitzung bzw. Stapel ohne Download-Zustimmung): ein RAW nur in OneDrive mit lokalem JPEG daneben
    /// wird über das JPEG gelesen statt ausgelassen (Nachtrag 0.5.59 S1).</param>
    internal async Task<MergeAnalysis> AnalyzeAsync(IReadOnlyList<int> fileIds, MergeSourceChoice choice, bool rawOnlineAllowed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fileIds);
        var ids = fileIds.Distinct().ToList();
        var rows = await LoadRowsAsync(ids, ct).ConfigureAwait(false);
        var notes = new List<MergeNote>();
        var libraries = rows.Select(r => r.LibraryId).Distinct().ToList();
        var mixed = libraries.Count > 1;
        if (mixed)
        {
            notes.Add(new MergeNote("mixed-libraries", "Die Fotos stammen aus verschiedenen Bibliotheken — Zusammenfügen geht nur innerhalb einer Bibliothek."));
        }

        // Fotos: ein RAW und sein JPEG-Geschwister (gleicher Ordner, gleicher Namensstamm) sind EIN Foto (Stufe 3)
        var photos = new List<Photo>();
        var byKey = new Dictionary<(int, string), Photo>();
        foreach (var row in rows)
        {
            var raw = IsRaw(row.Extension);
            var jpeg = IsCompanion(row.Extension); // JPEG, HEIC/HEIF, TIFF, PNG desselben Stamms (S6: bis 0.5.58 nur JPEG)
            var key = (row.FolderId, Path.GetFileNameWithoutExtension(row.Name).ToUpperInvariant());
            if ((raw || jpeg) && byKey.TryGetValue(key, out var existing) && (raw ? existing.Raw is null : existing.Jpeg is null))
            {
                if (raw)
                {
                    existing.Raw = row;
                }
                else
                {
                    existing.Jpeg = row;
                }

                continue;
            }

            var photo = raw ? new Photo { Raw = row } : new Photo { Jpeg = row };
            photos.Add(photo);
            if (raw || jpeg)
            {
                byKey.TryAdd(key, photo);
            }
        }

        // fehlende Geschwister aus dem Katalog: JPEG zu RAW und RAW zu JPEG
        var chosen = new HashSet<int>(rows.Select(r => r.Id));
        var jpegSiblings = await SiblingsAsync(photos.Where(p => p.Raw is not null && p.Jpeg is null).Select(p => p.Raw!).ToList(), CompanionSiblingNames, ct).ConfigureAwait(false);
        var rawSiblings = await SiblingsAsync(photos.Where(p => p.Jpeg is not null && p.Raw is null && IsCompanion(p.Jpeg.Extension)).Select(p => p.Jpeg!).ToList(), RawSiblingNames, ct).ConfigureAwait(false);
        // jedes Geschwister nur einem Foto (Review 0.5.59: JPEG und HEIC desselben Stamms gewählt — beide bekamen dasselbe DNG)
        foreach (var photo in photos)
        {
            if (photo.Jpeg is null && jpegSiblings.TryGetValue(photo.Raw!.Id, out var j) && chosen.Add(j.Id))
            {
                photo.Jpeg = j;
            }
            else if (photo.Raw is null && photo.Jpeg is { } jp && rawSiblings.TryGetValue(jp.Id, out var r) && chosen.Add(r.Id))
            {
                photo.Raw = r;
            }
        }

        var codec = _availability?.RawCodec;
        foreach (var photo in photos.Where(p => p.Raw is not null))
        {
            photo.RawInfo = ProbeRaw(photo.Raw!, codec);
        }

        // Quelle: Automatisch = RAW, wenn für ALLE nutzbaren Fotos ein unterstütztes DNG da ist (eigene 16-bit-Entwicklung), sonst JPEG.
        // Nur nutzbare Fotos zählen (S7: ein Video oder ein fehlendes Foto machte aus 26 DNG-Paaren „JPEG“); hat ein Foto ein JPEG
        // daneben, zählt sein DNG nur, wenn es lokal liegt (S1: ein DNG nur in OneDrive galt als lesbar — Automatisch wählte RAW, und
        // ohne Download fiel die Serie aus, die vor Stufe 3 aus den JPEG lief)
        var candidates = photos.Where(IsCandidate).ToList();
        var withRaw = candidates.Count(p => p.RawInfo is { Readable: true });
        var withDng = candidates.Count(p => p.RawInfo is { Decode: MergeSourceDecode.Dng16, Readable: true });
        var withJpeg = candidates.Count(p => p.Jpeg is not null);
        var dngNotLocal = candidates.Count(p => p.Jpeg is not null && p.RawInfo is { Decode: MergeSourceDecode.Dng16, Readable: true } && StateOf(p.Raw!) != MergeSourceState.Usable);
        var allDng = candidates.Count > 0 && withDng == candidates.Count && dngNotLocal == 0;
        var resolved = choice switch
        {
            MergeSourceChoice.Jpeg => MergeSourceChoice.Jpeg,
            MergeSourceChoice.Raw => MergeSourceChoice.Raw,
            _ => allDng ? MergeSourceChoice.Raw : MergeSourceChoice.Jpeg,
        };

        var effective = new List<(SourceRow Row, Photo Photo, bool AsRaw)>();
        int rawReplaced = 0, rawExcluded = 0, rawDng = 0, rawCodec = 0;
        foreach (var photo in photos)
        {
            var useRaw = photo.Raw is not null && (photo.Jpeg is null || (resolved == MergeSourceChoice.Raw && photo.RawInfo is { Readable: true }
                && (rawOnlineAllowed || StateOf(photo.Raw) != MergeSourceState.OnlineOnly || StateOf(photo.Jpeg) != MergeSourceState.Usable)));
            if (useRaw)
            {
                if (photo.RawInfo is { Readable: true } info)
                {
                    if (info.Decode == MergeSourceDecode.Dng16)
                    {
                        rawDng++;
                    }
                    else
                    {
                        rawCodec++;
                    }
                }
                else
                {
                    rawExcluded++;
                }

                effective.Add((photo.Raw!, photo, true));
                continue;
            }

            if (photo.Raw is not null && photo.Jpeg is not null)
            {
                rawReplaced++;
            }

            effective.Add((photo.Jpeg!, photo, false));
        }

        var ordered = effective.OrderBy(e => e.Row.SortTime).ThenBy(e => e.Row.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var sources = new List<MergeSourceInfo>(ordered.Count);
        int onlineOnly = 0;
        long onlineBytes = 0;
        for (var i = 0; i < ordered.Count; i++)
        {
            var (row, photo, asRaw) = ordered[i];
            var state = StateOf(row);
            if (asRaw && state == MergeSourceState.Usable && photo.RawInfo is { Readable: false })
            {
                state = MergeSourceState.Raw; // nicht lesbar: weder eigene Entwicklung noch Raw-Bilderweiterung
            }

            if (state == MergeSourceState.OnlineOnly)
            {
                onlineOnly++;
                onlineBytes += row.Size;
            }

            var decode = asRaw ? photo.RawInfo?.Decode ?? MergeSourceDecode.RawCodec8 : MergeSourceDecode.Standard;
            var replaces = !asRaw && photo.Raw is not null && rows.Any(r => r.Id == photo.Raw.Id) ? photo.Raw.Id : (int?)null;
            sources.Add(new MergeSourceInfo(row.Id, i, row.Name, row.CapturedAt, row.CameraModel, row.Width, row.Height, row.Size, state, replaces,
                decode, photo.Raw?.Id, photo.Jpeg?.Id, photo.RawInfo?.Reason));
        }

        void Count(MergeSourceState state, string code, string singular, string plural)
        {
            var n = sources.Count(s => s.State == state);
            if (n > 0)
            {
                notes.Add(new MergeNote(code + ":" + n.ToString(CultureInfo.InvariantCulture), n == 1 ? singular : string.Create(CultureInfo.GetCultureInfo("de-DE"), $"{n:N0} {plural}")));
            }
        }

        Count(MergeSourceState.Video, "videos", "1 Video wird nicht verwendet.", "Videos werden nicht verwendet.");
        Count(MergeSourceState.Archive, "archives", "1 Archiv wird nicht verwendet.", "Archive werden nicht verwendet.");
        Count(MergeSourceState.Missing, "missing", "1 Foto fehlt und wird nicht verwendet.", "Fotos fehlen und werden nicht verwendet.");
        Count(MergeSourceState.Offline, "offline", "1 Foto liegt auf einem nicht erreichbaren Laufwerk.", "Fotos liegen auf einem nicht erreichbaren Laufwerk.");
        Count(MergeSourceState.Unsupported, "unsupported", "1 Datei hat ein Format, das sich nicht zusammenfügen lässt.", "Dateien haben ein Format, das sich nicht zusammenfügen lässt.");
        var de = CultureInfo.GetCultureInfo("de-DE");
        if (rawDng > 0)
        {
            notes.Add(new MergeNote("raw-dng:" + rawDng, string.Create(de, $"{rawDng:N0} Foto(s) als DNG mit eigener 16-bit-Entwicklung (gemeinsamer Weißabgleich und Belichtung der Serie).")));
        }

        if (rawCodec > 0)
        {
            notes.Add(new MergeNote("raw-codec:" + rawCodec, string.Create(de, $"{rawCodec:N0} RAW-Foto(s) über die Raw-Bilderweiterung von Windows — nur 8 bit, ohne eigene Entwicklung.")));
        }

        if (rawReplaced > 0)
        {
            var why = choice == MergeSourceChoice.Jpeg ? "Quelle JPEG gewählt" : "nicht alle Fotos haben ein unterstütztes DNG";
            notes.Add(new MergeNote("raw-replaced:" + rawReplaced, string.Create(de, $"{rawReplaced:N0} Foto(s): die JPEG-Fassung wird verwendet ({why}).")));
        }

        if (rawExcluded > 0)
        {
            var reason = codec == false ? "die Raw-Bilderweiterung fehlt (Microsoft Store)" : "das Format lässt sich nicht lesen";
            notes.Add(new MergeNote("raw-excluded:" + rawExcluded, string.Create(de, $"{rawExcluded:N0} RAW-Foto(s) werden nicht verwendet — {reason}.")));
        }

        if (onlineOnly > 0)
        {
            notes.Add(new MergeNote("online-only:" + onlineOnly, string.Create(de,
                $"{onlineOnly} von {sources.Count} Fotos liegen nur in OneDrive (≈ {Math.Max(1, onlineBytes / 1_000_000):N0} MB) — zum Zusammenfügen herunterladen?")));
        }

        var usable = sources.Count(s => s.IsUsable) + onlineOnly;
        if (usable > MergeLimits.MaxPanoramaSources)
        {
            notes.Add(new MergeNote("too-many", $"Panorama: höchstens {MergeLimits.MaxPanoramaSources} Fotos."));
        }

        var neighbors = Array.Empty<MergeSourceInfo>() as IReadOnlyList<MergeSourceInfo>;
        if (sources.Count(s => s.IsUsable) == 1 && rows.Count >= 1)
        {
            // der Zustand steht in sources (ein RAW ohne Leseweg ist dort „Raw“, auch wenn die Datei selbst lesbar wäre)
            var singleId = sources.First(s => s.IsUsable).FileId;
            var single = ordered.First(e => e.Row.Id == singleId).Row;
            neighbors = await NeighborsAsync(single, ct).ConfigureAwait(false);
        }

        var suits = !mixed && usable >= MergeLimits.MinSources && usable <= MergeLimits.MaxPanoramaSources;
        var reasonText = mixed ? "Fotos aus verschiedenen Bibliotheken"
            : usable < MergeLimits.MinSources ? (usable == 1 ? "nur 1 Foto angehakt" : "keine lesbaren Fotos")
            : usable > MergeLimits.MaxPanoramaSources ? $"höchstens {MergeLimits.MaxPanoramaSources} Fotos"
            : "überlappende Fotos einer Szene";
        var methods = Enum.GetValues<MergeMethod>().Select(m => m == MergeMethod.Panorama
            ? new MergeMethodInfo(m, MergeTexts.Method(m), true, suits, suits ? "passt · " + reasonText : "eher nicht · " + reasonText)
            : new MergeMethodInfo(m, MergeTexts.Method(m), false, false, "kommt später")).ToList();
        var summary = new MergeSourceSummary(choice, resolved, candidates.Count, withRaw, withDng, withJpeg, SourceReason(choice, resolved, candidates.Count, withRaw, withDng, withJpeg, dngNotLocal));
        return new MergeAnalysis(sources, neighbors, mixed ? null : libraries.FirstOrDefault(), mixed, methods, MergeMethod.Panorama, PanoramaProjection.Auto, notes, onlineOnly, onlineBytes, summary);
    }

    /// <summary>Satz zur Quelle für die Oberfläche (Code „source:…“).</summary>
    internal static MergeNote SourceReason(MergeSourceChoice choice, MergeSourceChoice resolved, int photos, int withRaw, int withDng, int withJpeg, int dngNotLocal = 0)
    {
        var de = CultureInfo.GetCultureInfo("de-DE");
        if (withRaw == 0)
        {
            return new MergeNote("source:jpeg-only", "Nur JPEG bzw. andere Bildformate — keine RAW-Fassung.");
        }

        if (withJpeg == 0)
        {
            return withDng == photos
                ? new MergeNote("source:raw-only", string.Create(de, $"Nur RAW: alle {photos:N0} Fotos als DNG mit eigener 16-bit-Entwicklung."))
                : new MergeNote("source:raw-only-mixed", string.Create(de, $"Nur RAW: {withDng:N0} von {photos:N0} als DNG (16 bit), die übrigen über die Raw-Bilderweiterung (8 bit)."));
        }

        return (choice, resolved) switch
        {
            (MergeSourceChoice.Auto, MergeSourceChoice.Raw) => new MergeNote("source:auto-raw", string.Create(de, $"Automatisch: RAW — alle {photos:N0} Fotos haben ein unterstütztes DNG (16 bit).")),
            (MergeSourceChoice.Auto, _) when dngNotLocal > 0 && withDng == photos => new MergeNote("source:auto-jpeg-online", string.Create(de,
                $"Automatisch: JPEG — {dngNotLocal:N0} DNG liegen nur in OneDrive bzw. sind nicht erreichbar; die JPEG daneben brauchen keinen Download. „RAW“ wählen, um die DNG zu laden.")),
            (MergeSourceChoice.Auto, _) => new MergeNote("source:auto-jpeg", string.Create(de, $"Automatisch: JPEG — nur {withDng:N0} von {photos:N0} Fotos haben ein unterstütztes DNG; gemischt würden Farbe und Genauigkeit springen.")),
            (MergeSourceChoice.Raw, _) => new MergeNote("source:raw", string.Create(de, $"RAW gewählt: {withRaw:N0} von {photos:N0} Fotos als RAW, die übrigen als JPEG.")),
            _ => new MergeNote("source:jpeg", "JPEG gewählt: die JPEG-Fassungen werden verwendet."),
        };
    }

    /// <summary>
    /// Wie ein RAW gelesen würde: DNG-Kopf (nur, wenn die Datei lokal liegt — Platzhalter werden nie geöffnet) → eigene Entwicklung oder
    /// Raw-Bilderweiterung; andere Rohformate → Raw-Bilderweiterung. <paramref name="codec"/> false = Erweiterung fehlt (bekannt).
    /// </summary>
    internal static RawProbe ProbeRaw(SourceRow raw, bool? codec)
    {
        var isDng = RawFormats.IsDng(raw.Extension);
        if (isDng && StateOf(raw) == MergeSourceState.Usable)
        {
            var header = DngHeader.Read(raw.FullPath);
            if (header.IsSupported)
            {
                return new RawProbe(MergeSourceDecode.Dng16, null, true);
            }

            return new RawProbe(MergeSourceDecode.RawCodec8, header.Unsupported, codec != false);
        }

        if (isDng)
        {
            // nur in OneDrive bzw. offline: Kopf nicht lesbar ohne Download — DNG gilt bis dahin als selbst entwickelbar; fehlt die Datei,
            // ist es nicht lesbar (S1)
            return StateOf(raw) == MergeSourceState.Missing
                ? new RawProbe(MergeSourceDecode.Dng16, "missing", false)
                : new RawProbe(MergeSourceDecode.Dng16, null, true);
        }

        return new RawProbe(MergeSourceDecode.RawCodec8, "raw-format", codec != false);
    }

    internal static bool IsRaw(string extension) => MergeLimits.RawExtensions.Contains(extension);

    internal static bool IsJpeg(string extension) => extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);

    /// <summary>Begleitfassung eines RAW (gleicher Ordner, gleicher Namensstamm): JPEG, HEIC/HEIF, TIFF, PNG — jedes lesbare Nicht-RAW (S6).</summary>
    internal static bool IsCompanion(string extension) => !IsRaw(extension) && MergeLimits.ReadableExtensions.Contains(extension);

    /// <summary>Foto zählt für die Wahl der Quelle: eine seiner Fassungen ist lesbar oder nur in OneDrive (kein Video, Archiv, fehlend …).</summary>
    private static bool IsCandidate(Photo photo)
        => new[] { photo.Raw, photo.Jpeg }.Any(r => r is not null && StateOf(r) is MergeSourceState.Usable or MergeSourceState.OnlineOnly);

    internal static MergeSourceState StateOf(SourceRow row)
    {
        if (row.MediaType == MediaType.Video)
        {
            return MergeSourceState.Video;
        }

        if (row.MediaType == MediaType.Archive)
        {
            return MergeSourceState.Archive;
        }

        if (!IsRaw(row.Extension) && !MergeLimits.ReadableExtensions.Contains(row.Extension))
        {
            return MergeSourceState.Unsupported;
        }

        var attributes = CloudFiles.TryGetAttributes(row.FullPath);
        if (attributes is null)
        {
            // fehlt — oder Laufwerk nicht erreichbar (nie als „fehlt“ werten, PLAN Kap. 12)
            var root = Path.GetPathRoot(row.FolderPath);
            return !string.IsNullOrEmpty(root) && !Directory.Exists(root) ? MergeSourceState.Offline : MergeSourceState.Missing;
        }

        return CloudFiles.IsOnlineOnly(attributes.Value) ? MergeSourceState.OnlineOnly : MergeSourceState.Usable;
    }

    internal async Task<List<SourceRow>> LoadRowsAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var list = new List<SourceRow>(ids.Count);
        if (ids.Count == 0)
        {
            return list;
        }

        await using var ctx = _factory.Create();
        foreach (var chunk in ids.Chunk(400))
        {
            var rows = await ctx.Files.AsNoTracking()
                .Where(f => chunk.Contains(f.Id))
                .Join(ctx.Folders, f => f.FolderId, d => d.Id, (f, d) => new { f.Id, f.LibraryId, f.FolderId, d.Path, f.Name, f.Extension, f.MediaType, f.Missing, f.Size, f.Width, f.Height, f.CapturedAt, f.ModifiedAtUtc, f.CameraModel })
                .ToListAsync(ct).ConfigureAwait(false);
            list.AddRange(rows.Select(r => new SourceRow(r.Id, r.LibraryId, r.FolderId, r.Path, r.Name, r.Extension, r.MediaType, r.Missing, r.Size, r.Width, r.Height, r.CapturedAt, r.ModifiedAtUtc, r.CameraModel)));
        }

        return list;
    }

    /// <summary>Namensendungen der RAW-Geschwister eines JPEG (Groß- und Kleinschreibung, alle Rohformate).</summary>
    private static readonly string[] RawSiblingNames = MergeLimits.RawExtensions.SelectMany(e => new[] { e, e.ToUpperInvariant() }).Distinct().ToArray();

    /// <summary>Geschwister gleichen Namensstamms mit einer der Endungen im selben Ordner (nicht fehlend, Bild), je Ausgangsdatei.</summary>
    private async Task<Dictionary<int, SourceRow>> SiblingsAsync(List<SourceRow> of, string[] extensions, CancellationToken ct)
    {
        var result = new Dictionary<int, SourceRow>();
        if (of.Count == 0)
        {
            return result;
        }

        await using var ctx = _factory.Create();
        foreach (var row in of)
        {
            var stem = Path.GetFileNameWithoutExtension(row.Name);
            var names = extensions.Select(e => stem + e).ToList();
            var found = await ctx.Files.AsNoTracking()
                .Where(f => f.FolderId == row.FolderId && f.Id != row.Id && names.Contains(f.Name) && f.MediaType == MediaType.Image && !f.Missing)
                .OrderBy(f => f.Id)
                .Select(f => new SourceRow(f.Id, f.LibraryId, f.FolderId, row.FolderPath, f.Name, f.Extension, f.MediaType, f.Missing, f.Size, f.Width, f.Height, f.CapturedAt, f.ModifiedAtUtc, f.CameraModel))
                .ToListAsync(ct).ConfigureAwait(false);
            // Vorzug nach der Reihenfolge der Endungen (JPEG vor HEIC vor TIFF …)
            var sibling = found.OrderBy(f => Array.FindIndex(extensions, e => string.Equals(stem + e, f.Name, StringComparison.Ordinal))).FirstOrDefault();
            if (sibling is not null)
            {
                result[row.Id] = sibling;
            }
        }

        return result;
    }

    private async Task<IReadOnlyList<MergeSourceInfo>> NeighborsAsync(SourceRow single, CancellationToken ct)
    {
        await using var ctx = _factory.Create();
        var from = single.SortTime - NeighborWindow;
        var to = single.SortTime + NeighborWindow;
        var camera = single.CameraModel;
        var candidates = await ctx.Files.AsNoTracking()
            .Where(f => f.FolderId == single.FolderId && f.Id != single.Id && f.MediaType == MediaType.Image && !f.Missing && f.CameraModel == camera)
            .Select(f => new { f.Id, f.Name, f.Extension, f.Size, f.Width, f.Height, f.CapturedAt, f.ModifiedAtUtc, f.CameraModel, f.LibraryId, f.FolderId, f.MediaType, f.Missing })
            .ToListAsync(ct).ConfigureAwait(false);
        var rowsInWindow = candidates
            .Select(c => new SourceRow(c.Id, c.LibraryId, c.FolderId, single.FolderPath, c.Name, c.Extension, c.MediaType, c.Missing, c.Size, c.Width, c.Height, c.CapturedAt, c.ModifiedAtUtc, c.CameraModel))
            .Where(r => r.SortTime >= from && r.SortTime <= to)
            .ToList();
        // ein RAW nur, wenn es kein JPEG-Geschwister gibt (sonst stünde das Foto doppelt im Filmstreifen); DNG-Ordner der Drohne haben nur RAW
        var jpegStems = rowsInWindow.Where(r => !IsRaw(r.Extension)).Select(r => Path.GetFileNameWithoutExtension(r.Name).ToUpperInvariant())
            .Append(Path.GetFileNameWithoutExtension(single.Name).ToUpperInvariant()).ToHashSet();
        return rowsInWindow
            .Where(r => !IsRaw(r.Extension) || !jpegStems.Contains(Path.GetFileNameWithoutExtension(r.Name).ToUpperInvariant()))
            .OrderBy(r => r.SortTime).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MergeLimits.MaxPanoramaSources)
            .Select((r, i) => new MergeSourceInfo(r.Id, i, r.Name, r.CapturedAt, r.CameraModel, r.Width, r.Height, r.Size, StateOf(r),
                Decode: IsRaw(r.Extension) ? (RawFormats.IsDng(r.Extension) ? MergeSourceDecode.Dng16 : MergeSourceDecode.RawCodec8) : MergeSourceDecode.Standard))
            .ToList();
    }

    // ------------------------------------------------------------------ Temp-Ordner

    /// <summary>Reste abgestürzter Sitzungen (älter als ein Tag) im Arbeitsordner wegräumen — einmal je Katalog-Sitzung.</summary>
    private void CleanStaleTempOnce()
    {
        if (Interlocked.Exchange(ref _tempCleaned, 1) != 0)
        {
            return;
        }

        try
        {
            if (!Directory.Exists(_host.WorkRoot))
            {
                return;
            }

            foreach (var dir in Directory.EnumerateDirectories(_host.WorkRoot))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow.AddDays(-1))
                    {
                        Directory.Delete(dir, recursive: true);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // ein gesperrter Ordner hält die übrigen nicht auf (bis 0.5.58 endete die Runde beim ersten; S9)
                    _logger.LogDebug(ex, "Zusammenfügen: alter Zwischenstand nicht entfernt");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Zusammenfügen: alte Zwischenstände nicht entfernt");
        }
    }
}
