using CommunityToolkit.Mvvm.ComponentModel;
using Lumora.Domain.Enums;
using Lumora.Imaging.Series;
using Lumora.SeriesUi;

namespace Lumora.Gallery.ViewModels;

/// <summary>
/// Serie der Kachel (ADR-0078 Abnahme Nr. 20, Teil B 0.5.53): farbiger Rahmen je Art auf allen Kacheln einer Serie (Farbe und
/// Strichart, gedämpft nach dem Zusammenfügen), Tooltip „Panorama · 26 Fotos“, bei „Eine Kachel je Serie“ die Marke der Titelkachel
/// mit Ein-Klick-Knopf. Gebündelt je Seite nachgetragen (<c>ISeriesService.GetMarksAsync</c>, eine Abfrage je Seite); der Rahmen
/// liegt in der Kachel-Vorlage — die Kachel bleibt ein Automation-Blatt.
/// </summary>
public sealed partial class GalleryItem
{
    /// <summary>Serie der Datei (null = keine; auch unsichere bzw. verworfene stehen hier, den Rahmen bestimmt <see cref="SeriesFrame"/>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SeriesToolTip), nameof(MediaToolTip), nameof(HasSeries), nameof(IsSeriesMerged), nameof(SeriesBadgeText),
        nameof(IsSeriesNew), nameof(CanQuickMergeSeries), nameof(QuickMergeText))]
    private SeriesMark? _seriesMark;

    /// <summary>Rahmen der Kachel (None = keiner).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SeriesToolTip), nameof(MediaToolTip))]
    private SeriesFrameKind _seriesFrame;

    /// <summary>„Serie anpassen“: herausgenommenes Foto (gedimmt, ohne Rahmen).</summary>
    [ObservableProperty] private bool _isSeriesExcluded;

    /// <summary>„Eine Kachel je Serie“: diese Kachel steht für ihre Serie (Marke mit Zahl, Ein-Klick-Knopf).</summary>
    [ObservableProperty] private bool _isSeriesTile;

    public bool HasSeries => SeriesMark is not null;

    public bool IsSeriesMerged => SeriesMark is { IsMerged: true };

    public bool IsSeriesNew => SeriesMark is { State: SeriesState.New, IsMerged: false };

    /// <summary>„Panorama · 26 Fotos · neu“ — nur, wenn die Kachel einen Rahmen trägt (unsichere bzw. ausgeblendete verworfene Serien schweigen).</summary>
    public string? SeriesToolTip => SeriesMark is { } m && SeriesFrame != SeriesFrameKind.None ? SeriesTexts.TileToolTip(m) : null;

    /// <summary>Tooltip des Bildbereichs: Aufnahmedatum, darunter die Serie.</summary>
    public string MediaToolTip => SeriesToolTip is { } series ? CaptureDateToolTip + "\n" + series : CaptureDateToolTip;

    /// <summary>Marke der Titelkachel: „Panorama · 26 Fotos“.</summary>
    public string SeriesBadgeText => SeriesMark is { } m ? $"{SeriesTexts.KindWithProjection(m.Kind, m.Projection)} · {SeriesTexts.Photos(m.ItemCount)}" : string.Empty;

    /// <summary>Ein-Klick auf der Titelkachel (Stufe 2: Panorama mit sicherer Aufnahmeart).</summary>
    public bool CanQuickMergeSeries => SeriesMark is { IsOffered: true, Kind: SeriesKind.Panorama, Projection: { } p } && p != PanoramaProjection.Auto;

    public string QuickMergeText => SeriesMark is { } m ? SeriesTexts.OneClick(MergeMethod.Panorama, m.Projection) : string.Empty;

    /// <summary>Serie samt Rahmenregel setzen (<paramref name="showDismissed"/> = „Verworfene Serien zeigen“).</summary>
    internal void ApplySeries(SeriesMark? mark, bool showDismissed, bool oneTilePerSeries)
    {
        // Ergebnis einer Serie (Stufe 3 Teil B): nur als Titelkachel bei „eine Kachel je Serie“ mit Rahmen und Marke — sonst trägt es nur
        // seine Ergebnis-Marke „Panorama · aus n Fotos“ (es ist kein Foto der Serie)
        if (mark is { IsResult: true } && !(oneTilePerSeries && mark.IsCover))
        {
            mark = null;
        }

        SeriesMark = mark;
        SeriesFrame = IsSeriesExcluded ? SeriesFrameKind.None : SeriesUi.SeriesFrame.For(mark, showDismissed);
        IsSeriesTile = oneTilePerSeries && mark is { IsCover: true };
    }

    partial void OnCaptureDateChanged(Lumora.Services.Metadata.CaptureDateInfo? value) => OnPropertyChanged(nameof(MediaToolTip));
}
