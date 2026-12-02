using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Lumora.Domain.Enums;
using Lumora.Imaging.Series;
using Lumora.Merge;

namespace Lumora.SeriesUi;

/// <summary>
/// Probe-Vorschau in der Serien-Leiste (ADR-0078 Punkt 9 und Stufe 3, Nachtrag 0.5.56 Nr. 11 und 0.5.57): ein Mini-Panorama der gezeigten Serie
/// aus den Vorschaubildern im Cache über <see cref="ISeriesProbePreviewService"/>. Nur auf Abruf — wenn die Leiste eine Panorama-Serie zeigt —,
/// eine zur Zeit, ohne Vorrang (der Dienst wartet, solange der Benutzer auf ein Rechnen wartet). Zustand rechnet / bereit / geht nicht samt
/// Grund; die Leiste folgt <see cref="ISeriesProbePreviewService.Changed"/>. Das Bild wird ohne Dateisperre im Hintergrund geladen.
/// </summary>
public sealed partial class GallerySeriesViewModel
{
    private CancellationTokenSource? _probeCts;
    private int _probeSeriesId;
    private int _probeApplyVersion;
    private int _probeAutoRequests;

    /// <summary>Probe-Vorschau für die gezeigte Serie möglich (Dienst da, Panorama-Serie).</summary>
    [ObservableProperty] private bool _showsProbe;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProbeRunning), nameof(IsProbeReady), nameof(IsProbeFailed), nameof(CanRetryProbe))]
    private SeriesProbeState _probeState;

    [ObservableProperty] private BitmapSource? _probeImage;

    /// <summary>Zustand in Worten („rechnet …“, „aus 24 von 26 Vorschaubildern“, „geht nicht: …“).</summary>
    [ObservableProperty] private string _probeText = string.Empty;

    public bool IsProbeRunning => ProbeState == SeriesProbeState.Running;

    public bool IsProbeReady => ProbeState == SeriesProbeState.Ready && ProbeImage is not null;

    public bool IsProbeFailed => ProbeState == SeriesProbeState.Failed;

    public bool CanRetryProbe => ProbeState is SeriesProbeState.Failed or SeriesProbeState.None && _probe is not null && OpenSeries is not null;

    partial void OnProbeImageChanged(BitmapSource? value) => OnPropertyChanged(nameof(IsProbeReady));

    /// <summary>Nur Panoramen haben eine Probe-Vorschau (Mini-Panorama); die übrigen Verfahren kommen später.</summary>
    internal static bool SupportsProbe(SeriesSummary summary)
        => summary.Kind is SeriesKind.Panorama or SeriesKind.PanoramaBracket || summary.SuggestedMethod == Domain.Enums.MergeMethod.Panorama;

    private void RequestProbe(SeriesSummary summary)
    {
        if (_probe is null || !SupportsProbe(summary))
        {
            ResetProbe();
            return;
        }

        ShowsProbe = true;
        if (_probeSeriesId == summary.Id && (ProbeState is SeriesProbeState.Running or SeriesProbeState.Ready))
        {
            // dieselbe Serie (Leiste nach einer Änderung neu): der Dienst prüft beim nächsten Abruf, ob das Bild noch passt
            _ = ProbeAsync(summary.Id, request: false);
            return;
        }

        _ = ProbeAsync(summary.Id, request: true);
    }

    /// <summary>„Neu versuchen“ (nach „geht nicht“, z. B. wenn inzwischen mehr Vorschaubilder im Cache liegen).</summary>
    [RelayCommand]
    private Task RetryProbeAsync() => OpenSeries is { } s && _probe is not null ? ProbeAsync(s.Id, request: true) : Task.CompletedTask;

    private async Task ProbeAsync(int seriesId, bool request)
    {
        if (_probe is null)
        {
            return;
        }

        if (_probeSeriesId != seriesId)
        {
            _probeCts?.Cancel(); // andere Serie: die alte Rechnung abbrechen
            _probeCts?.Dispose();
            _probeCts = null;
            ProbeImage = null;
            _probeAutoRequests = 0; // die selbsttätigen Neu-Anforderungen zählen je Serie (Review 0.5.59)
        }

        _probeSeriesId = seriesId;
        var cts = _probeCts ??= new CancellationTokenSource();
        try
        {
            var current = await _probe.GetAsync(seriesId, cts.Token).ConfigureAwait(true);
            await ApplyProbeAsync(current).ConfigureAwait(true);
            if (current.State is SeriesProbeState.Ready or SeriesProbeState.Running || (!request && current.State != SeriesProbeState.None) || current.ReasonCode == "gone")
            {
                return;
            }

            var result = await _probe.RequestAsync(seriesId, cts.Token).ConfigureAwait(true);
            await ApplyProbeAsync(result).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Serien: Probe-Vorschau nicht abrufbar");
            if (_probeSeriesId == seriesId)
            {
                ProbeState = SeriesProbeState.Failed;
                ProbeText = "Probe-Vorschau geht nicht: " + ex.GetType().Name;
            }
        }
    }

    /// <summary>Zustand aus dem Dienst (auch über <see cref="ISeriesProbePreviewService.Changed"/>), nur für die gezeigte Serie.</summary>
    internal async Task ApplyProbeAsync(SeriesProbe probe)
    {
        if (probe.SeriesId != _probeSeriesId || OpenSeries?.Id != probe.SeriesId || !ShowsProbe)
        {
            return;
        }

        var version = ++_probeApplyVersion;
        ProbeText = Describe(probe);
        if (probe.State is SeriesProbeState.Ready or SeriesProbeState.Failed)
        {
            _probeAutoRequests = 0;
        }

        if (probe.State == SeriesProbeState.Ready && probe.ImagePath is { } path)
        {
            // ohne Dateisperre und abseits des UI-Threads laden (die Datei wird bei einer Änderung der Serie ersetzt)
            var image = await Task.Run(() => MergeViewModel.LoadImage(path)).ConfigureAwait(true);
            if (probe.SeriesId != _probeSeriesId || version != _probeApplyVersion)
            {
                return; // inzwischen gilt ein neuerer Zustand (W10: sonst überschrieb das alte Bild ein späteres „rechnet“)
            }

            ProbeImage = image;
            ProbeState = image is null ? SeriesProbeState.Failed : SeriesProbeState.Ready;
            if (image is null)
            {
                ProbeText = "Probe-Vorschau geht nicht: Bild nicht lesbar.";
            }

            return;
        }

        if (probe.State != SeriesProbeState.Running)
        {
            ProbeImage = null;
        }

        ProbeState = probe.State;
    }

    internal static string Describe(SeriesProbe probe) => probe.State switch
    {
        SeriesProbeState.Running => "Probe-Vorschau rechnet … aus den Vorschaubildern, ohne Vorrang",
        SeriesProbeState.Ready => probe.TotalPhotos > 0 && probe.UsedThumbnails < probe.TotalPhotos
            ? string.Create(CultureInfo.GetCultureInfo("de-DE"), $"Probe-Vorschau aus {probe.UsedThumbnails:N0} von {probe.TotalPhotos:N0} Vorschaubildern — ungefähr, das Fenster rechnet genauer")
            : "Probe-Vorschau aus den Vorschaubildern — ungefähr, das Fenster rechnet genauer",
        SeriesProbeState.Failed => "Probe-Vorschau geht nicht: " + (probe.Reason ?? "unbekannter Grund").TrimEnd('.') + ".",
        _ => "Probe-Vorschau wartet",
    };

    private void OnProbeChanged(SeriesProbe probe)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            _ = OnProbeEventAsync(probe);
            return;
        }

        dispatcher.BeginInvoke(() => _ = OnProbeEventAsync(probe), DispatcherPriority.Background);
    }

    /// <summary>
    /// Ereignis des Dienstes: es kommt mit Background-Priorität verzögert an — „rechnet“ gilt nur, wenn der Dienst es noch so sieht (sonst überholte
    /// ein spätes „rechnet“ das schon gezeigte Bild).
    /// </summary>
    private async Task OnProbeEventAsync(SeriesProbe probe)
    {
        if (probe.State == SeriesProbeState.Running && _probe is not null && probe.SeriesId == _probeSeriesId)
        {
            try
            {
                probe = await _probe.GetAsync(probe.SeriesId).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug(ex, "Serien: Zustand der Probe-Vorschau nicht lesbar");
                return;
            }

            if (probe.State == SeriesProbeState.None)
            {
                return;
            }
        }

        // Die gezeigte Serie fällt auf „wartet“ zurück (eine abgebrochene Rechnung, etwa nach A → B → A binnen einer Sekunde, endet erst
        // jetzt): selbst neu anfordern — die Leiste zeigt die Serie ja (W9; höchstens zweimal bis zum nächsten Ergebnis)
        if (probe.State == SeriesProbeState.None && _probe is not null && probe.SeriesId == _probeSeriesId && ShowsProbe
            && OpenSeries?.Id == probe.SeriesId && _probeAutoRequests < 2)
        {
            _probeAutoRequests++;
            await ProbeAsync(probe.SeriesId, request: true).ConfigureAwait(true);
            return;
        }

        await ApplyProbeAsync(probe).ConfigureAwait(true);
    }

    private void ResetProbe()
    {
        _probeCts?.Cancel();
        _probeCts?.Dispose();
        _probeCts = null;
        _probeSeriesId = 0;
        _probeAutoRequests = 0;
        ShowsProbe = false;
        ProbeImage = null;
        ProbeState = SeriesProbeState.None;
        ProbeText = string.Empty;
    }
}
