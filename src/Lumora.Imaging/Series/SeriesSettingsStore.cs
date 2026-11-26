using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Lumora.Domain.Enums;
using Lumora.Services.Database;

namespace Lumora.Imaging.Series;

/// <summary>Lese-/Schreibzugriff auf Einstellungen › Zusammenfügen › Serien erkennen (ADR-0078 Punkt 17).</summary>
public interface ISeriesSettingsStore
{
    Task<SeriesSettings> LoadAsync(CancellationToken ct = default);

    Task SaveAsync(SeriesSettings settings, CancellationToken ct = default);
}

/// <summary>
/// Settings-Tabelle des Katalogs (je Sitzung, also auch in der versteckten Bibliothek getrennt): <c>series.enabled</c>,
/// <c>series.kinds</c> (Namen mit Komma, leer bzw. fehlend = alle, <c>none</c> = keine), <c>series.burstGap</c>, <c>series.panoramaGap</c> (Sekunden),
/// <c>series.minPhotos</c>, <c>series.showDismissed</c>, <c>series.collapseSources</c>, <c>series.stackBackgroundFrom</c>.
/// </summary>
public sealed class SeriesSettingsStore(ILibraryContextFactory factory) : ISeriesSettingsStore
{
    public const string EnabledKey = "series.enabled";
    public const string KindsKey = "series.kinds";
    public const string BurstGapKey = "series.burstGap";
    public const string PanoramaGapKey = "series.panoramaGap";
    public const string MinPhotosKey = "series.minPhotos";
    public const string ShowDismissedKey = "series.showDismissed";
    public const string CollapseSourcesKey = "series.collapseSources";
    public const string StackBackgroundFromKey = "series.stackBackgroundFrom";

    private static readonly string[] Keys = [EnabledKey, KindsKey, BurstGapKey, PanoramaGapKey, MinPhotosKey, ShowDismissedKey, CollapseSourcesKey, StackBackgroundFromKey];

    public async Task<SeriesSettings> LoadAsync(CancellationToken ct = default)
    {
        await using var ctx = factory.Create();
        var rows = await ctx.Settings.AsNoTracking().Where(s => Keys.Contains(s.Key)).ToDictionaryAsync(s => s.Key, s => s.Value, ct).ConfigureAwait(false);
        var d = SeriesSettings.Default;
        return new SeriesSettings(
            ReadBool(rows, EnabledKey, d.Enabled),
            ReadKinds(rows.GetValueOrDefault(KindsKey)),
            Math.Clamp(ReadDouble(rows, BurstGapKey, d.BurstGapSeconds), 0.5, 10),
            Math.Clamp(ReadDouble(rows, PanoramaGapKey, d.PanoramaGapSeconds), SeriesLimits.TightMinGapSeconds, 120),
            Math.Clamp(ReadInt(rows, MinPhotosKey, d.MinPhotos), 2, 50),
            ReadBool(rows, ShowDismissedKey, d.ShowDismissed),
            ReadBool(rows, CollapseSourcesKey, d.CollapseSources),
            Math.Clamp(ReadInt(rows, StackBackgroundFromKey, d.StackBackgroundFrom), 1, 1000));
    }

    public async Task SaveAsync(SeriesSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await using var ctx = factory.Create();
        await using var tx = await ctx.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await UpsertAsync(ctx, EnabledKey, settings.Enabled ? "true" : "false", ct).ConfigureAwait(false);
        await UpsertAsync(ctx, KindsKey, settings.Kinds is null ? string.Empty : settings.Kinds.Count == 0 ? NoKinds : string.Join(",", settings.Kinds.Order()), ct).ConfigureAwait(false);
        await UpsertAsync(ctx, BurstGapKey, settings.BurstGapSeconds.ToString("0.##", CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        await UpsertAsync(ctx, PanoramaGapKey, settings.PanoramaGapSeconds.ToString("0.##", CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        await UpsertAsync(ctx, MinPhotosKey, settings.MinPhotos.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        await UpsertAsync(ctx, ShowDismissedKey, settings.ShowDismissed ? "true" : "false", ct).ConfigureAwait(false);
        await UpsertAsync(ctx, CollapseSourcesKey, settings.CollapseSources ? "true" : "false", ct).ConfigureAwait(false);
        await UpsertAsync(ctx, StackBackgroundFromKey, settings.StackBackgroundFrom.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Gespeicherter Wert für „keine Art“ (leer heißt „alle“).</summary>
    public const string NoKinds = "none";

    /// <summary>„Panorama,Burst“ → Arten; „none“ → keine; leer bzw. unlesbar → null (alle).</summary>
    internal static IReadOnlySet<SeriesKind>? ReadKinds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (string.Equals(text.Trim(), NoKinds, StringComparison.OrdinalIgnoreCase))
        {
            return new HashSet<SeriesKind>();
        }

        var kinds = new HashSet<SeriesKind>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse<SeriesKind>(part, out var kind) && Enum.IsDefined(kind))
            {
                kinds.Add(kind);
            }
        }

        return kinds.Count == 0 ? null : kinds;
    }

    private static bool ReadBool(Dictionary<string, string?> rows, string key, bool fallback)
        => rows.TryGetValue(key, out var text) && bool.TryParse(text, out var value) ? value : fallback;

    private static int ReadInt(Dictionary<string, string?> rows, string key, int fallback)
        => rows.TryGetValue(key, out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static double ReadDouble(Dictionary<string, string?> rows, string key, double fallback)
        => rows.TryGetValue(key, out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : fallback;

    private static Task<int> UpsertAsync(Lumora.Data.LibraryContext ctx, string key, string value, CancellationToken ct)
        => ctx.Database.ExecuteSqlAsync($"INSERT INTO Settings (Key, Value) VALUES ({key}, {value}) ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;", ct);
}
