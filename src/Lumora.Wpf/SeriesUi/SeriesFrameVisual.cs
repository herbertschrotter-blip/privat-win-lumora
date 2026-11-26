using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;

namespace Lumora.SeriesUi;

/// <summary>
/// Farbiger Rahmen je Serien-Art (ADR-0078 Abnahme Nr. 20, Teil B 0.5.53) als schlankes Zeichen-Element: kein Steuerelement, kein
/// eigener Automation-Peer (die Kachel bleibt ein Blatt im UI-Automation-Baum), kein Treffer-Test. Farbe aus
/// <see cref="SeriesColorDictionary"/> per Ressourcen-Verweis (folgt Hell/Dunkel), Strichart je Art aus <see cref="SeriesFrame.Dashes"/>.
/// Ohne Serie (<see cref="SeriesFrameKind.None"/>) zeichnet es nichts. „Gedämpft“ über einen durchscheinenden Stift statt
/// <c>Opacity</c> (keine eigene Ebene beim Zeichnen); Stifte werden geteilt (eingefroren, je Art/Farbe/Stärke/Dämpfung einmal) —
/// beim Scrollen mit recycelten Kacheln entsteht so kein neuer Stift je Kachel.
/// </summary>
public sealed class SeriesFrameVisual : FrameworkElement
{
    public static readonly DependencyProperty FrameProperty = DependencyProperty.Register(
        nameof(Frame), typeof(SeriesFrameKind), typeof(SeriesFrameVisual),
        new FrameworkPropertyMetadata(SeriesFrameKind.None, FrameworkPropertyMetadataOptions.AffectsRender, OnFrameChanged));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(SeriesFrameVisual),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness), typeof(double), typeof(SeriesFrameVisual),
        new FrameworkPropertyMetadata(SeriesFrame.Thickness, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
        nameof(CornerRadius), typeof(double), typeof(SeriesFrameVisual),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Schon zusammengefügt: Rahmen gedämpft (<see cref="SeriesFrame.MergedOpacity"/>).</summary>
    public static readonly DependencyProperty IsDimmedProperty = DependencyProperty.Register(
        nameof(IsDimmed), typeof(bool), typeof(SeriesFrameVisual),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly ConcurrentDictionary<(SeriesFrameKind Kind, Brush Brush, double Thickness, bool Dimmed), Pen> s_pens = new();

    public SeriesFrameVisual()
    {
        IsHitTestVisible = false;
        Focusable = false;
        SnapsToDevicePixels = true;
    }

    public SeriesFrameKind Frame
    {
        get => (SeriesFrameKind)GetValue(FrameProperty);
        set => SetValue(FrameProperty, value);
    }

    public Brush? Stroke
    {
        get => (Brush?)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public bool IsDimmed
    {
        get => (bool)GetValue(IsDimmedProperty);
        set => SetValue(IsDimmedProperty, value);
    }

    /// <summary>Kein eigener Peer: die Kachel (bzw. die Legende) meldet Art und Zahl selbst.</summary>
    protected override AutomationPeer? OnCreateAutomationPeer() => null;

    private static void OnFrameChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var visual = (SeriesFrameVisual)d;
        var kind = (SeriesFrameKind)e.NewValue;
        if (kind == SeriesFrameKind.None)
        {
            visual.ClearValue(StrokeProperty);
        }
        else
        {
            visual.SetResourceReference(StrokeProperty, SeriesFrame.BrushKey(kind));
        }
    }

    /// <summary>Geteilter, eingefrorener Stift (Farbe der Art, Strichart, Stärke, gedämpft).</summary>
    internal static Pen PenFor(SeriesFrameKind kind, Brush stroke, double thickness, bool dimmed)
    {
        if (s_pens.Count > 64)
        {
            s_pens.Clear(); // nach vielen Theme-Wechseln (neue Pinsel) nicht unbegrenzt wachsen
        }

        return s_pens.GetOrAdd((kind, stroke, thickness, dimmed), static key =>
        {
            var brush = key.Brush;
            if (key.Dimmed)
            {
                brush = key.Brush.CloneCurrentValue();
                brush.Opacity = SeriesFrame.MergedOpacity;
                brush.Freeze();
            }

            var pen = new Pen(brush, key.Thickness)
            {
                DashStyle = SeriesFrame.DashStyleOf(key.Kind),
                DashCap = PenLineCap.Flat,
                LineJoin = PenLineJoin.Round,
            };
            pen.Freeze();
            return pen;
        });
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var kind = Frame;
        if (kind == SeriesFrameKind.None || Stroke is not { } stroke || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var t = StrokeThickness;
        var rect = new Rect(t / 2, t / 2, System.Math.Max(0, ActualWidth - t), System.Math.Max(0, ActualHeight - t));
        var radius = System.Math.Max(0, CornerRadius - t / 2);
        drawingContext.DrawRoundedRectangle(null, PenFor(kind, stroke, t, IsDimmed), rect, radius, radius);
    }
}

/// <summary>Kleines Muster der Art für Legende (Flyout, Einstellungen, Titelkachel): derselbe Rahmen auf 22 × 14.</summary>
public sealed class SeriesLegendSwatch : FrameworkElement
{
    public static readonly DependencyProperty FrameProperty = DependencyProperty.Register(
        nameof(Frame), typeof(SeriesFrameKind), typeof(SeriesLegendSwatch),
        new FrameworkPropertyMetadata(SeriesFrameKind.None, FrameworkPropertyMetadataOptions.AffectsRender, OnFrameChanged));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(SeriesLegendSwatch),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public SeriesLegendSwatch()
    {
        Width = 22;
        Height = 14;
        IsHitTestVisible = false;
        Focusable = false;
        VerticalAlignment = VerticalAlignment.Center;
    }

    public SeriesFrameKind Frame
    {
        get => (SeriesFrameKind)GetValue(FrameProperty);
        set => SetValue(FrameProperty, value);
    }

    public Brush? Stroke
    {
        get => (Brush?)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    protected override AutomationPeer? OnCreateAutomationPeer() => null;

    private static void OnFrameChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var swatch = (SeriesLegendSwatch)d;
        var kind = (SeriesFrameKind)e.NewValue;
        if (kind == SeriesFrameKind.None)
        {
            swatch.ClearValue(StrokeProperty);
        }
        else
        {
            swatch.SetResourceReference(StrokeProperty, SeriesFrame.BrushKey(kind));
        }
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (Frame == SeriesFrameKind.None || Stroke is not { } stroke || ActualWidth <= 2.5 || ActualHeight <= 2.5)
        {
            return;
        }

        drawingContext.DrawRoundedRectangle(null, SeriesFrameVisual.PenFor(Frame, stroke, 2.5, false), new Rect(1.25, 1.25, ActualWidth - 2.5, ActualHeight - 2.5), 3, 3);
    }
}
