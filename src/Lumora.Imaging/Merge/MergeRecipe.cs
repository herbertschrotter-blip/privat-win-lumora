using System.Text.Json;
using System.Text.Json.Serialization;
using Lumora.Domain.Enums;
using Lumora.Imaging.Protocol;

namespace Lumora.Imaging.Merge;

/// <summary>
/// Eine Quelle im Rezept (FileId zum Zeitpunkt des Speicherns, Stelle = <c>SourceSpec.Index</c>, auf die sich
/// <c>CameraSpec.Source</c> und <c>Dropped</c> der Ausrichtung beziehen). Das Rezept führt alle gerechneten Quellen, auch
/// ausgelassene; der Katalog (<c>MergedPhotoSources</c>) nur die im Ergebnis verwendeten.
/// </summary>
public sealed record MergeRecipeSource(int FileId, int Position);

/// <summary>
/// Rezept eines Ergebnisses (ADR-0078 Punkt 5, <c>MergedPhotos.RecipeJson</c>): Verfahren, Optionen, gewählte Aufnahmeart,
/// Ausrichtung der Kameras und Maßstab — volle Auflösung, „Neu berechnen…“ und später der Stapel rechnen daraus, ohne neu
/// auszurichten. Enthält keine Pfade. <see cref="ColorBoost"/>: Farbverstärkung in Prozent (0 = aus, 100 = Standard, bis 150;
/// fehlt das Feld in einem älteren Rezept, gilt 100). Stufe 3: <see cref="Development"/> (gemeinsame Entwicklung der DNG-Quellen —
/// „Neu berechnen…“ liefert dieselbe Farbe), <see cref="Format"/> und <see cref="Size"/>; ältere Rezepte ohne diese Felder: JPEG, voll.
/// Stufe 3 Teil B: <see cref="RawSources"/> (als RAW gelesene Quellen, davon <see cref="DngSources"/> mit eigener 16-bit-Entwicklung) und
/// <see cref="Bits"/> (Genauigkeit der Rechenkette) für die
/// Lightbox-Info „Quelle“ und „Format“; fehlen sie (ältere Rezepte), gilt JPEG bzw. 16 bit nur mit <see cref="Development"/>.
/// Stufe 3 Teil C: <see cref="Tool"/> (null = eigene Kette) und <see cref="ToolVersion"/> („2026.0.0“ bei Hugin); die Ausrichtung steht dann
/// als Hugin-Projekt in <c>Alignment.Hugin</c>.
/// </summary>
public sealed record MergeRecipe(
    int Version,
    MergeMethod Method,
    MergeOptions Options,
    PanoramaProjection Projection,
    MergeSphereForm SphereForm,
    IReadOnlyList<MergeRecipeSource> Sources,
    AlignmentSpec Alignment,
    double Scale,
    string App,
    int ColorBoost = MergeLimits.ColorBoostDefault,
    RawDevelopSpec? Development = null,
    MergeOutputFormat Format = MergeOutputFormat.Jpeg,
    MergeSize Size = MergeSize.Full,
    int RawSources = 0,
    int Bits = 0,
    int DngSources = 0,
    MergeTool? Tool = null,
    string? ToolVersion = null)
{
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Json = CreateOptions();

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static MergeRecipe? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            // „{}“ (schon vorhandenes Ergebnis, Tools „extern“) bzw. ein Rumpf ohne Optionen ist kein Rezept (Nachtrag 0.5.54)
            return JsonSerializer.Deserialize<MergeRecipe>(json, Json) is { Options: not null, Sources: not null, Alignment: not null } recipe ? recipe : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
