using System;
using System.Windows;
using System.Windows.Controls;

namespace Lumora.SeriesUi;

/// <summary>Chip + Flyout „Serien“ (Mockup 28 Ansicht 2). Logik in <see cref="GallerySeriesViewModel"/>.</summary>
public partial class SeriesFilterDropDown : UserControl
{
    /// <summary>
    /// DataContext der Filterkarte (Galerie bzw. auf der Orte-Seite zuerst deren eigenes ViewModel): daraus kommen DataContext
    /// (<see cref="GallerySeriesViewModel"/>) und Sichtbarkeit — ohne Bindungspfad, also ohne Binding-Fehler auf fremden Seiten.
    /// </summary>
    public static readonly DependencyProperty HostProperty = DependencyProperty.Register(
        nameof(Host), typeof(object), typeof(SeriesFilterDropDown), new PropertyMetadata(null, OnHostChanged));

    public SeriesFilterDropDown()
    {
        InitializeComponent();
        DataContext = null;
        Visibility = Visibility.Collapsed;
    }

    public object? Host
    {
        get => GetValue(HostProperty);
        set => SetValue(HostProperty, value);
    }

    private static void OnHostChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var dropDown = (SeriesFilterDropDown)d;
        var series = (e.NewValue as Gallery.ViewModels.GalleryViewModel)?.Series;
        dropDown.DataContext = series;
        dropDown.Visibility = series is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Flyout offen (Rauchtest, Bildschirmfotos).</summary>
    public bool IsFlyoutOpen
    {
        get => FilterPopup.IsOpen;
        set => FilterPopup.IsOpen = value;
    }

    /// <summary>Inhalt des Flyouts (für Bildschirmfotos samt Popup).</summary>
    internal FrameworkElement? FlyoutContent => FilterPopup.Child as FrameworkElement;

    private void OnPopupOpened(object? sender, EventArgs e)
    {
        if (FilterPopup.Child is FrameworkElement content)
        {
            var window = Window.GetWindow(this);
            var chipLeft = window is null ? (double?)null : Toggle.TranslatePoint(new Point(0, 0), window).X;
            var windowWidth = (window?.Content as FrameworkElement)?.ActualWidth ?? window?.ActualWidth ?? 0;
            FilterPopup.HorizontalOffset = HorizontalOffsetFor(Toggle.ActualWidth, content.Width, chipLeft, windowWidth);
        }

        if (DataContext is GallerySeriesViewModel vm)
        {
            _ = vm.RefreshAsync();
        }
    }

    /// <summary>Abstand des Flyouts zum Fensterrand.</summary>
    internal const double WindowMargin = 8;

    /// <summary>
    /// Waagrechter Versatz des Flyouts zum Chip (Nachtrag 0.5.54): rechtsbündig am Chip — der steht meist weit rechts in der Zeile
    /// „Inhalt“ —, aber immer ganz im Fenster: bricht die Zeile bei einem schmalen Fenster um, rückt das Flyout nach rechts statt über
    /// den linken Fensterrand hinaus; der linke Rand hat Vorrang. Ohne Fenster (Tests) nur rechtsbündig.
    /// </summary>
    internal static double HorizontalOffsetFor(double chipWidth, double flyoutWidth, double? chipLeftInWindow, double windowWidth)
    {
        var offset = chipWidth - flyoutWidth;
        if (chipLeftInWindow is not { } left || windowWidth <= 0)
        {
            return offset;
        }

        offset = Math.Min(offset, windowWidth - WindowMargin - flyoutWidth - left);
        return Math.Max(offset, WindowMargin - left);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => FilterPopup.IsOpen = false;
}
