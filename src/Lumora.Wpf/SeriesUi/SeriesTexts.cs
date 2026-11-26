using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Series;
using Wpf.Ui.Controls;

namespace Lumora.SeriesUi;

/// <summary>
/// Oberflächentexte der Serien (ADR-0078 Punkt 4/9, Teil B 0.5.53): Namen und Symbole der Arten, Titel, Tooltip der Kachel
/// („Panorama · 26 Fotos“), Gründe als Chips aus den Codes (<see cref="SeriesReasons"/> — die Erkennung speichert nur Codes,
/// nie Namen oder Pfade), Ein-Klick-Beschriftung. Drei Punkte ohne Leerzeichen davor wie im Foto-Menü (ADR-0078 Punkt 1).
/// </summary>
public static class SeriesTexts
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    /// <summary>Arten in der Reihenfolge von Flyout, Legende und Einstellungen.</summary>
    public static IReadOnlyList<SeriesKind> Kinds { get; } =
        [SeriesKind.Panorama, SeriesKind.ExposureBracket, SeriesKind.Burst, SeriesKind.FocusBracket, SeriesKind.Interval, SeriesKind.PanoramaBracket];

    public static string Kind(SeriesKind kind) => kind switch
    {
        SeriesKind.Panorama => "Panorama",
        SeriesKind.ExposureBracket => "Belichtungsreihe",
        SeriesKind.Burst => "Serienbild",
        SeriesKind.FocusBracket => "Fokusreihe",
        SeriesKind.Interval => "Intervall",
        SeriesKind.PanoramaBracket => "Panorama-Belichtungsreihe",
        _ => "Serie",
    };

    /// <summary>Mehrzahl für Chip, „Es gilt“ und Stapel („Panoramen“).</summary>
    public static string KindPlural(SeriesKind kind) => kind switch
    {
        SeriesKind.Panorama => "Panoramen",
        SeriesKind.ExposureBracket => "Belichtungsreihen",
        SeriesKind.Burst => "Serienbilder",
        SeriesKind.FocusBracket => "Fokusreihen",
        SeriesKind.Interval => "Intervalle",
        SeriesKind.PanoramaBracket => "Panorama-Belichtungsreihen",
        _ => "Serien",
    };

    public static SymbolRegular Symbol(SeriesKind kind) => kind switch
    {
        SeriesKind.Panorama => SymbolRegular.GlanceHorizontal24,
        SeriesKind.ExposureBracket => SymbolRegular.CircleHalfFill24,
        SeriesKind.Burst => SymbolRegular.Stack24,
        SeriesKind.FocusBracket => SymbolRegular.Scan24,
        SeriesKind.Interval => SymbolRegular.Timer24,
        SeriesKind.PanoramaBracket => SymbolRegular.Hdr24,
        _ => SymbolRegular.SquareMultiple24,
    };

    /// <summary>Strichart als Wort (Legende, Tooltip) — unterscheidbar auch ohne Farbe.</summary>
    public static string Stroke(SeriesFrameKind frame) => frame switch
    {
        SeriesFrameKind.Panorama => "durchgezogen",
        SeriesFrameKind.ExposureBracket => "lang gestrichelt",
        SeriesFrameKind.Burst => "gepunktet",
        SeriesFrameKind.FocusBracket => "Strich-Punkt",
        SeriesFrameKind.Interval => "kurz gestrichelt",
        SeriesFrameKind.PanoramaBracket => "Strich-Punkt-Punkt",
        SeriesFrameKind.Dismissed => "grau gepunktet",
        _ => string.Empty,
    };

    /// <summary>Farbe als Wort (Legende) — Vorschlag aus der Abnahme Nr. 20.</summary>
    public static string Color(SeriesFrameKind frame) => frame switch
    {
        SeriesFrameKind.Panorama => "blau",
        SeriesFrameKind.ExposureBracket => "orange",
        SeriesFrameKind.Burst => "grün",
        SeriesFrameKind.FocusBracket => "violett",
        SeriesFrameKind.Interval => "türkis",
        SeriesFrameKind.PanoramaBracket => "blau",
        SeriesFrameKind.Dismissed => "grau",
        _ => string.Empty,
    };

    /// <summary>„26 Fotos“.</summary>
    public static string Photos(int count) => string.Create(De, $"{count:N0} {(count == 1 ? "Foto" : "Fotos")}");

    /// <summary>„Panorama · Kugel 360°“ bzw. „Belichtungsreihe“.</summary>
    public static string KindWithProjection(SeriesKind kind, PanoramaProjection? projection)
        => kind is SeriesKind.Panorama or SeriesKind.PanoramaBracket && projection is { } p and not PanoramaProjection.Auto
            ? $"{Kind(kind)} · {MergeTexts.Projection(p)}"
            : Kind(kind);

    /// <summary>Tooltip der Kachel: „Panorama · 26 Fotos“ plus Zustand.</summary>
    public static string TileToolTip(SeriesMark mark)
    {
        var text = $"{Kind(mark.Kind)} · {Photos(mark.ItemCount)}";
        if (mark.State == SeriesState.Dismissed)
        {
            return text + " · „Keine Serie“ (verworfen)";
        }

        if (mark.IsMerged)
        {
            text += " · schon zusammengefügt";
        }
        else if (mark.State == SeriesState.New)
        {
            text += " · neu";
        }

        if (mark.OnlineOnly > 0)
        {
            text += string.Create(De, $" · {mark.OnlineOnly:N0} nur in OneDrive");
        }

        return text;
    }

    /// <summary>Titel der Serien-Leiste: „Panorama · Kugel 360° · 26 Fotos“.</summary>
    public static string Title(SeriesSummary s) => $"{KindWithProjection(s.Kind, s.SuggestedProjection)} · {Photos(s.ItemCount)}";

    /// <summary>Bedingung in „Es gilt“ für eine geöffnete Serie: „Serie: Panorama · 26 Fotos“.</summary>
    public static string OpenCondition(SeriesSummary s) => $"Serie: {Kind(s.Kind)} · {Photos(s.ItemCount)}";

    /// <summary>„Sa, 14.06.2025 · 10:42:05–10:42:56 (51 s)“.</summary>
    public static string TimeSpanText(SeriesSummary s)
    {
        if (s.FirstCapturedAt is not { } first)
        {
            return "ohne Aufnahmezeit";
        }

        var last = s.LastCapturedAt ?? first;
        var day = first.ToString("ddd, dd.MM.yyyy", De);
        var range = first.Date == last.Date
            ? $"{first.ToString("HH:mm:ss", De)}–{last.ToString("HH:mm:ss", De)}"
            : $"{first.ToString("HH:mm", De)} – {last.ToString("dd.MM. HH:mm", De)}";
        return $"{day} · {range} ({Duration(last - first)})";
    }

    /// <summary>„51 s“, „4 min 10 s“, „2 h 5 min“.</summary>
    public static string Duration(TimeSpan d)
    {
        if (d < TimeSpan.Zero)
        {
            d = -d;
        }

        if (d.TotalSeconds < 60)
        {
            return string.Create(De, $"{Math.Round(d.TotalSeconds):0} s");
        }

        if (d.TotalMinutes < 60)
        {
            return d.Seconds == 0 ? string.Create(De, $"{(int)d.TotalMinutes} min") : string.Create(De, $"{(int)d.TotalMinutes} min {d.Seconds} s");
        }

        return string.Create(De, $"{(int)d.TotalHours} h {d.Minutes} min");
    }

    /// <summary>Sicherheit in Worten (keine Zahlen in der Leiste).</summary>
    public static string Confidence(double confidence) => confidence switch
    {
        >= 0.9 => "Sicherheit hoch",
        >= SeriesLimits.OfferThreshold => "Sicherheit mittel",
        _ => "unsicher — nur als Vorschlag im Fenster",
    };

    /// <summary>Gründe als Chips („DJI-Panorama-Ordner“, „Gimbal 8 × 3 + 2“, „Gier 360°“, „Überlappung ≈ 35 %“ …).</summary>
    public static IReadOnlyList<string> Reasons(IEnumerable<string> codes)
    {
        var list = new List<string>();
        foreach (var raw in codes)
        {
            var parts = raw.Split(':', 2);
            var value = parts.Length == 2 ? parts[1] : null;
            var text = parts[0] switch
            {
                SeriesReasons.DjiFolder => "DJI-Panorama-Ordner",
                SeriesReasons.Gimbal => "Gimbal-Winkel",
                SeriesReasons.GimbalRows when value is not null => "Gimbal " + GimbalRows(value),
                SeriesReasons.YawSpan when Number(value) is { } yaw => string.Create(De, $"Gier {yaw:0}°"),
                SeriesReasons.PitchMin when Number(value) is { } pitch => string.Create(De, $"Neigung bis {pitch:0}°"),
                SeriesReasons.Count when Number(value) is { } n => string.Create(De, $"{n:0} Fotos"),
                SeriesReasons.Duration when Number(value) is { } sec => Duration(TimeSpan.FromSeconds(sec)),
                SeriesReasons.SameCamera => "gleiche Kamera",
                SeriesReasons.OnlineOnly when Number(value) is { } n => string.Create(De, $"{n:0} nur in OneDrive"),
                SeriesReasons.Unreachable when Number(value) is { } n => string.Create(De, $"{n:0} nicht erreichbar"),
                SeriesReasons.Overlap when Number(value) is { } pct => string.Create(De, $"Überlappung ≈ {pct:0} %"),
                SeriesReasons.Motion => value switch
                {
                    "pan" => "seitlicher Schwenk",
                    "tilt" => "senkrechter Schwenk",
                    "stand" => "Kamera steht",
                    "zoom" => "Zoom",
                    _ => null,
                },
                SeriesReasons.NoSuggestion => "Aufnahmeart unsicher",
                SeriesReasons.AutoBracket => "Belichtungsreihe der Kamera",
                SeriesReasons.EvSteps when Number(value) is { } n => string.Create(De, $"{n:0} Belichtungsstufen"),
                SeriesReasons.EvRange when Number(value) is { } ev => string.Create(De, $"Spanne {ev:0.#} EV"),
                SeriesReasons.Iso when Number(value) is { } iso => string.Create(De, $"ISO {iso:0}"),
                SeriesReasons.Interval when Number(value) is { } sec => "alle " + Duration(TimeSpan.FromSeconds(sec)),
                SeriesReasons.FocusWalk => "wandernder Fokus",
                SeriesReasons.Faces when Number(value) is { } n => string.Create(De, $"{n:0} Gesichter je Foto"),
                SeriesReasons.Brackets when value is not null => value.Replace("x", " Positionen × ", StringComparison.Ordinal) + " Belichtungen",
                SeriesReasons.NoImageCheck => "ohne Bildprüfung",
                SeriesReasons.ExistingResult => "eigenes Ergebnis gefunden",
                SeriesReasons.Copies when Number(value) is { } n => string.Create(De, $"{n:0} Kopien ausgelassen"),
                _ => null,
            };
            if (text is not null && !list.Contains(text))
            {
                list.Add(text);
            }
        }

        return list;
    }

    /// <summary>„8-8-8-2“ → „8 × 3 + 2“ (gleich große Reihen zusammengefasst), sonst „8 + 8 + 5“.</summary>
    internal static string GimbalRows(string value)
    {
        var rows = value.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(r => int.TryParse(r, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0).Where(n => n > 0).ToList();
        if (rows.Count == 0)
        {
            return value;
        }

        var first = rows[0];
        var same = rows.TakeWhile(r => r == first).Count();
        var head = same > 1 ? $"{first} × {same}" : first.ToString(CultureInfo.InvariantCulture);
        var rest = rows.Skip(same).Select(r => r.ToString(CultureInfo.InvariantCulture));
        return string.Join(" + ", new[] { head }.Concat(rest));
    }

    private static double? Number(string? value)
        => value is not null && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    /// <summary>Ein-Klick-Knopf: „Panorama 360° zusammenfügen“, „Panorama zusammenfügen“.</summary>
    public static string OneClick(SeriesSummary s) => OneClick(s.SuggestedMethod, s.SuggestedProjection);

    public static string OneClick(MergeMethod method, PanoramaProjection? projection) => method switch
    {
        MergeMethod.Panorama when projection == PanoramaProjection.Spherical360 => "Panorama 360° zusammenfügen",
        MergeMethod.Panorama => "Panorama zusammenfügen",
        _ => $"{MergeTexts.Method(method)} zusammenfügen",
    };

    /// <summary>Rechtsklick „Bearbeiten ▸ Serie mit 26 Fotos zusammenfügen…“ (ADR-0078 Punkt 7).</summary>
    public static string MenuMerge(int count) => string.Create(De, $"Serie mit {count:N0} Fotos zusammenfügen…");

    public const string MenuShow = "Serie zeigen";

    public const string MenuDismiss = "Keine Serie";

    public const string MenuRestore = "Wieder als Serie zeigen";

    public const string MenuAddTo = "Zur Serie hinzufügen";

    /// <summary>
    /// Warum „Zur Serie hinzufügen“ für diese Kachel gesperrt ist (Nachtrag 0.5.54: nur vorhandene Einzelbilder — keine fehlende Datei,
    /// kein zusammengefügtes Ergebnis, keine verbesserte Fassung); null = frei.
    /// </summary>
    public static string? AddToBlockedReason(Lumora.Gallery.ViewModels.GalleryItem item)
        => item.Missing ? "Die Datei fehlt — nur vorhandene Fotos lassen sich einer Serie hinzufügen."
            : item.IsMergeResult ? "Ein zusammengefügtes Ergebnis gehört nicht in eine Serie — es entsteht aus ihr."
            : item.IsVariant ? "Eine verbesserte Fassung gehört nicht in eine Serie — nur das Original."
            : null;

    public const string SearchSameSeries = "Gleiche Serie";

    /// <summary>Bedingung der „Suchen ▸ Gleiche Serie“-Treffer.</summary>
    public static string SameSeriesLabel(string name) => $"gleiche Serie wie {name}";

    /// <summary>Zustand im Flyout bzw. in „Es gilt“.</summary>
    public static string State(SeriesStateFilter state) => state switch
    {
        SeriesStateFilter.New => "neu",
        SeriesStateFilter.Open => "offen",
        SeriesStateFilter.All => "alle",
        SeriesStateFilter.Merged => "zusammengefügt",
        SeriesStateFilter.Dismissed => "verworfen",
        _ => string.Empty,
    };

    /// <summary>Chip: „Serien · 12 neu“ bzw. „Serien“.</summary>
    public static string Chip(int fresh) => fresh > 0 ? string.Create(De, $"Serien · {fresh:N0} neu") : "Serien";

    /// <summary>„Es gilt“: „Serien: Panoramen, offen“, „Serien: alle Arten, zusammengefügt“.</summary>
    public static string FilterCondition(IReadOnlyCollection<SeriesKind>? kinds, SeriesStateFilter state)
    {
        var what = kinds is null || kinds.Count == Kinds.Count
            ? "alle Arten"
            : kinds.Count == 0 ? "keine Art"
            : string.Join(", ", Kinds.Where(kinds.Contains).Select(KindPlural));
        return $"Serien: {what}, {State(state)}";
    }

    public const string OneTileCondition = "eine Kachel je Serie";

    /// <summary>Stand der Erkennung für Flyout und Einstellungen.</summary>
    public static string Detection(SeriesIndexStatusText status) => status switch
    {
        { IsRunning: true, Total: > 0 } s => string.Create(De, $"Erkennung läuft · {Math.Clamp(100.0 * s.Done / s.Total, 0, 100):0} %"),
        { IsRunning: true } => "Erkennung läuft",
        { Message: { Length: > 0 } m } => "Erkennung " + m,
        _ => "Erkennung aktuell",
    };

    /// <summary>„3 Ordner nur in OneDrive — nur mit Katalogdaten erkannt, nichts heruntergeladen“.</summary>
    public static string NotLocal(int folders) => folders <= 0 ? string.Empty
        : string.Create(De, $"{folders:N0} {(folders == 1 ? "Ordner" : "Ordner")} nur in OneDrive bzw. nicht erreichbar — nur mit Katalogdaten erkannt, nichts heruntergeladen");

    /// <summary>Stapel-Knopf im Flyout: „Alle 108 sichtbaren zusammenfügen…“.</summary>
    public static string BatchAll(int count) => count switch
    {
        <= 0 => "Keine sichtbare Serie zum Zusammenfügen",
        1 => "Die sichtbare Serie zusammenfügen…",
        _ => string.Create(De, $"Alle {count:N0} sichtbaren zusammenfügen…"),
    };

    /// <summary>Aktionsleiste bei gewählten Serien-Kacheln: „3 Serien zusammenfügen…“.</summary>
    public static string BatchSelection(int count) => count == 1 ? "1 Serie zusammenfügen…" : string.Create(De, $"{count:N0} Serien zusammenfügen…");

    /// <summary>Platzhalter-Hinweis der Serien-Leiste (Mockup 28 Ansicht 16): nie ein Download ohne Rückfrage.</summary>
    public static string OnlineOnlyHint(int onlineOnly, int total)
        => string.Create(De, $"{onlineOnly:N0} von {total:N0} Fotos liegen nur in OneDrive. Lumora lädt nichts von selbst herunter — beim Zusammenfügen fragt das Fenster vorher („Herunterladen und fortfahren“ oder „Ohne diese Fotos“).");

    /// <summary>Hinweis „Serie anpassen“.</summary>
    public const string AdjustHint = "Serie anpassen: ausgewählte Fotos herausnehmen bzw. wieder aufnehmen. Fotos von außerhalb: auswählen › Rechtsklick › Bearbeiten › Zur Serie hinzufügen ▸. Bleibt beim erneuten Erkennen gemerkt.";
}

/// <summary>Stand der Erkennung als schlanker Wert für <see cref="SeriesTexts.Detection"/> (Tests ohne Dienste).</summary>
public sealed record SeriesIndexStatusText(bool IsRunning, int Done, int Total, string? Message)
{
    public static SeriesIndexStatusText From(Lumora.Services.Messaging.SeriesIndexStatus s) => new(s.IsRunning, s.Done, s.Total, s.Message);
}
