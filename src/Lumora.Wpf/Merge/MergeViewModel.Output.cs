using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;

namespace Lumora.Merge;

/// <summary>
/// Fenster „Zusammenfügen“, Stufe 3 Teil B (ADR-0078 Nachtrag 0.5.57, Mockup 28 Ansicht 5): Quelle Automatisch / JPEG / RAW mit dem
/// erklärenden Satz und den Hinweisen der Analyse (ein Wechsel liest andere Dateien — neue Analyse, neue Vorschau-Sitzung), Ausgabe JPEG /
/// TIFF 16 bit, Größe Voll / 16K / 8K aus <see cref="IMergePreviewSession.Estimate(MergeOutputFormat?, MergeSize?)"/> (nicht Machbares
/// ausgegraut mit Grund und Zahl), Lücken mit LaMa füllen (nur mit geladenem Modell). Die zuletzt gewählten Werte merkt
/// <see cref="IMergeService.RememberChoicesAsync"/> — nur diese Schlüssel.
/// </summary>
public sealed partial class MergeViewModel
{
    private MergeSourceChoice _source = MergeSourceChoice.Auto;
    private MergeSourceChoice _appliedSource = MergeSourceChoice.Auto;
    private MergeSize _wantedSize = MergeSize.Full;
    private bool _inpaintReady;
    private int _analysisVersion;

    /// <summary>Ein Wechsel der Quelle läuft (neue Analyse): Optionen rechnen bis dahin nicht auf der alten Sitzung (W11).</summary>
    private int _changingSource;

    /// <summary>Ergebnis eines Wechsels der Quelle.</summary>
    internal enum SourceChange
    {
        /// <summary>Neue Analyse angewandt (neue Vorschau-Sitzung).</summary>
        Applied,

        /// <summary>Eine jüngere Wahl ist unterwegs — sie entscheidet.</summary>
        Superseded,

        /// <summary>Nicht gewechselt (Fehler, abgebrochene Rückfrage, gesperrt).</summary>
        Failed,
    }

    /// <summary>Hinweise zur Quelle (rechts unter „Quelle“): Leseweg, Raw-Bilderweiterung, nicht lesbare DNG mit Grund.</summary>
    public ObservableCollection<string> SourceHints { get; } = [];

    // ------------------------------------------------------------------ Quelle

    /// <summary>Gewählte Quelle (Automatisch / JPEG / RAW).</summary>
    public MergeSourceChoice SourceChoice => _source;

    public bool IsSourceAuto
    {
        get => _source == MergeSourceChoice.Auto;
        set => ChooseSourceFromUi(value, MergeSourceChoice.Auto);
    }

    public bool IsSourceJpeg
    {
        get => _source == MergeSourceChoice.Jpeg;
        set => ChooseSourceFromUi(value, MergeSourceChoice.Jpeg);
    }

    public bool IsSourceRaw
    {
        get => _source == MergeSourceChoice.Raw;
        set => ChooseSourceFromUi(value, MergeSourceChoice.Raw);
    }

    /// <summary>Die Wahl JPEG/RAW ändert etwas (mindestens ein Foto hat beide Fassungen) — sonst sind die Knöpfe ausgegraut.</summary>
    [ObservableProperty] private bool _sourceChoiceMatters;

    /// <summary>Der erklärende Satz der Analyse („Automatisch: RAW — alle 26 Fotos haben ein unterstütztes DNG (16 bit).“).</summary>
    [ObservableProperty] private string _sourceSentence = string.Empty;

    [ObservableProperty] private bool _hasSourceInfo;

    /// <summary>Tatsächlich gerechnet wird aus RAW (für Fertig-Ansicht und Schätzung).</summary>
    [ObservableProperty] private bool _resolvedRaw;

    private void ChooseSourceFromUi(bool value, MergeSourceChoice choice)
    {
        if (!value || _source == choice)
        {
            return;
        }

        _source = choice;
        NotifySource();
        if (_suppress || !_loaded)
        {
            return;
        }

        _ = ApplySourceChoiceAsync(choice);
    }

    /// <summary>
    /// Wechsel ausführen; gemerkt wird die Wahl erst, wenn die neue Analyse gelang und angewandt ist. Überholt eine jüngere Wahl diese,
    /// entscheidet die jüngere (W7: bis 0.5.58 merkte sich auch die überholte); scheitert der Wechsel, springt der Knopf auf die zuletzt
    /// angewandte Quelle zurück (nicht auf die vorige Wahl, die selbst nie angewandt sein muss).
    /// </summary>
    private async Task ApplySourceChoiceAsync(MergeSourceChoice choice)
    {
        switch (await ChangeSourceCoreAsync().ConfigureAwait(true))
        {
            case SourceChange.Applied when _source == choice:
                await RememberQuietlyAsync(() => _service.RememberChoicesAsync(choice, null, null, CancellationToken.None)).ConfigureAwait(true);
                break;
            case SourceChange.Failed when _source == choice:
                _source = _appliedSource;
                NotifySource();
                RequestUpdate(); // währenddessen geänderte Optionen nachziehen (W11)
                break;
        }
    }

    private void NotifySource()
    {
        OnPropertyChanged(nameof(IsSourceAuto));
        OnPropertyChanged(nameof(IsSourceJpeg));
        OnPropertyChanged(nameof(IsSourceRaw));
        OnPropertyChanged(nameof(SourceChoice));
    }

    /// <summary>
    /// Quelle gewechselt: andere Dateien (JPEG- statt RAW-Fassung) — neue Analyse mit der Wahl, Filmstreifen neu (Haken bleiben je Foto),
    /// neue Vorschau-Sitzung (richtet neu aus).
    /// </summary>
    internal async Task<bool> ChangeSourceAsync() => await ChangeSourceCoreAsync().ConfigureAwait(true) != SourceChange.Failed;

    private async Task<SourceChange> ChangeSourceCoreAsync()
    {
        if (IsLocked || Phase != MergePhase.Setup || Volatile.Read(ref _disposed) != 0)
        {
            return SourceChange.Failed;
        }

        _changingSource++;
        RefreshRecompute();
        SourceChange result;
        try
        {
            result = await ChangeSourceStepsAsync().ConfigureAwait(true);
        }
        finally
        {
            _changingSource--;
            RefreshRecompute();
        }

        if (result == SourceChange.Applied && !IsLocked)
        {
            await RestartPreviewAsync().ConfigureAwait(true); // neue Sitzung mit allen inzwischen geänderten Optionen
        }

        return result;
    }

    private async Task<SourceChange> ChangeSourceStepsAsync()
    {
        var version = ++_analysisVersion;
        // je Foto merken, was angehakt war — über alle Fassungen (JPEG-/RAW-Geschwister)
        var checkedPhotos = Sources.Where(s => s.IsChecked).SelectMany(s => s.PhotoFileIds).ToHashSet();
        var known = Sources.SelectMany(s => s.PhotoFileIds).ToHashSet();
        MergeAnalysis analysis;
        try
        {
            analysis = await _service.AnalyzeAsync(_start.FileIds, _source, _life.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return SourceChange.Failed;
        }
        catch (Exception ex) when (ex is MergeException or System.IO.IOException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Zusammenfügen: Analyse mit anderer Quelle fehlgeschlagen");
            RemoveNotes(MergeNoteKind.Error);
            Notes.Add(new MergeNoteItem("Quelle nicht gewechselt: " + ex.Message, MergeNoteKind.Error));
            return version == _analysisVersion ? SourceChange.Failed : SourceChange.Superseded;
        }

        if (version != _analysisVersion || Volatile.Read(ref _disposed) != 0)
        {
            return SourceChange.Superseded; // eine jüngere Wahl ist unterwegs — sie entscheidet
        }

        // Die andere Fassung liegt (teils) nur in OneDrive: neu fragen — eine frühere Zustimmung galt anderen Dateien (W4, Regel des Projekts:
        // Platzhalter nie ohne Bestätigung laden). Gefragt wird vor dem Anwenden: „Abbrechen“ lässt Quelle, Filmstreifen und Vorschau, wie sie
        // waren, und schließt das Fenster nicht (W2: bis 0.5.58 schloss es, und die neue Quelle war gemerkt)
        var download = false;
        if (analysis.OnlineOnlyCount > 0)
        {
            var answer = await AskOnlineOnlyChoiceAsync(analysis).ConfigureAwait(true);
            if (answer is null)
            {
                return SourceChange.Failed;
            }

            if (version != _analysisVersion || Volatile.Read(ref _disposed) != 0)
            {
                return SourceChange.Superseded;
            }

            download = answer.Value;
        }

        _allowOnlineOnly = false;
        _analysis = analysis;
        FillSources(analysis, item => item.PhotoFileIds.Any(checkedPhotos.Contains) || (!item.PhotoFileIds.Any(known.Contains) && item.IsChecked));
        UpdateMethods(analysis);
        ShowAnalysisNotes(analysis);
        UpdateTarget();
        _appliedSource = _source;
        if (analysis.MixedLibraries)
        {
            Lock(MergeTexts.BlockedMixedLibraries);
            return SourceChange.Applied;
        }

        if (_thumbnails is not null)
        {
            _ = LoadThumbnailsAsync();
        }

        if (analysis.OnlineOnlyCount > 0)
        {
            ApplyOnlineOnlyChoice(analysis, download);
        }

        return SourceChange.Applied;
    }

    /// <summary>Satz und Hinweise zur Quelle aus der Analyse; nach der Vorschau zusätzlich, wie die Quellen wirklich gelesen wurden.</summary>
    private void UpdateSourceInfo(MergeAnalysis analysis)
    {
        var summary = analysis.Source;
        SourceChoiceMatters = summary is { ChoiceMatters: true };
        SourceSentence = summary?.Reason.Text ?? string.Empty;
        HasSourceInfo = summary is not null;
        ResolvedRaw = summary is { Resolved: MergeSourceChoice.Raw, WithRaw: > 0 } || analysis.Sources.Any(s => s.IsUsable && s.IsRaw);
        SourceHints.Clear();
        foreach (var note in analysis.Notes.Where(n => IsSourceNote(n.Code)))
        {
            SourceHints.Add(note.Text);
        }

        // DNG, die nicht selbst entwickelt werden (Raw-Bilderweiterung) bzw. gar nicht lesbar sind — mit Grund
        foreach (var group in analysis.Sources.Where(s => s.IsUsable && s.Decode == MergeSourceDecode.RawCodec8 && s.RawReason is not null).GroupBy(s => s.RawReason))
        {
            SourceHints.Add(string.Create(De, $"{group.Count():N0} RAW über die Raw-Bilderweiterung (8 bit): {MergeTexts.RawReason(group.Key)}."));
        }

        foreach (var group in analysis.Sources.Where(s => s.State == MergeSourceState.Raw).GroupBy(s => s.RawReason))
        {
            SourceHints.Add(string.Create(De, $"{group.Count():N0} RAW nicht lesbar: {MergeTexts.RawReason(group.Key)} — die Raw-Bilderweiterung fehlt (Microsoft Store)."));
        }
    }

    /// <summary>Nach der ersten Vorschau: Leseweg je Quelle (eigene Entwicklung, Raw-Bilderweiterung, JPEG) und Rückfallgründe.</summary>
    private void UpdateSourceReports()
    {
        if (_session is null)
        {
            return;
        }

        IReadOnlyList<MergeSourceReport> reports;
        try
        {
            reports = _session.SourceReports;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return;
        }

        if (reports.Count == 0)
        {
            return;
        }

        var read = string.Join(" · ", reports.GroupBy(r => r.Decode).OrderBy(g => g.Key).Select(g => string.Create(De, $"{g.Count():N0} × {MergeTexts.Decode(g.Key)}")));
        var line = "Gelesen: " + read;
        foreach (var hint in SourceHints.Where(h => h.StartsWith("Gelesen: ", StringComparison.Ordinal)).ToList())
        {
            SourceHints.Remove(hint);
        }

        SourceHints.Insert(0, line);
        foreach (var group in reports.Where(r => r.Fallback is not null).GroupBy(r => r.Fallback))
        {
            var text = string.Create(De, $"{group.Count():N0} RAW ohne eigene Entwicklung: {MergeTexts.RawReason(group.Key)}.");
            if (!SourceHints.Contains(text))
            {
                SourceHints.Add(text);
            }
        }

        ResolvedRaw = reports.Any(r => r.Decode != MergeSourceDecode.Standard);
    }

    private static bool IsSourceNote(string code)
        => code.StartsWith("raw-dng:", StringComparison.Ordinal) || code.StartsWith("raw-codec:", StringComparison.Ordinal)
           || code.StartsWith("raw-replaced:", StringComparison.Ordinal) || code.StartsWith("raw-excluded:", StringComparison.Ordinal);

    // ------------------------------------------------------------------ Format

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFormatJpeg), nameof(IsFormatTiff), nameof(FormatText))]
    private MergeOutputFormat _format = MergeOutputFormat.Jpeg;

    public bool IsFormatJpeg
    {
        get => Format == MergeOutputFormat.Jpeg;
        set
        {
            if (value)
            {
                Format = MergeOutputFormat.Jpeg;
            }
        }
    }

    public bool IsFormatTiff
    {
        get => Format == MergeOutputFormat.Tiff16;
        set
        {
            if (value)
            {
                Format = MergeOutputFormat.Tiff16;
            }
        }
    }

    public string FormatText => MergeTexts.Format(Format);

    public string JpegHint => MergeTexts.FormatHint(MergeOutputFormat.Jpeg);

    public string TiffHint => MergeTexts.FormatHint(MergeOutputFormat.Tiff16);

    partial void OnFormatChanged(MergeOutputFormat value)
    {
        UpdateTarget();
        UpdateEstimate();
        if (!_suppress && _loaded)
        {
            _ = RememberQuietlyAsync(() => _service.RememberChoicesAsync(null, value, null, CancellationToken.None));
        }
    }

    // ------------------------------------------------------------------ Größe

    /// <summary>Gewählte Größe (Voll / 16K / 8K).</summary>
    public MergeSize SelectedSize => Sizes.FirstOrDefault(s => s.IsSelected)?.Size ?? _wantedSize;

    /// <summary>Größe vom Benutzer gewählt (Knopf in der Liste).</summary>
    private void OnSizeChosen(MergeSizeItem item)
    {
        if (_suppress)
        {
            return;
        }

        _wantedSize = item.Size;
        _suppress = true;
        try
        {
            foreach (var other in Sizes.Where(s => !ReferenceEquals(s, item)))
            {
                other.IsSelected = false;
            }
        }
        finally
        {
            _suppress = false;
        }

        UpdateEstimateText();
        if (_loaded)
        {
            var size = item.Size;
            _ = RememberQuietlyAsync(() => _service.RememberChoicesAsync(null, null, size, CancellationToken.None));
        }
    }

    /// <summary>
    /// Größen aus der Schätzung: Voll, 16K, 8K mit Maßen und Megapixeln; nicht machbar (Speicher, JPEG-/TIFF-Kante, 4 GB) bzw. gleich der
    /// vollen Auflösung ausgegraut mit Grund und Zahl. Gewählt bleibt der Wunsch, solange er geht — sonst die größte machbare kleinere Stufe.
    /// </summary>
    private void ApplySizes(MergeEstimate e)
    {
        var sizes = e.Sizes is { Count: > 0 } list ? list : null;
        if (sizes is null)
        {
            ApplyLegacySizes(e);
            return;
        }

        if (_legacySizes)
        {
            Sizes.Clear(); // Zeilen der älteren Sitzung („Größte passende“) ersetzen (W3: sonst blieb eine Zeile ohne Rückruf stehen)
            _legacySizes = false;
        }

        var order = new[] { MergeSize.Full, MergeSize.K16, MergeSize.K8 };
        // „Voll“ bleibt immer wählbar (W6, wie Stufe 1): geht die volle Auflösung nicht, nimmt der Hilfsprozess die größte passende Stufe —
        // die Zeile sagt, auf wie viel Prozent; 16K/8K sind nur wählbar, wenn sie gehen
        bool Usable(MergeSizeEstimate s) => s.Size == MergeSize.Full || (s.Feasible && !s.SameAsFull);
        var wanted = sizes.FirstOrDefault(s => s.Size == _wantedSize);
        if (wanted is { SameAsFull: true } && sizes.FirstOrDefault(s => s.Size == MergeSize.Full) is { Feasible: true } full)
        {
            wanted = full; // 16K/8K über einem kleineren Panorama ist die volle Auflösung — nie still auf eine kleinere Stufe ausweichen
        }

        var pick = wanted is not null && Usable(wanted) ? wanted
            : sizes.Where(s => Array.IndexOf(order, s.Size) >= Array.IndexOf(order, wanted?.Size ?? _wantedSize) && Usable(s)).OrderBy(s => Array.IndexOf(order, s.Size)).FirstOrDefault()
              ?? sizes.Where(Usable).OrderBy(s => Array.IndexOf(order, s.Size)).FirstOrDefault()
              ?? wanted ?? sizes[0];
        _suppress = true;
        try
        {
            foreach (var size in order)
            {
                var s = sizes.FirstOrDefault(x => x.Size == size);
                if (s is null)
                {
                    continue;
                }

                var dims = string.Create(De, $"{s.Width:N0} × {s.Height:N0} · {MergeTexts.Megapixels(s.Width, s.Height)} · {MergeTexts.Bytes(s.DiskBytes)}");
                var detail = s.SameAsFull ? "wie die volle Auflösung — das Panorama ist kleiner"
                    : s.Feasible ? dims
                    : s.Size == MergeSize.Full ? string.Create(De, $"wird auf {Math.Round(s.Scale * 100):0} % verkleinert · {dims} — {s.Reason?.Text ?? "geht nicht"}")
                    : dims + " — " + (s.Reason?.Text ?? "geht nicht");
                var item = Sizes.FirstOrDefault(i => i.Size == size);
                if (item is null)
                {
                    item = new MergeSizeItem(size, MergeTexts.Size(size), detail, Usable(s), false, OnSizeChosen);
                    Sizes.Add(item);
                }
                else
                {
                    item.Detail = detail;
                    item.IsAvailable = Usable(s);
                }

                item.IsSelected = ReferenceEquals(s, pick);
            }

            foreach (var stale in Sizes.Where(i => sizes.All(s => s.Size != i.Size)).ToList())
            {
                Sizes.Remove(stale);
            }
        }
        finally
        {
            _suppress = false;
        }

        OnPropertyChanged(nameof(SelectedSize));
    }

    private bool _legacySizes;

    /// <summary>Schätzung ohne Größenliste (ältere Sitzung): volle Auflösung bzw. die größte passende Stufe wie in Stufe 1.</summary>
    private void ApplyLegacySizes(MergeEstimate e)
    {
        Sizes.Clear();
        _legacySizes = true;
        if (Preview is not { } p)
        {
            return;
        }

        var full = string.Create(De, $"{p.FullWidth:N0} × {p.FullHeight:N0} · {MergeTexts.Megapixels(p.FullWidth, p.FullHeight)}");
        if (e.Scale >= 0.999)
        {
            Sizes.Add(new MergeSizeItem(MergeSize.Full, MergeTexts.Size(MergeSize.Full), full, true, true, OnSizeChosen));
        }
        else
        {
            Sizes.Add(new MergeSizeItem(MergeSize.Full, MergeTexts.Size(MergeSize.Full), full + " — " + (e.Reduction?.Text ?? "geht nicht"), false, false));
            Sizes.Add(new MergeSizeItem(MergeSize.Full, string.Create(De, $"Größte passende · {Math.Round(e.Scale * 100):0} %"),
                string.Create(De, $"{e.Width:N0} × {e.Height:N0} · {MergeTexts.Megapixels(e.Width, e.Height)}"), true, true, OnSizeChosen));
        }
    }

    // ------------------------------------------------------------------ Lücken mit LaMa

    /// <summary>Das LaMa-Modell („Entfernen“ aus „Foto verbessern“) ist geladen.</summary>
    public bool InpaintReady => _inpaintReady;

    /// <summary>„Lücken mit LaMa füllen“ (Standard an, wenn das Modell geladen ist).</summary>
    [ObservableProperty] private bool _useInpaint = true;

    /// <summary>Füllen wirkt mit den gewählten Optionen („Lücken füllen“ bzw. 2 : 1-Kugel).</summary>
    public bool FillsGaps => Crop == MergeCrop.Fill || (IsSphere && SphereForm == MergeSphereForm.Full);

    public string InpaintHint => !_inpaintReady ? MergeTexts.InpaintModelMissing
        : FillsGaps ? "Lücken am Rand bzw. Zenit/Nadir füllt das KI-Modell aus „Foto verbessern“; nichts wird heruntergeladen."
        : "Wirkt bei „Lücken füllen“ und bei der Kugel als 2 : 1-Rundum-Bild.";

    public bool CanUseInpaint => _inpaintReady && OptionsEnabled;

    private async Task CheckInpaintAsync()
    {
        var before = _inpaintReady;
        try
        {
            _inpaintReady = await _service.IsInpaintModelReadyAsync(_life.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _inpaintReady = false;
            _logger.LogDebug(ex, "Zusammenfügen: LaMa-Modell nicht prüfbar");
        }

        if (before != _inpaintReady || !_inpaintReady)
        {
            UseInpaint = _inpaintReady; // eine Wahl des Benutzers bleibt, solange sich die Bereitschaft nicht ändert
        }

        NotifyInpaint();
    }

    private void NotifyInpaint()
    {
        OnPropertyChanged(nameof(InpaintReady));
        OnPropertyChanged(nameof(FillsGaps));
        OnPropertyChanged(nameof(InpaintHint));
        OnPropertyChanged(nameof(CanUseInpaint));
    }

    /// <summary>Optionen beim Speichern: Fuß-Haken, Album, Format, Größe, LaMa.</summary>
    private MergeSaveOptions SaveOptionsNow()
        => new(CurrentOptions, CopyTags, CopyRating, HasAlbum && AlsoAlbum ? _start.AlbumId : null, Format, SelectedSize, UseInpaint && _inpaintReady);

    /// <summary>Quelle für die Fertig-Ansicht: „RAW · 26 × DNG · eigene 16-bit-Entwicklung“ bzw. „JPEG“.</summary>
    private string DoneSourceText(MergeSaveResult result)
    {
        IReadOnlyList<MergeSourceReport> reports = [];
        try
        {
            reports = _session?.SourceReports ?? [];
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }

        var raw = reports.Where(r => r.Decode != MergeSourceDecode.Standard).ToList();
        if (raw.Count == 0)
        {
            return result.Bits == 16 ? "RAW (DNG, eigene 16-bit-Entwicklung)" : "JPEG";
        }

        return "RAW · " + string.Join(" · ", raw.GroupBy(r => r.Decode).Select(g => string.Create(De, $"{g.Count():N0} × {MergeTexts.Decode(g.Key)}")))
               + (raw.Count < reports.Count ? string.Create(De, $" · {reports.Count - raw.Count:N0} × JPEG") : string.Empty);
    }

    /// <summary>Format und Bit für die Fertig-Ansicht: „TIFF · 16 bit“, „JPEG · 8 bit (gerechnet mit 16 bit)“.</summary>
    private static string DoneFormatText(MergeSaveResult result)
        => MergeTexts.FormatWithBits(result.Format)
           + (result.Format == MergeOutputFormat.Jpeg && result.Bits == 16 ? " (gerechnet mit 16 bit)" : string.Empty)
           + (result.Format == MergeOutputFormat.Tiff16 && result.Bits == 8 ? " (gerechnet mit 8 bit)" : string.Empty);

    private static string FileExtension(MergeOutputFormat format) => format == MergeOutputFormat.Tiff16 ? ".tif" : ".jpg";
}
