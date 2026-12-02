using System.Globalization;
using Lumora.Domain.Enums;
using Lumora.Imaging.Protocol;

namespace Lumora.Imaging.Merge;

/// <summary>Texte zu Codes des Hilfsprozesses (Schritte, Hinweise, Prüfung, Fehler) — der Hilfsprozess kennt keine Oberfläche.</summary>
public static class MergeTexts
{
    public static string Step(WorkerStep step) => step switch
    {
        WorkerStep.Load => "Fotos lesen",
        WorkerStep.Features => "Merkmale suchen",
        WorkerStep.Match => "Fotos abgleichen",
        WorkerStep.Bundle => "Ausrichten",
        WorkerStep.Exposure => "Belichtung ausgleichen",
        WorkerStep.Seams => "Nähte suchen",
        WorkerStep.Deghost => "Nähte angleichen",
        WorkerStep.Warp => "Verzerren",
        WorkerStep.Blend => "Überblenden",
        WorkerStep.Finish => "Zuschneiden",
        WorkerStep.Write => "Speichern",
        _ => "Rechnen",
    };

    public static string Method(MergeMethod method) => method switch
    {
        MergeMethod.Panorama => "Panorama",
        MergeMethod.ExposureFusion => "Belichtungsreihe (HDR)",
        MergeMethod.Denoise => "Entrauschen / mehr Details",
        MergeMethod.RemovePeople => "Leute entfernen",
        MergeMethod.LongExposure => "Langzeitbelichtung",
        MergeMethod.FocusStack => "Fokus-Stapel",
        MergeMethod.GroupShot => "Bestes Gruppenfoto",
        MergeMethod.HdrPanorama => "HDR-Panorama",
        MergeMethod.Timelapse => "Zeitraffer",
        _ => method.ToString(),
    };

    public static string Projection(PanoramaProjection projection) => projection switch
    {
        PanoramaProjection.Spherical360 => "Kugel 360°",
        PanoramaProjection.Cylindrical => "Zylinder",
        PanoramaProjection.Perspective => "Perspektive",
        PanoramaProjection.Vertical => "Vertikal",
        PanoramaProjection.ShiftOnly => "Nur verschieben",
        _ => "Automatisch",
    };

    /// <summary>Grund der Prüfung vor dem Speichern als verständlicher Satz.</summary>
    public static MergeNote Problem(string code) => code switch
    {
        "residual" => new(code, "Die Fotos passen nicht genau genug zusammen (großer Restfehler beim Ausrichten)."),
        "tilted" => new(code, "Die Ausrichtung ist gekippt — überlappende Fotos wurden an falscher Stelle eingesetzt."),
        "crop-height" => new(code, "Nach dem Zuschnitt bliebe zu wenig Bildhöhe — die Kette ist wellig oder gekippt."),
        "crop-size" => new(code, "Nach dem Zuschnitt bliebe nur ein kleiner Teil des Panoramas — die Kette ist gekippt."),
        "seams" => new(code, "Die Nähte passen nicht zusammen."),
        "images-dropped" => new(code, "Zu viele Fotos überlappen nicht und konnten nicht eingebunden werden."),
        "images-unplaced" => new(code, "Zu viele Fotos ließen sich nicht sicher einsetzen (zu wenig Merkmale, etwa nur Himmel, oder widersprüchlich)."),
        "misplaced" => new(code, "Einzelne Fotos sitzen an falscher Stelle — überlappende Fotos passen dort nicht zusammen, Nähte wären versetzt oder doppelt."),
        _ => new(code, "Das Ergebnis hat die Prüfung nicht bestanden."),
    };

    /// <summary>Hinweis-Code des Hilfsprozesses als Text; null für rein technische Codes.</summary>
    public static MergeNote? Note(string code, int fullWidth = 0, int fullHeight = 0, double scale = 1, long fullPeakBytes = 0)
    {
        var name = code.Split(':')[0];
        var value = code.Contains(':', StringComparison.Ordinal) ? code[(code.IndexOf(':') + 1)..] : string.Empty;
        return name switch
        {
            "dropped" => new(code, $"{value} Foto(s) überlappen nicht und wurden nicht eingebunden."),
            "gimbal" => new(code, "Gimbal-Winkel der Drohne dienten als Startwerte."),
            "gimbal-rescued" => new(code, $"{value} Foto(s) ohne Treffer wurden über die Gimbal-Winkel eingesetzt."),
            "focal-estimated" => new(code, "Keine Brennweite im EXIF — aus den Überlappungen geschätzt."),
            "retried" => new(code, "Die Ausrichtung wurde mit einem anderen Startwert wiederholt."),
            "photometric" => new(code, "Belichtung, Weißabgleich und Vignettierung je Foto ausgeglichen."),
            "sphere-not-closed" => new(code, "Die Fotos decken keine ganze Kugel ab — 2 : 1 nicht möglich, Horizontstreifen gerechnet."),
            "unplaced" => new(code, $"{value} Foto(s) ließen sich nicht sicher einsetzen (zu wenig Merkmale, etwa nur Himmel, oder widersprüchlich) und wurden ausgelassen."),
            "cylinder-clipped" => new(code, "Zylinder: Höhe auf ±55° begrenzt, darüber würde das Bild stark gestreckt — für mehr Höhe „Kugel 360°“ wählen."),
            "suggest" => SuggestReason(code, value),
            "shift-unavailable" => new(code, "„Nur verschieben“ ließ sich nicht bestimmen — als Perspektive gerechnet."),
            "size-reduced" when value == "memory" => new(code, ReducedText("der Arbeitsspeicher reicht dafür nicht", fullWidth, fullHeight, scale, fullPeakBytes)),
            "size-reduced" when value == "jpeg-edge" => new(code, ReducedText($"eine Kante wäre länger als {WorkerLimits.MaxJpegEdge:N0} px (JPEG-Grenze)", fullWidth, fullHeight, scale, 0)),
            "size-reduced" when value == "tiff-edge" => new(code, ReducedText($"eine Kante wäre länger als {WorkerLimits.MaxTiffEdge:N0} px (TIFF-Grenze)", fullWidth, fullHeight, scale, 0)),
            "size-reduced" when value == "tiff-size" => new(code, ReducedText("das TIFF würde größer als 4 GB (Grenze des Formats)", fullWidth, fullHeight, scale, 0)),
            "fill" when value.StartsWith("external:", StringComparison.Ordinal) => new(code, "Lücken mit dem KI-Modell aus „Foto verbessern“ gefüllt (LaMa)."),
            "hugin" => new(code, "Mit Hugin gerechnet (eigenes Programm); Zuschnitt, Farbe und Prüfung wie in Lumora."),
            "hugin-celeste" => new(code, "Hugin hat Wolken vor der Merkmalssuche ausgeblendet (Celeste)."),
            _ => null,
        };
    }

    /// <summary>„Warum dieser Vorschlag“: Begründung der Ausrichtung als Satz (Code aus dem Hilfsprozess, 0.5.50); null für Gimbal.</summary>
    private static MergeNote? SuggestReason(string code, string value)
    {
        var parts = value.Split(':');
        var number = parts.Length > 1 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
        var text = parts[0] switch
        {
            "full-turn" when number >= 2 => string.Create(De, $"volle Drehung (360°) in {RowsText(number)} — deshalb Kugel 360°"),
            "full-turn" => "volle Drehung (360°), weit nach oben bzw. unten — deshalb Kugel 360°",
            "full-turn-flat" => "volle Drehung (360°) in einer flachen Reihe — Zylinder genügt",
            "wide" => string.Create(De, $"Schwenk über ≈ {number}° — deshalb Zylinder"),
            "vertical" => "senkrechter Schwenk — deshalb Vertikal",
            "narrow" => "kleiner Bildwinkel — deshalb Perspektive",
            "scan" => "ohne Kamera im EXIF und flach — deshalb Nur verschieben",
            _ => null,
        };
        return text is null ? null : new MergeNote(code, text);
    }

    private static string RowsText(int rows) => rows switch
    {
        2 => "zwei Reihen",
        3 => "drei Reihen",
        4 => "vier Reihen",
        _ => string.Create(De, $"{rows} Reihen"),
    };

    private static string ReducedText(string reason, int w, int h, double scale, long peak)
    {
        var full = w > 0 && h > 0 ? string.Create(CultureInfo.GetCultureInfo("de-DE"), $"{w:N0} × {h:N0} px") : "volle Auflösung";
        var mem = peak > 0 ? string.Create(CultureInfo.GetCultureInfo("de-DE"), $" (≈ {peak / 1e9:0.0} GB)") : string.Empty;
        return string.Create(CultureInfo.GetCultureInfo("de-DE"), $"Größte passende Größe: {Math.Round(scale * 100):0} % — volle Auflösung {full}{mem} geht nicht, weil {reason}.");
    }

    // ------------------------------------------------------------------ Oberfläche (Stufe 1 Teil B)

    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    /// <summary>Menü und Aktionsleiste (Abnahme Nr. 10: ohne Leerzeichen vor „…“): „Zusammenfügen…“ bzw. „5 Fotos zusammenfügen…“.</summary>
    public static string MenuHeader(int count) => count <= 1 ? "Zusammenfügen…" : string.Create(De, $"{count:N0} Fotos zusammenfügen…");

    public const string MenuToolTip = "Panorama aus überlappenden Fotos — als neue Datei, die Einzelbilder bleiben unverändert";

    public const string BlockedMixedLibraries = "Fotos aus verschiedenen Bibliotheken lassen sich nicht zusammenfügen.";

    public const string BlockedNoPhotos = "Nur Fotos lassen sich zusammenfügen — keine Videos, Archiv-Einträge oder fehlenden Dateien.";

    public const string BlockedBusy = "Ein Zusammenfügen wird gerade gespeichert — bitte warten, bis es fertig ist.";

    /// <summary>Mehr Fotos gewählt, als ein Panorama aufnimmt (Menü und Aktionsleiste gesperrt, 0.5.48).</summary>
    public static string BlockedTooMany => $"Panorama: höchstens {MergeLimits.MaxPanoramaSources} Fotos — bitte weniger auswählen.";

    /// <summary>Ergebnis-Marke der Galerie: „Panorama · aus 26 Fotos“.</summary>
    public static string ResultMark(MergeMethod method, int sourceCount) => string.Create(De, $"{Method(method)} · aus {sourceCount:N0} Fotos");

    /// <summary>Kennzeichnung des Ergebnisses: „aus 26 Fotos zusammengefügt“.</summary>
    public static string MadeFrom(int sourceCount) => string.Create(De, $"aus {sourceCount:N0} Fotos zusammengefügt");

    /// <summary>Lightbox-Zeile: „Zusammengefügt aus 26 Fotos · Panorama, Kugel 360°“.</summary>
    public static string LightboxRow(MergeMethod method, PanoramaProjection? projection, int sourceCount)
        => string.Create(De, $"Zusammengefügt aus {sourceCount:N0} Fotos · {Method(method)}") + (projection is { } p and not PanoramaProjection.Auto ? ", " + Projection(p) : string.Empty);

    /// <summary>Marke einer Quelle im Filmstreifen (leer = lesbar).</summary>
    public static string SourceState(MergeSourceState state) => state switch
    {
        MergeSourceState.Video => "Video",
        MergeSourceState.Archive => "Archiv",
        MergeSourceState.Missing => "fehlt",
        MergeSourceState.OnlineOnly => "nur OneDrive",
        MergeSourceState.Offline => "Laufwerk offline",
        MergeSourceState.Raw => "RAW nicht lesbar",
        MergeSourceState.Unsupported => "Format nicht lesbar",
        _ => string.Empty,
    };

    public const string NotIncluded = "nicht eingebunden";

    /// <summary>Unterzeile der Aufnahmeart-Kacheln (Mockup 28, Ansicht 5).</summary>
    public static string ProjectionHint(PanoramaProjection projection) => projection switch
    {
        PanoramaProjection.Spherical360 => "360° · Streifen oder 2 : 1",
        PanoramaProjection.Cylindrical => "Schwenk bis ≈ 180° und mehr",
        PanoramaProjection.Perspective => "wenige Bilder · Weitwinkel 3 × 3",
        PanoramaProjection.Vertical => "senkrechter Schwenk",
        PanoramaProjection.ShiftOnly => "Scans, flache Vorlagen",
        _ => "übernimmt den Vorschlag",
    };

    public static string Crop(MergeCrop crop) => crop switch
    {
        MergeCrop.Fill => "Lücken füllen",
        MergeCrop.None => "Ungeschnitten",
        _ => "Gerade Kanten",
    };

    public static string SphereForm(MergeSphereForm form) => form == MergeSphereForm.Full ? "2 : 1 (Rundum-Bild)" : "Horizontstreifen";

    // ------------------------------------------------------------------ Stufe 3 Teil B: Quelle, Format, Größe

    /// <summary>Wahl der Quelle (Fenster, Einstellungen): „Automatisch“, „JPEG“, „RAW“.</summary>
    public static string SourceChoice(MergeSourceChoice choice) => choice switch
    {
        MergeSourceChoice.Jpeg => "JPEG",
        MergeSourceChoice.Raw => "RAW",
        _ => "Automatisch",
    };

    /// <summary>Unterzeile der Quellen-Wahl.</summary>
    public static string SourceChoiceHint(MergeSourceChoice choice) => choice switch
    {
        MergeSourceChoice.Jpeg => "die JPEG-Fassungen — wie die Kamera sie entwickelt hat",
        MergeSourceChoice.Raw => "die RAW-Fassungen — DNG mit eigener 16-bit-Entwicklung",
        _ => "RAW, wenn alle Fotos ein unterstütztes DNG haben, sonst JPEG",
    };

    /// <summary>Format des Ergebnisses: „JPEG“ bzw. „TIFF 16 bit“.</summary>
    public static string Format(MergeOutputFormat format) => format == MergeOutputFormat.Tiff16 ? "TIFF 16 bit" : "JPEG";

    /// <summary>Format samt Bittiefe der Datei: „JPEG · 8 bit“ bzw. „TIFF · 16 bit“.</summary>
    public static string FormatWithBits(MergeOutputFormat format) => format == MergeOutputFormat.Tiff16 ? "TIFF · 16 bit" : "JPEG · 8 bit";

    /// <summary>Unterzeile der Format-Wahl.</summary>
    public static string FormatHint(MergeOutputFormat format) => format == MergeOutputFormat.Tiff16
        ? "unkomprimiert, sRGB-Profil — volle Genauigkeit der RAW-Entwicklung, etwa 20-mal größer"
        : "Qualität aus den Einstellungen (Standard 92) — klein, überall lesbar";

    /// <summary>Größe: „Volle Auflösung“, „16K“, „8K“.</summary>
    public static string Size(MergeSize size) => size switch
    {
        MergeSize.K16 => "16K",
        MergeSize.K8 => "8K",
        _ => "Volle Auflösung",
    };

    /// <summary>Unterzeile der Größe ohne Vorschau (Einstellungen, Stapel).</summary>
    public static string SizeHint(MergeSize size) => size switch
    {
        MergeSize.K16 => string.Create(De, $"lange Kante höchstens {MergeLimits.K16Edge:N0} px"),
        MergeSize.K8 => string.Create(De, $"lange Kante höchstens {MergeLimits.K8Edge:N0} px"),
        _ => "so groß, wie die Fotos es hergeben (Standard)",
    };

    /// <summary>Leseweg einer Quelle: „DNG · eigene 16-bit-Entwicklung“, „Raw-Bilderweiterung · 8 bit“, „JPEG“.</summary>
    public static string Decode(MergeSourceDecode decode) => decode switch
    {
        MergeSourceDecode.Dng16 => "DNG · eigene 16-bit-Entwicklung",
        MergeSourceDecode.RawCodec8 => "Raw-Bilderweiterung · 8 bit",
        _ => "JPEG",
    };

    /// <summary>
    /// Warum ein DNG nicht selbst entwickelt wird (Code aus <c>DngHeader.Unsupported</c> bzw. „raw-format“) als kurzer Satzteil —
    /// „verlustfrei JPEG-komprimiert“, „anderes Rohformat“.
    /// </summary>
    public static string RawReason(string? code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return "Variante wird nicht unterstützt";
        }

        var name = code.Split(':')[0];
        var value = code.Contains(':', StringComparison.Ordinal) ? code[(code.IndexOf(':') + 1)..] : string.Empty;
        return name switch
        {
            "compression" when value == "7" => "verlustfrei JPEG-komprimiert (Handy, Adobe-Konverter)",
            "compression" when value == "34892" => "verlustbehaftet komprimiert",
            "compression" => "komprimiert (Verfahren " + value + ")",
            "linear-raw" => "schon entmosaikt (Linear-DNG)",
            "bits" => "gepackte " + value + "-bit-Daten",
            "cfa" => "Farbmuster nicht 2 × 2",
            "planar" => "Farben in getrennten Ebenen",
            "no-color" => "ohne Farbmatrix",
            "no-white" => "ohne Weißpunkt",
            "no-raw" => "ohne Rohbild",
            "header" => "Kopf nicht lesbar",
            "raw-format" => "anderes Rohformat (kein DNG)",
            "missing" => "Datei fehlt",
            _ => "Variante wird nicht unterstützt",
        };
    }

    /// <summary>Lightbox und Fertig-Ansicht: Quelle des Ergebnisses aus dem Rezept („RAW · 26 DNG, eigene 16-bit-Entwicklung“, „JPEG“).</summary>
    public static string ResultSource(MergeRecipe? recipe)
    {
        if (recipe is null)
        {
            return "JPEG";
        }

        if (recipe.RawSources > 0)
        {
            var de = De;
            // Rezepte aus 0.5.57 vor DngSources: mit Entwicklung zählen alle RAW als DNG
            var dng = recipe.DngSources > 0 || recipe.Development is null ? recipe.DngSources : recipe.RawSources;
            var codec = recipe.RawSources - dng;
            static string Photos(int n) => n == 1 ? "Foto" : "Fotos";
            return codec == 0 ? string.Create(de, $"RAW · {dng:N0} {Photos(dng)} als DNG, eigene 16-bit-Entwicklung")
                : dng == 0 ? string.Create(de, $"RAW · {codec:N0} {Photos(codec)} über die Raw-Bilderweiterung (8 bit)")
                : string.Create(de, $"RAW · {dng:N0} DNG mit eigener 16-bit-Entwicklung, {codec:N0} über die Raw-Bilderweiterung (8 bit)");
        }

        return recipe.Development is not null ? "RAW (DNG, eigene 16-bit-Entwicklung)" : "JPEG";
    }

    /// <summary>Format und Bit des Ergebnisses aus dem Rezept: „TIFF · 16 bit“, „JPEG · 8 bit (gerechnet mit 16 bit)“.</summary>
    public static string ResultFormat(MergeRecipe? recipe)
    {
        var format = recipe?.Format ?? MergeOutputFormat.Jpeg;
        var chain = recipe is null ? 8 : recipe.Bits > 0 ? recipe.Bits : recipe.Development is not null ? 16 : 8;
        return FormatWithBits(format) + (format == MergeOutputFormat.Jpeg && chain == 16 ? " (gerechnet mit 16 bit)" : string.Empty)
               + (format == MergeOutputFormat.Tiff16 && chain == 8 ? " (gerechnet mit 8 bit)" : string.Empty);
    }

    /// <summary>„Mit Hugin rechnen“ (Abnahme Nr. 2, Stufe 3 Teil C): Wahl im Fenster.</summary>
    public const string HuginChoice = "Mit Hugin rechnen";

    /// <summary>Eigene Kette im Fenster und in der Fertig-Ansicht.</summary>
    public const string LumoraTool = "Lumora (eigene Kette)";

    /// <summary>Hugin fehlt: Verweis auf Modelle &amp; Daten.</summary>
    public const string HuginNotInstalled = "Hugin ist nicht geladen — unter Einstellungen › Modelle & Daten „Hugin (Panorama-Programm)“ laden.";

    /// <summary>Hugin unvollständig bzw. defekt.</summary>
    public static string HuginBroken(string? detail)
        => "Hugin ist unvollständig" + (string.IsNullOrWhiteSpace(detail) ? string.Empty : " (" + detail.TrimEnd('.') + ")") + " — unter Einstellungen › Modelle & Daten neu laden.";

    /// <summary>Der Hugin-Ordner hat Zeichen, die die Werkzeuge nicht verarbeiten.</summary>
    public const string HuginPathUnsupported = "Der Ordner von Hugin enthält Zeichen, die die Hugin-Werkzeuge nicht verarbeiten (z. B. Emojis), und hat keinen kurzen Namen.";

    /// <summary>Der Temp-Ordner des Katalogs hat Zeichen, die die Werkzeuge nicht verarbeiten.</summary>
    public const string HuginTempUnsupported = "Der Temp-Ordner dieses Katalogs enthält Zeichen, die die Hugin-Werkzeuge nicht verarbeiten (z. B. Emojis), und hat keinen kurzen Namen.";

    /// <summary>Hugin in der versteckten Bibliothek gesperrt.</summary>
    public const string HuginHidden = "In der versteckten Bibliothek rechnet nur die eigene Kette.";

    /// <summary>„Nur verschieben“ gibt es mit Hugin nicht.</summary>
    public const string HuginNoShiftOnly = "„Nur verschieben“ (flache Vorlagen, Scans) rechnet nur die eigene Kette — Hugin rechnet mit Kamera-Drehungen.";

    /// <summary>Name des Werkzeugs für Fertig-Ansicht und Lightbox („Hugin 2026.0.0“ bzw. „Lumora (eigene Kette)“).</summary>
    public static string ToolName(MergeTool tool, string? version)
        => tool == MergeTool.Hugin ? "Hugin" + (string.IsNullOrWhiteSpace(version) ? string.Empty : " " + version) : LumoraTool;

    /// <summary>Werkzeug aus dem Rezept (ältere Rezepte: eigene Kette).</summary>
    public static string ResultTool(MergeRecipe? recipe) => ToolName(recipe?.Tool ?? MergeTool.Lumora, recipe?.ToolVersion);

    /// <summary>Wo das Modell für „Lücken mit LaMa füllen“ geladen wird.</summary>
    public const string InpaintModelMissing = "Modell „Entfernen“ (LaMa) nicht geladen — unter Einstellungen › Modelle & Daten laden; bis dahin füllt OpenCV.";

    /// <summary>„Farbe kräftiger“: „aus“ bei 0, sonst Prozent (100 = Standard).</summary>
    public static string ColorBoost(int percent)
        => percent <= MergeLimits.ColorBoostOff ? "aus" : percent == MergeLimits.ColorBoostDefault ? "100 % (Standard)" : string.Create(De, $"{percent} %");

    public const string SearchSources = "Quellen";

    public const string SearchResult = "Zusammengefügtes Ergebnis";

    /// <summary>„Suchen ▸ Quellen“ als Bedingung.</summary>
    public static string SourcesLabel(string resultName) => $"Quellen von {resultName}";

    /// <summary>„Suchen ▸ Zusammengefügtes Ergebnis“ als Bedingung.</summary>
    public static string ResultsLabel(string sourceName) => $"zusammengefügt aus {sourceName}";

    /// <summary>Megapixel-Text („77 MP“).</summary>
    public static string Megapixels(int width, int height) => string.Create(De, $"{width * (double)height / 1e6:0} MP");

    /// <summary>Byte-Angabe („≈ 1,2 GB“, „≈ 48 MB“).</summary>
    public static string Bytes(long bytes)
        => bytes >= 1_000_000_000 ? string.Create(De, $"≈ {bytes / 1e9:0.0} GB") : string.Create(De, $"≈ {Math.Max(1, bytes / 1_000_000):N0} MB");

    /// <summary>Dauer („≈ 45 s“, „≈ 3 min“).</summary>
    public static string Duration(TimeSpan d)
        => d.TotalSeconds < 90 ? string.Create(De, $"≈ {Math.Max(1, Math.Round(d.TotalSeconds)):0} s") : string.Create(De, $"≈ {Math.Round(d.TotalMinutes):0} min");

    /// <summary>Fehler des Hilfsprozesses als verständlicher Satz.</summary>
    public static string Error(WorkerErrorCode? code, string? detail) => code switch
    {
        WorkerErrorCode.SourceUnreadable => "Ein Foto ließ sich nicht lesen (fehlt, gesperrt oder Format ohne Decoder).",
        WorkerErrorCode.NotEnoughOverlap => "Die Fotos überlappen nicht genug — mindestens zwei müssen gemeinsame Bildteile haben (15–70 %).",
        WorkerErrorCode.CheckFailed => "Das Ergebnis hat die Prüfung nicht bestanden.",
        WorkerErrorCode.OutOfMemory => "Zu wenig Arbeitsspeicher — andere Programme schließen oder eine kleinere Größe wählen.",
        WorkerErrorCode.Canceled => "Abgebrochen.",
        WorkerErrorCode.WriteFailed => "Das Ergebnis ließ sich nicht schreiben.",
        WorkerErrorCode.OpenCv => "Die Bildbearbeitung (OpenCV) hat einen Fehler gemeldet.",
        WorkerErrorCode.BadRequest => detail ?? "Die Berechnung passt nicht zur Auswahl.",
        _ => "Die Berechnung ist fehlgeschlagen.",
    };
}
