using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Lumora.Services.Database;

namespace Lumora.Imaging.Merge;

/// <summary>Lese-/Schreibzugriff auf Einstellungen › Zusammenfügen (Teil Ergebnis).</summary>
public interface IMergeSettingsStore
{
    Task<MergeSettings> LoadAsync(CancellationToken ct = default);

    Task SaveAsync(MergeSettings settings, CancellationToken ct = default);

    /// <summary>Merkt die zuletzt gewählte Form der Kugel (Vorauswahl beim nächsten Mal, Abnahme Nr. 4).</summary>
    Task RememberSphereFormAsync(MergeSphereForm form, CancellationToken ct = default);

    /// <summary>Merkt die zuletzt gewählte Farbverstärkung in Prozent (0–150; Vorauswahl beim nächsten Mal).</summary>
    Task RememberColorBoostAsync(int percent, CancellationToken ct = default);

    /// <summary>Merkt Quelle, Format und Größe (Stufe 3; null = unverändert) — ohne die übrigen Einstellungen anzufassen.</summary>
    Task RememberChoicesAsync(MergeSourceChoice? source, MergeOutputFormat? format, MergeSize? size, CancellationToken ct = default)
        => Task.CompletedTask;

    /// <summary>Merkt das Werkzeug (Stufe 3 Teil C: Lumora bzw. Hugin; Vorauswahl für Fenster und Stapel) — nur diesen Schlüssel.</summary>
    Task RememberToolAsync(MergeTool tool, CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>
/// Settings-Tabelle des Katalogs (je Sitzung, also auch in der versteckten Bibliothek getrennt): <c>merge.panorama.sphereForm</c>
/// (<c>Band</c> | <c>Full</c>, beim ersten Mal Band), <c>merge.location</c>, <c>merge.subfolder</c>, <c>merge.suffix.panorama</c>,
/// <c>merge.jpegQuality</c>, <c>merge.copyTags</c>, <c>merge.copyRating</c>, <c>merge.droneOneUp</c>, <c>merge.colorBoost</c> (Prozent 0–150,
/// beim ersten Mal 100); Stufe 3: <c>merge.source</c> (<c>Auto</c> | <c>Jpeg</c> | <c>Raw</c>, Standard Auto), <c>merge.format</c>
/// (<c>Jpeg</c> | <c>Tiff16</c>, Standard Jpeg), <c>merge.size</c> (<c>Full</c> | <c>K16</c> | <c>K8</c>, Standard Full — Abnahme Nr. 11);
/// Stufe 3 Teil C: <c>merge.tool</c> (<c>Lumora</c> | <c>Hugin</c>, Standard Lumora).
/// </summary>
public sealed class MergeSettingsStore(ILibraryContextFactory factory) : IMergeSettingsStore
{
    public const string SphereFormKey = "merge.panorama.sphereForm";
    public const string LocationKey = "merge.location";
    public const string SubfolderKey = "merge.subfolder";
    public const string PanoramaSuffixKey = "merge.suffix.panorama";
    public const string JpegQualityKey = "merge.jpegQuality";
    public const string CopyTagsKey = "merge.copyTags";
    public const string CopyRatingKey = "merge.copyRating";
    public const string DroneOneUpKey = "merge.droneOneUp";
    public const string ColorBoostKey = "merge.colorBoost";
    public const string SourceKey = "merge.source";
    public const string FormatKey = "merge.format";
    public const string SizeKey = "merge.size";
    public const string ToolKey = "merge.tool";

    private static readonly string[] Keys = [SphereFormKey, LocationKey, SubfolderKey, PanoramaSuffixKey, JpegQualityKey, CopyTagsKey, CopyRatingKey, DroneOneUpKey, ColorBoostKey, SourceKey, FormatKey, SizeKey, ToolKey];

    public async Task<MergeSettings> LoadAsync(CancellationToken ct = default)
    {
        await using var ctx = factory.Create();
        var rows = await ctx.Settings.AsNoTracking().Where(s => Keys.Contains(s.Key)).ToDictionaryAsync(s => s.Key, s => s.Value, ct).ConfigureAwait(false);
        var d = MergeSettings.Default;
        return new MergeSettings(
            ReadEnum(rows, SphereFormKey, d.SphereForm),
            ReadEnum(rows, LocationKey, d.Location),
            NonEmpty(rows, SubfolderKey) ?? d.SubfolderName,
            NonEmpty(rows, PanoramaSuffixKey) ?? d.PanoramaSuffix,
            rows.TryGetValue(JpegQualityKey, out var q) && int.TryParse(q, NumberStyles.Integer, CultureInfo.InvariantCulture, out var quality) ? Math.Clamp(quality, 50, 100) : d.JpegQuality,
            ReadBool(rows, CopyTagsKey, d.CopyCommonTags),
            ReadBool(rows, CopyRatingKey, d.CopyRating),
            ReadBool(rows, DroneOneUpKey, d.DroneFolderOneUp),
            rows.TryGetValue(ColorBoostKey, out var c) && int.TryParse(c, NumberStyles.Integer, CultureInfo.InvariantCulture, out var boost) ? ClampBoost(boost) : d.ColorBoost,
            ReadEnum(rows, SourceKey, d.Source),
            ReadEnum(rows, FormatKey, d.Format),
            ReadEnum(rows, SizeKey, d.Size),
            ReadEnum(rows, ToolKey, d.Tool));
    }

    public async Task SaveAsync(MergeSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await using var ctx = factory.Create();
        await using var tx = await ctx.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await UpsertAsync(ctx, SphereFormKey, settings.SphereForm.ToString(), ct).ConfigureAwait(false);
        await UpsertAsync(ctx, LocationKey, settings.Location.ToString(), ct).ConfigureAwait(false);
        await UpsertAsync(ctx, SubfolderKey, MergeNaming.CleanFolderName(settings.SubfolderName), ct).ConfigureAwait(false);
        await UpsertAsync(ctx, PanoramaSuffixKey, MergeNaming.CleanSuffix(settings.PanoramaSuffix), ct).ConfigureAwait(false);
        await UpsertAsync(ctx, JpegQualityKey, Math.Clamp(settings.JpegQuality, 50, 100).ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        await UpsertAsync(ctx, CopyTagsKey, settings.CopyCommonTags ? "true" : "false", ct).ConfigureAwait(false);
        await UpsertAsync(ctx, CopyRatingKey, settings.CopyRating ? "true" : "false", ct).ConfigureAwait(false);
        await UpsertAsync(ctx, DroneOneUpKey, settings.DroneFolderOneUp ? "true" : "false", ct).ConfigureAwait(false);
        await UpsertAsync(ctx, ColorBoostKey, ClampBoost(settings.ColorBoost).ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        await UpsertAsync(ctx, SourceKey, settings.Source.ToString(), ct).ConfigureAwait(false);
        await UpsertAsync(ctx, FormatKey, settings.Format.ToString(), ct).ConfigureAwait(false);
        await UpsertAsync(ctx, SizeKey, settings.Size.ToString(), ct).ConfigureAwait(false);
        await UpsertAsync(ctx, ToolKey, settings.Tool.ToString(), ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task RememberToolAsync(MergeTool tool, CancellationToken ct = default)
    {
        await using var ctx = factory.Create();
        await UpsertAsync(ctx, ToolKey, tool.ToString(), ct).ConfigureAwait(false);
    }

    public async Task RememberChoicesAsync(MergeSourceChoice? source, MergeOutputFormat? format, MergeSize? size, CancellationToken ct = default)
    {
        if (source is null && format is null && size is null)
        {
            return;
        }

        await using var ctx = factory.Create();
        if (source is { } s)
        {
            await UpsertAsync(ctx, SourceKey, s.ToString(), ct).ConfigureAwait(false);
        }

        if (format is { } f)
        {
            await UpsertAsync(ctx, FormatKey, f.ToString(), ct).ConfigureAwait(false);
        }

        if (size is { } z)
        {
            await UpsertAsync(ctx, SizeKey, z.ToString(), ct).ConfigureAwait(false);
        }
    }

    public async Task RememberSphereFormAsync(MergeSphereForm form, CancellationToken ct = default)
    {
        await using var ctx = factory.Create();
        await UpsertAsync(ctx, SphereFormKey, form.ToString(), ct).ConfigureAwait(false);
    }

    public async Task RememberColorBoostAsync(int percent, CancellationToken ct = default)
    {
        await using var ctx = factory.Create();
        await UpsertAsync(ctx, ColorBoostKey, ClampBoost(percent).ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
    }

    private static int ClampBoost(int percent) => Math.Clamp(percent, MergeLimits.ColorBoostOff, MergeLimits.ColorBoostMax);

    private static T ReadEnum<T>(Dictionary<string, string?> rows, string key, T fallback)
        where T : struct, Enum
        => rows.TryGetValue(key, out var text) && Enum.TryParse<T>(text, out var value) && Enum.IsDefined(value) ? value : fallback;

    private static string? NonEmpty(Dictionary<string, string?> rows, string key)
        => rows.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static bool ReadBool(Dictionary<string, string?> rows, string key, bool fallback)
        => rows.TryGetValue(key, out var text) && bool.TryParse(text, out var value) ? value : fallback;

    /// <summary>
    /// Ein Schlüssel in einem Befehl (INSERT … ON CONFLICT): zwei gleichzeitige Speichervorgänge — Fenster und Einstellungen,
    /// zwei schnelle Änderungen — scheitern sonst mit „UNIQUE constraint failed: Settings.Key“ (Rauchtest 0.5.48).
    /// </summary>
    private static Task<int> UpsertAsync(Lumora.Data.LibraryContext ctx, string key, string value, CancellationToken ct)
        => ctx.Database.ExecuteSqlAsync($"INSERT INTO Settings (Key, Value) VALUES ({key}, {value}) ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;", ct);
}

/// <summary>Zielname und Zielordner des Ergebnisses (ADR-0078 Punkt 10): <c>&lt;erstes Bild&gt;_panorama.jpg</c> neben dem ersten Einzelbild.</summary>
public static partial class MergeNaming
{
    /// <summary>Gewünschter Zielpfad (Nummerierung bei belegtem Namen macht die Datei-Operation); <paramref name="extension"/> „.jpg“ bzw. „.tif“.</summary>
    public static string TargetPath(string firstFolder, string firstName, MergeSettings settings, string extension = ".jpg")
    {
        ArgumentNullException.ThrowIfNull(settings);
        var folder = firstFolder;
        if (settings.DroneFolderOneUp && DjiPanoramaFolder().IsMatch(Path.GetFileName(firstFolder.TrimEnd('\\', '/'))) && Path.GetDirectoryName(firstFolder) is { Length: > 0 } parent)
        {
            folder = parent;
        }

        if (settings.Location == MergeSaveLocation.Subfolder)
        {
            folder = Path.Combine(folder, CleanFolderName(settings.SubfolderName));
        }

        return Path.Combine(folder, Path.GetFileNameWithoutExtension(firstName) + CleanSuffix(settings.PanoramaSuffix) + extension);
    }

    /// <summary>Unterordner-Name ohne Pfadteile und ungültige Zeichen (leer → „zusammengefügt“).</summary>
    public static string CleanFolderName(string? name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string((name ?? string.Empty).Where(c => !invalid.Contains(c)).ToArray()).Trim().Trim('.');
        return clean.Length == 0 ? MergeSettings.DefaultSubfolder : clean;
    }

    /// <summary>Namenszusatz ohne ungültige Zeichen (leer → „_panorama“, sonst würde das erste Einzelbild „getroffen“).</summary>
    public static string CleanSuffix(string? suffix)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string((suffix ?? string.Empty).Where(c => !invalid.Contains(c)).ToArray()).Trim().TrimEnd('.');
        return clean.Length == 0 ? MergeSettings.DefaultPanoramaSuffix : clean;
    }

    /// <summary>DJI-Panorama-Ordner (z. B. „100_0822“, ADR-0078 Punkt 4).</summary>
    [GeneratedRegex(@"^\d{3}_\d{4}$")]
    private static partial Regex DjiPanoramaFolder();
}
