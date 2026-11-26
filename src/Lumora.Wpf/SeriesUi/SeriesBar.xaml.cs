using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;

namespace Lumora.SeriesUi;

/// <summary>Serien-Leiste über einer geöffneten Serie (Mockup 28 Ansicht 3). Logik in <see cref="GallerySeriesViewModel"/>.</summary>
public partial class SeriesBar : UserControl
{
    public SeriesBar()
    {
        InitializeComponent();
    }

    /// <summary>Pfeil am Ein-Klick-Knopf: Aufnahmearten mit „Vorschlag“/„passt“, nicht gebaute mit „kommt später“, „Alle Verfahren im Fenster…“.</summary>
    private void OnChoicesClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not GallerySeriesViewModel vm)
        {
            return;
        }

        var menu = new ContextMenu { PlacementTarget = ChoicesButton, Placement = PlacementMode.Bottom };
        foreach (var choice in vm.MethodChoices)
        {
            var chosen = choice;
            var item = new MenuItem
            {
                Header = choice.Fit.Length == 0 ? choice.Header : $"{choice.Header}  ·  {choice.Fit}",
                IsEnabled = choice.IsEnabled,
                FontWeight = choice.IsSuggested ? FontWeights.SemiBold : FontWeights.Normal,
                Command = vm.MergeWithCommand,
                CommandParameter = chosen,
            };
            if (choice.Fit.Length == 0)
            {
                menu.Items.Add(new Separator());
            }

            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }
}

/// <summary>Kleine Umrechner der Serien-Leiste.</summary>
public static class SeriesBarConverters
{
    /// <summary>„Serie anpassen“ hervorgehoben, solange angepasst wird.</summary>
    public static IValueConverter AdjustAppearance { get; } = new Lambda(v => v is true ? ControlAppearance.Primary : ControlAppearance.Secondary);

    /// <summary>true → Collapsed, sonst Visible.</summary>
    public static IValueConverter InverseVisibility { get; } = new Lambda(v => v is true ? Visibility.Collapsed : Visibility.Visible);

    private sealed class Lambda(Func<object?, object> convert) : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => convert(value);

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
