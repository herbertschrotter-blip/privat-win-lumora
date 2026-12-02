using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Series;

namespace Lumora.SeriesUi;

/// <summary>Eine Aufnahmeart zur Wahl je Gruppe („Kugel 360° (Vorschlag)“).</summary>
public sealed record SeriesProjectionChoice(PanoramaProjection Projection, string Label);

/// <summary>Eine Gruppe im Stapel-Dialog: Verfahren und Aufnahmeart aus dem Vorschlag, umstellbar.</summary>
public sealed partial class SeriesBatchGroupRow : ObservableObject
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    /// <param name="hugin">Der Stapel rechnet mit Hugin: „Nur verschieben“ gibt es dann nicht (W14 — bis 0.5.58 wählbar, gerechnet wurde still
    /// „Automatisch“); ein solcher Vorschlag wird „Automatisch“ mit Grund.</param>
    public SeriesBatchGroupRow(SeriesBatchGroup group, bool hugin = false)
    {
        Group = group;
        if (group.Method == MergeMethod.Panorama)
        {
            // ohne sicheren Vorschlag steht „Automatisch“ zur Wahl und ist gewählt — nie still eine Aufnahmeart erzwingen
            var suggested = group.Projection ?? PanoramaProjection.Auto;
            var shiftWithHugin = hugin && suggested == PanoramaProjection.ShiftOnly;
            if (shiftWithHugin)
            {
                suggested = PanoramaProjection.Auto;
            }

            Choices = new[] { PanoramaProjection.Auto, PanoramaProjection.Spherical360, PanoramaProjection.Cylindrical, PanoramaProjection.Perspective, PanoramaProjection.Vertical, PanoramaProjection.ShiftOnly }
                .Where(p => p != PanoramaProjection.Auto || suggested == PanoramaProjection.Auto)
                .Where(p => !hugin || p != PanoramaProjection.ShiftOnly)
                .Select(p => new SeriesProjectionChoice(p, MergeTexts.Projection(p)
                    + (p == suggested ? (shiftWithHugin ? " (Vorschlag „Nur verschieben“ — mit Hugin nicht möglich)" : " (Vorschlag)") : string.Empty)))
                .ToList();
            _selected = Choices.First(c => c.Projection == suggested);
            _initial = _selected;
        }
        else
        {
            Choices = [];
        }
    }

    public SeriesBatchGroup Group { get; }

    public string CountText => string.Create(De, $"{Group.Count:N0} {(Group.Count == 1 ? "Serie" : "Serien")}");

    public string MethodText => MergeTexts.Method(Group.Method);

    public IReadOnlyList<SeriesProjectionChoice> Choices { get; }

    public bool HasChoices => Choices.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    private SeriesProjectionChoice? _selected;

    private readonly SeriesProjectionChoice? _initial;

    /// <summary>Umgestellt gegenüber dem Vorschlag (der anfänglichen Wahl)?</summary>
    public bool IsChanged => Selected is { } s && !ReferenceEquals(s, _initial);
}

/// <summary>
/// Dialog „48 Panoramen zusammenfügen“ (ADR-0078 Punkt 12, Mockup 28 Ansicht 12, Abnahme Nr. 16; Teil B 0.5.53): Anzahl, Verfahren
/// und Aufnahmeart je Gruppe (aus dem Vorschlag, umstellbar), Zeit- und Fotozahl-Schätzung, Hinweis „ohne Einzelvorschau“, Fotos nur
/// in OneDrive (herunterladen ja/nein — nie ohne Haken), „Nebenbei“ (Standard ab n Serien) oder „Mit Vorrang“. Stufe 3 Teil B: ob die Serien aus
/// RAW gerechnet werden (Quelle aus den Einstellungen, gleiche Analyse wie im Fenster), Format JPEG / TIFF 16 bit und Größe Voll / 16K / 8K
/// (Vorauswahl aus den Einstellungen). Liefert den Auftrag; den Lauf startet der Aufrufer (ein Vorgang in der Aktivitäts-Anzeige).
/// </summary>
public sealed partial class SeriesBatchDialogViewModel : ObservableObject
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    private readonly ISeriesBatchMerge _batch;
    private readonly IReadOnlyList<int> _seriesIds;
    private readonly ILogger _logger;
    private SeriesBatchPlan? _plan;

    public SeriesBatchDialogViewModel(ISeriesBatchMerge batch, IReadOnlyList<int> seriesIds, ILogger? logger = null)
    {
        _batch = batch;
        _seriesIds = seriesIds;
        _logger = logger ?? NullLogger.Instance;
    }

    public event EventHandler? CloseRequested;

    public ObservableCollection<SeriesBatchGroupRow> Groups { get; } = new();

    [ObservableProperty] private bool _isLoaded;

    [ObservableProperty] private string _title = "Serien zusammenfügen";

    [ObservableProperty] private string _estimateText = "wird geschätzt…";

    [ObservableProperty] private string? _notBuiltText;

    [ObservableProperty] private string? _onlineOnlyText;

    [ObservableProperty] private bool _hasOnlineOnly;

    /// <summary>Fotos nur in OneDrive herunterladen (sonst werden diese Fotos ausgelassen).</summary>
    [ObservableProperty] private bool _allowOnlineOnlyDownload;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WithPriority))]
    private bool _background = true;

    public bool WithPriority
    {
        get => !Background;
        set => Background = !value;
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private int _mergeable;

    [ObservableProperty] private string _confirmText = "Zusammenfügen";

    [ObservableProperty] private string? _problem;

    // ---- Stufe 3 Teil B: Quelle, Format, Größe -----------------------------------------------------------------------

    /// <summary>„Aus RAW: 38 von 38 Serien als DNG (eigene 16-bit-Entwicklung) · Quelle „Automatisch“ (Einstellungen)“.</summary>
    [ObservableProperty] private string _sourceText = string.Empty;

    /// <summary>Werkzeug des Stapels aus der Vorauswahl (Stufe 3 Teil C): „Werkzeug: Hugin 2026.0.0“ bzw. eigene Kette, ggf. mit Grund.</summary>
    [ObservableProperty] private string _toolText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFormatJpeg), nameof(IsFormatTiff))]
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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSizeFull), nameof(IsSizeK16), nameof(IsSizeK8))]
    private MergeSize _size = MergeSize.Full;

    public bool IsSizeFull
    {
        get => Size == MergeSize.Full;
        set
        {
            if (value)
            {
                Size = MergeSize.Full;
            }
        }
    }

    public bool IsSizeK16
    {
        get => Size == MergeSize.K16;
        set
        {
            if (value)
            {
                Size = MergeSize.K16;
            }
        }
    }

    public bool IsSizeK8
    {
        get => Size == MergeSize.K8;
        set
        {
            if (value)
            {
                Size = MergeSize.K8;
            }
        }
    }

    private MergeOutputFormat _plannedFormat;
    private MergeSize _plannedSize;

    /// <summary>Satz zur Quelle des Stapels.</summary>
    internal static string DescribeSource(SeriesBatchPlan plan, int mergeable)
    {
        var choice = string.Create(De, $"Quelle „{MergeTexts.SourceChoice(plan.Source)}“ aus den Einstellungen");
        if (mergeable == 0)
        {
            return choice;
        }

        if (plan.FromRaw == 0)
        {
            return string.Create(De, $"Aus JPEG: {mergeable:N0} {(mergeable == 1 ? "Serie" : "Serien")} · {choice}");
        }

        var dng = plan.FromDng16 == plan.FromRaw
            ? string.Create(De, $"{(plan.FromRaw == 1 ? "als DNG" : "alle als DNG")} mit eigener 16-bit-Entwicklung")
            : string.Create(De, $"davon {plan.FromDng16:N0} ganz als DNG (16 bit), die übrigen teils über die Raw-Bilderweiterung (8 bit)");
        var jpeg = mergeable - plan.FromRaw;
        return string.Create(De, $"Aus RAW: {plan.FromRaw:N0} von {mergeable:N0} {(mergeable == 1 ? "Serie" : "Serien")} {dng}")
               + (jpeg > 0 ? string.Create(De, $" · {jpeg:N0} aus JPEG") : string.Empty) + " · " + choice;
    }

    /// <summary>Ergebnis (null = abgebrochen).</summary>
    public SeriesBatchRequest? Result { get; private set; }

    public async Task LoadAsync()
    {
        try
        {
            _plan = await _batch.PlanAsync(_seriesIds).ConfigureAwait(true);
            Apply(_plan);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Stapel: Plan nicht erstellt");
            Problem = $"Nicht geplant: {ex.Message}";
        }
        finally
        {
            IsLoaded = true;
        }
    }

    internal void Apply(SeriesBatchPlan plan)
    {
        _plan = plan;
        Groups.Clear();
        foreach (var group in plan.Groups)
        {
            var row = new SeriesBatchGroupRow(group, plan.Tool == MergeTool.Hugin);
            row.PropertyChanged += (_, _) => UpdateEstimate();
            Groups.Add(row);
        }

        Mergeable = plan.Groups.Sum(g => g.Count);
        var noun = Groups.All(g => g.Group.Method == MergeMethod.Panorama) ? (Mergeable == 1 ? "Panorama" : "Panoramen") : (Mergeable == 1 ? "Serie" : "Serien");
        Title = string.Create(De, $"{Mergeable:N0} {noun} zusammenfügen");
        ConfirmText = Title;
        NotBuiltText = plan.NotBuilt > 0
            ? string.Create(De, $"{plan.NotBuilt:N0} {(plan.NotBuilt == 1 ? "Serie wird" : "Serien werden")} übersprungen — ihr Verfahren kommt später.")
            : null;
        HasOnlineOnly = plan.OnlineOnlyPhotos > 0;
        OnlineOnlyText = HasOnlineOnly
            ? string.Create(De, $"{plan.OnlineOnlyPhotos:N0} {(plan.OnlineOnlyPhotos == 1 ? "Foto liegt" : "Fotos liegen")} nur in OneDrive. Ohne Haken lädt Lumora nichts herunter — diese Fotos bleiben dann draußen.")
            : null;
        Background = plan.SuggestBackground;
        Format = _plannedFormat = plan.Format;
        Size = _plannedSize = plan.Size;
        SourceText = DescribeSource(plan, Mergeable);
        ToolText = "Werkzeug: " + (plan.ToolName ?? MergeTexts.ToolName(plan.Tool, null)) + " (Vorauswahl aus den Einstellungen)"
                   + (plan.ToolNote is { } note ? " — " + note : string.Empty);
        UpdateEstimate();
    }

    partial void OnBackgroundChanged(bool value) => UpdateEstimate();

    partial void OnFormatChanged(MergeOutputFormat value) => UpdateEstimate();

    partial void OnSizeChanged(MergeSize value) => UpdateEstimate();

    private void UpdateEstimate()
    {
        if (_plan is not { } plan)
        {
            return;
        }

        // RAW: Lesen und Entwickeln der DNG dauert länger (Nachtrag 0.5.56 Nr. 16: ≈ 150 s statt ≈ 80 s je Kugel) — nur für deren Fotos
        var priority = TimeSpan.FromSeconds(SeriesBatchMerge.PerPhoto.TotalSeconds * (plan.Photos + 0.4 * Math.Min(plan.FromRawPhotos, plan.Photos))
                                            * (plan.Tool == MergeTool.Hugin ? SeriesBatchMerge.HuginFactor : 1));
        var aside = priority * 2;
        EstimateText = string.Create(De,
            $"{plan.Photos:N0} Fotos · Zeit ≈ {SeriesTexts.Duration(priority)} mit Vorrang · ≈ {SeriesTexts.Duration(aside)} nebenbei · {MergeTexts.Format(Format)}, {MergeTexts.Size(Size)} · Ablage je Serie neben dem ersten Einzelbild, übrige Einstellungen aus „Zusammenfügen“");
    }

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private void Confirm()
    {
        var built = Groups.SelectMany(g => g.Group.Ids).ToList();
        var projections = new Dictionary<int, PanoramaProjection>();
        foreach (var row in Groups.Where(g => g.IsChanged && g.Selected is not null))
        {
            foreach (var id in row.Group.Ids)
            {
                projections[id] = row.Selected!.Projection;
            }
        }

        // Format und Größe nur mitgeben, wenn umgestellt — sonst gelten die Einstellungen (wie ein Lauf aus dem Fenster)
        Result = new SeriesBatchRequest(built, Background, projections.Count == 0 ? null : projections, AllowOnlineOnlyDownload,
            Format == _plannedFormat ? null : Format, Size == _plannedSize ? null : Size, _plan?.Tool);
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private bool CanConfirm() => Mergeable > 0;

    [RelayCommand]
    private void Cancel()
    {
        Result = null;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }
}
