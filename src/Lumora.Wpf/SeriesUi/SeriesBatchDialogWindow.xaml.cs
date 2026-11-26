using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Lumora.Imaging.Series;

namespace Lumora.SeriesUi;

/// <summary>Fenster „n Panoramen zusammenfügen“ (Stapel, ADR-0078 Punkt 12).</summary>
public sealed partial class SeriesBatchDialogWindow : Shell.Dialogs.AppFluentWindow
{
    private bool _closing;

    public SeriesBatchDialogWindow(SeriesBatchDialogViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        viewModel.CloseRequested += OnCloseRequested;
        Closed += (_, _) => viewModel.CloseRequested -= OnCloseRequested;
        Loaded += async (_, _) => await viewModel.LoadAsync();
    }

    public SeriesBatchDialogViewModel ViewModel { get; }

    private void OnCloseRequested(object? sender, EventArgs e)
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        try
        {
            DialogResult = ViewModel.Result is not null;
        }
        catch (InvalidOperationException)
        {
            Close(); // nicht modal (Tests, Rauchtest)
        }
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ViewModel.CancelCommand.Execute(null);
        }
    }
}

/// <summary>Fragt den Stapel ab (null = abgebrochen).</summary>
public interface ISeriesBatchDialogService
{
    Task<SeriesBatchRequest?> ShowAsync(IReadOnlyList<int> seriesIds, Window? owner);
}

/// <summary>Produktiv: modales Fenster über dem Hauptfenster.</summary>
public sealed class SeriesBatchDialogService(ISeriesBatchMerge batch, ILogger<SeriesBatchDialogService>? logger = null) : ISeriesBatchDialogService
{
    public Task<SeriesBatchRequest?> ShowAsync(IReadOnlyList<int> seriesIds, Window? owner)
    {
        var viewModel = new SeriesBatchDialogViewModel(batch, seriesIds, logger);
        var window = new SeriesBatchDialogWindow(viewModel);
        owner ??= Application.Current?.MainWindow;
        if (owner is { IsVisible: true })
        {
            window.Owner = owner;
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        window.ShowDialog();
        return Task.FromResult(viewModel.Result);
    }
}

/// <summary>
/// Stapel starten (Flyout „Alle n sichtbaren zusammenfügen…“, Aktionsleiste bei gewählten Serien-Kacheln): Dialog, dann der Lauf als
/// EIN Vorgang in der Aktivitäts-Anzeige mit Pause, Abbrechen, „Ergebnisse zeigen“ und „Rückgängig“ für alle (läuft weiter, auch wenn
/// die Galerie die Seite wechselt).
/// </summary>
public sealed class SeriesBatchStarter(ISeriesBatchMerge batch, ISeriesBatchDialogService dialog, ILogger<SeriesBatchStarter>? logger = null)
{
    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

    public bool IsRunning => batch.IsRunning;

    public async Task StartAsync(IReadOnlyList<int> seriesIds, Window? owner)
    {
        if (batch.IsRunning)
        {
            throw new InvalidOperationException("Ein Stapel „Zusammenfügen“ läuft schon — er steht in der Aktivitäts-Anzeige.");
        }

        var request = await dialog.ShowAsync(seriesIds, owner).ConfigureAwait(true);
        if (request is null || request.SeriesIds.Count == 0)
        {
            return;
        }

        _ = RunAsync(request);
    }

    private async Task RunAsync(SeriesBatchRequest request)
    {
        try
        {
            var result = await batch.RunAsync(request).ConfigureAwait(false);
            _logger.LogInformation("Stapel: {Saved} gespeichert, {Skipped} übersprungen{Canceled}", result.Saved.Count, result.Skipped.Count, result.Canceled ? ", abgebrochen" : string.Empty);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Stapel: abgebrochen"); // der Vorgang in der Aktivitäts-Anzeige nennt den Fehler
        }
    }
}
