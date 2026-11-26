using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Wpf.Ui.Appearance;

namespace Lumora.SeriesUi;

/// <summary>
/// Farben und Strichmuster der Serien-Rahmen je Art als App-Ressourcen (in <c>App.xaml</c> eingehängt, ADR-0078 Abnahme Nr. 20,
/// Teil B 0.5.53): Panorama blau, Belichtungsreihe orange, Serienbild grün, Fokusreihe violett, Intervall türkis, verworfen grau —
/// je eine helle und eine dunkle Fassung. Folgt <see cref="ApplicationThemeManager.Changed"/> wie <c>LumoraBrandDictionary</c>;
/// Kachel, Liste und Legende binden per <c>DynamicResource</c>.
/// </summary>
public sealed class SeriesColorDictionary : ResourceDictionary
{
    /// <summary>Hell: kräftig genug auf hellem Grund und auf Fotos.</summary>
    internal static readonly IReadOnlyDictionary<SeriesFrameKind, Color> Light = new Dictionary<SeriesFrameKind, Color>
    {
        [SeriesFrameKind.Panorama] = Color.FromRgb(0x00, 0x67, 0xC0),
        [SeriesFrameKind.ExposureBracket] = Color.FromRgb(0xD9, 0x73, 0x00),
        [SeriesFrameKind.Burst] = Color.FromRgb(0x10, 0x8A, 0x4E),
        [SeriesFrameKind.FocusBracket] = Color.FromRgb(0x8A, 0x45, 0xC8),
        [SeriesFrameKind.Interval] = Color.FromRgb(0x00, 0x83, 0x8F),
        [SeriesFrameKind.PanoramaBracket] = Color.FromRgb(0x00, 0x67, 0xC0),
        [SeriesFrameKind.Dismissed] = Color.FromRgb(0x8A, 0x8A, 0x8A),
    };

    /// <summary>Dunkel: heller, damit der Rahmen auf dunklem Grund nicht versinkt.</summary>
    internal static readonly IReadOnlyDictionary<SeriesFrameKind, Color> Dark = new Dictionary<SeriesFrameKind, Color>
    {
        [SeriesFrameKind.Panorama] = Color.FromRgb(0x4C, 0xA8, 0xF5),
        [SeriesFrameKind.ExposureBracket] = Color.FromRgb(0xFF, 0xAE, 0x42),
        [SeriesFrameKind.Burst] = Color.FromRgb(0x4C, 0xD3, 0x8A),
        [SeriesFrameKind.FocusBracket] = Color.FromRgb(0xC3, 0x9B, 0xFF),
        [SeriesFrameKind.Interval] = Color.FromRgb(0x3F, 0xD2, 0xDE),
        [SeriesFrameKind.PanoramaBracket] = Color.FromRgb(0x4C, 0xA8, 0xF5),
        [SeriesFrameKind.Dismissed] = Color.FromRgb(0xA0, 0xA0, 0xA0),
    };

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private bool? _dark;

    public SeriesColorDictionary()
    {
        foreach (var kind in Enum.GetValues<SeriesFrameKind>())
        {
            if (kind != SeriesFrameKind.None)
            {
                this[SeriesFrame.DashKey(kind)] = SeriesFrame.Dashes(kind);
            }
        }

        var theme = ApplicationThemeManager.GetAppTheme();
        Apply(theme);
        ApplicationThemeManager.Changed += OnThemeChanged; // lebt so lange wie die App-Ressourcen
        if (theme == ApplicationTheme.Unknown)
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Apply(ApplicationThemeManager.GetAppTheme()));
        }
    }

    /// <summary>Vom Theme-Wechsel abmelden (kurzlebige Instanzen in Tests).</summary>
    public void Detach() => ApplicationThemeManager.Changed -= OnThemeChanged;

    /// <summary>Pinsel für das Farbschema eintragen.</summary>
    public void Apply(ApplicationTheme theme)
    {
        var dark = theme is ApplicationTheme.Dark or ApplicationTheme.HighContrast;
        if (_dark == dark)
        {
            return;
        }

        _dark = dark;
        foreach (var (kind, color) in dark ? Dark : Light)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            this[SeriesFrame.BrushKey(kind)] = brush;
        }
    }

    private void OnThemeChanged(ApplicationTheme theme, Color accent)
    {
        if (_dispatcher.CheckAccess())
        {
            Apply(theme);
        }
        else
        {
            _dispatcher.BeginInvoke(() => Apply(theme));
        }
    }
}
