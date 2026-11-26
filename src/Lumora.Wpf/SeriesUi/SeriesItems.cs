using CommunityToolkit.Mvvm.ComponentModel;
using Lumora.Domain.Enums;
using Lumora.Imaging.Series;
using Wpf.Ui.Controls;

namespace Lumora.SeriesUi;

/// <summary>Eine Art im Flyout „Serien“ (Haken, Zahl, Legende mit Farbe und Strichart).</summary>
public sealed partial class SeriesKindEntry(SeriesKind kind) : ObservableObject
{
    public SeriesKind Kind { get; } = kind;

    public string Name => SeriesTexts.Kind(Kind);

    public SymbolRegular Symbol => SeriesTexts.Symbol(Kind);

    /// <summary>Rahmen der Art (Legende: Farbe aus <see cref="SeriesColorDictionary"/>, Strichmuster).</summary>
    public SeriesFrameKind Frame => SeriesFrame.For(Kind);

    /// <summary>„blau, durchgezogen“.</summary>
    public string LegendText => $"{SeriesTexts.Color(Frame)}, {SeriesTexts.Stroke(Frame)}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsZero))]
    private int _count;

    [ObservableProperty] private bool _isChecked = true;

    public bool IsZero => Count == 0;
}

/// <summary>Panoramen je vorgeschlagener Aufnahmeart (Flyout: „48 Kugel, 43 Zylinder …“).</summary>
public sealed record SeriesProjectionEntry(string Name, int Count);

/// <summary>Zustand im Flyout (Neu · 12 | Offen | Alle | Zusammengefügt · 2 | Verworfene · 1).</summary>
public sealed partial class SeriesStateOption(SeriesStateFilter state) : ObservableObject
{
    public SeriesStateFilter State { get; } = state;

    [ObservableProperty] private string _label = string.Empty;

    [ObservableProperty] private bool _isSelected;
}

/// <summary>Ein Verfahren bzw. eine Aufnahmeart im Pfeil des Ein-Klick-Knopfs („passt“ / „eher nicht“ / „kommt später“).</summary>
public sealed record SeriesMethodChoice(string Header, string Fit, MergeMethod Method, PanoramaProjection? Projection, bool IsEnabled, bool IsSuggested);
