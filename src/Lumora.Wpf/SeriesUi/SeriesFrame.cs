using System.Windows.Media;
using Lumora.Domain.Enums;
using Lumora.Imaging.Series;

namespace Lumora.SeriesUi;

/// <summary>Rahmen einer Kachel je Serien-Art (Abnahme Nr. 20); <see cref="None"/> = kein Rahmen.</summary>
public enum SeriesFrameKind
{
    None = 0,
    Panorama,
    ExposureBracket,
    Burst,
    FocusBracket,
    Interval,
    PanoramaBracket,

    /// <summary>„Keine Serie“ — nur mit „Verworfene Serien zeigen“ (grau gepunktet).</summary>
    Dismissed,
}

/// <summary>
/// Regel des farbigen Rahmens (ADR-0078 Abnahme Nr. 20, Teil B 0.5.53): angebotene Serien (Sicherheit ≥ 0,7, nicht verworfen)
/// zeigen den Rahmen ihrer Art auf allen Kacheln; zusammengefügte gedämpft; verworfene nur mit „Verworfene Serien zeigen“ grau
/// gepunktet; unsichere (0,5–0,7) ohne Rahmen (sie erscheinen nur als Vorschlag im Fenster). Farbe UND Strichart unterscheiden die
/// Arten — so bleibt der Rahmen auch bei Farbschwäche lesbar (Symbol der Art in Tooltip und Legende).
/// </summary>
public static class SeriesFrame
{
    /// <summary>Strichstärke in DIP (die Auswahl ist ein 2-px-Rahmen in Akzentfarbe außen um die ganze Kachel).</summary>
    public const double Thickness = 3;

    /// <summary>Deckkraft eines zusammengefügten Rahmens („gedämpft“).</summary>
    public const double MergedOpacity = 0.4;

    public static SeriesFrameKind For(SeriesMark? mark, bool showDismissed)
    {
        if (mark is null)
        {
            return SeriesFrameKind.None;
        }

        if (mark.State == SeriesState.Dismissed)
        {
            return showDismissed ? SeriesFrameKind.Dismissed : SeriesFrameKind.None;
        }

        return mark.IsOffered ? For(mark.Kind) : SeriesFrameKind.None;
    }

    public static SeriesFrameKind For(SeriesKind kind) => kind switch
    {
        SeriesKind.Panorama => SeriesFrameKind.Panorama,
        SeriesKind.ExposureBracket => SeriesFrameKind.ExposureBracket,
        SeriesKind.Burst => SeriesFrameKind.Burst,
        SeriesKind.FocusBracket => SeriesFrameKind.FocusBracket,
        SeriesKind.Interval => SeriesFrameKind.Interval,
        SeriesKind.PanoramaBracket => SeriesFrameKind.PanoramaBracket,
        _ => SeriesFrameKind.None,
    };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<SeriesFrameKind, DashStyle> s_dashStyles = new();

    /// <summary>Strichmuster als geteilter, eingefrorener <see cref="DashStyle"/> (durchgezogen = <see cref="DashStyles.Solid"/>).</summary>
    public static DashStyle DashStyleOf(SeriesFrameKind kind)
        => s_dashStyles.GetOrAdd(kind, static k =>
        {
            var dashes = Dashes(k);
            if (dashes.Count == 0)
            {
                return DashStyles.Solid;
            }

            var style = new DashStyle(dashes, 0);
            style.Freeze();
            return style;
        });

    /// <summary>Strichmuster in Vielfachen der Strichstärke (leer = durchgezogen).</summary>
    public static DoubleCollection Dashes(SeriesFrameKind kind)
    {
        var dashes = kind switch
        {
            SeriesFrameKind.ExposureBracket => new DoubleCollection { 3, 1.5 },
            SeriesFrameKind.Burst => new DoubleCollection { 1, 1 },
            SeriesFrameKind.FocusBracket => new DoubleCollection { 4, 1, 1, 1 },
            SeriesFrameKind.Interval => new DoubleCollection { 2, 2 },
            SeriesFrameKind.PanoramaBracket => new DoubleCollection { 4, 1, 1, 1, 1, 1 },
            SeriesFrameKind.Dismissed => new DoubleCollection { 0.5, 1.5 },
            _ => new DoubleCollection(),
        };
        dashes.Freeze();
        return dashes;
    }

    /// <summary>Ressourcen-Schlüssel des Pinsels der Art (<see cref="SeriesColorDictionary"/>).</summary>
    public static string BrushKey(SeriesFrameKind kind) => "LumoraSeries" + kind + "Brush";

    /// <summary>Ressourcen-Schlüssel des Strichmusters der Art.</summary>
    public static string DashKey(SeriesFrameKind kind) => "LumoraSeries" + kind + "Dashes";
}
