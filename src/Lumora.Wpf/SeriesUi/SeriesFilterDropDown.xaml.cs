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
        // rechtsbündig am Chip: der Chip steht weit rechts in der Zeile „Inhalt“, das Flyout soll im Fenster bleiben
        if (FilterPopup.Child is FrameworkElement content)
        {
            FilterPopup.HorizontalOffset = Toggle.ActualWidth - content.Width;
        }

        if (DataContext is GallerySeriesViewModel vm)
        {
            _ = vm.RefreshAsync();
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => FilterPopup.IsOpen = false;
}
