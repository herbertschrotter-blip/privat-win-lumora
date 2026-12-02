using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Lumora.Domain.Enums;
using Lumora.Imaging.Merge;
using Lumora.Imaging.Merge.Panorama.Hugin;

namespace Lumora.Merge;

/// <summary>
/// Fenster „Zusammenfügen“, Stufe 3 Teil C (ADR-0078 Abnahme 2026-11-18 Nr. 2, Nachtrag 0.5.58, Mockup 28 Ansicht 5): „Mit Hugin rechnen“ —
/// wählbar, wenn Hugin aus Modelle &amp; Daten bereit ist, sonst ausgegraut mit Grund und Verweis auf Modelle &amp; Daten. Ein Wechsel öffnet
/// eine neue Vorschau-Sitzung (anderes Werkzeug, eigene Ausrichtung). „Nur verschieben“ rechnet nur die eigene Kette. Gemerkt wird die
/// Wahl über <see cref="IMergeService.RememberToolAsync"/> (Vorauswahl für Fenster und Stapel).
/// </summary>
public sealed partial class MergeViewModel
{
    private MergeTool _tool = MergeTool.Lumora;
    private HuginStatus? _hugin;

    /// <summary>Hinweise zum Werkzeug (W13, W14) — bleiben über eine neue Analyse stehen, bis das Werkzeug gewechselt wird.</summary>
    private readonly List<MergeNoteItem> _toolNotes = [];

    private void AddToolNote(string text)
    {
        var note = new MergeNoteItem(text, MergeNoteKind.Info);
        _toolNotes.Add(note);
        Notes.Add(note);
    }

    /// <summary>Werkzeug der laufenden Sitzung.</summary>
    public MergeTool Tool => _tool;

    /// <summary>„Mit Hugin rechnen“ (Haken).</summary>
    public bool UseHugin
    {
        get => _tool == MergeTool.Hugin;
        set => ChooseToolFromUi(value ? MergeTool.Hugin : MergeTool.Lumora);
    }

    /// <summary>Hugin ist bereit (Paket geladen, alle Werkzeuge da).</summary>
    public bool HuginReady => _hugin?.IsReady == true;

    /// <summary>Haken wählbar: Hugin bereit und das Fenster nicht gesperrt.</summary>
    public bool CanUseHugin => HuginReady && OptionsEnabled;

    /// <summary>„Mit Hugin rechnen · Hugin 2026.0.0“.</summary>
    public string HuginText => HuginReady ? MergeTexts.HuginChoice + " · " + _hugin!.DisplayName : MergeTexts.HuginChoice;

    /// <summary>Was Hugin tut bzw. warum es nicht geht.</summary>
    public string HuginHint => _hugin is null ? "Hugin wird geprüft…"
        : HuginReady ? "Zum Vergleich, etwa bei Felsen im Nahbereich — Hugin rechnet als eigenes Programm (GPL); Zuschnitt, Farbe kräftiger, Format und Prüfung wie Lumora. Ein Wechsel richtet neu aus."
        : _hugin.Reason ?? MergeTexts.HuginNotInstalled;

    /// <summary>Verweis „Modelle &amp; Daten…“ zeigen (Hugin fehlt oder ist unvollständig).</summary>
    public bool ShowHuginLink => _hugin is { State: HuginState.NotInstalled or HuginState.Broken };

    /// <summary>Beim Öffnen: Zustand von Hugin und Vorauswahl (Start aus einem Rezept, sonst Einstellung; ohne Hugin die eigene Kette).</summary>
    private async Task LoadToolAsync()
    {
        try
        {
            _hugin = await _service.GetHuginStatusAsync(_life.Token).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            _logger.LogDebug(ex, "Zusammenfügen: Hugin nicht prüfbar");
            _hugin = new HuginStatus(HuginState.NotInstalled, null, MergeTexts.HuginNotInstalled);
        }

        var wanted = _start.Tool ?? _settings.Tool;
        _tool = wanted == MergeTool.Hugin && HuginReady ? MergeTool.Hugin : MergeTool.Lumora;
        if (wanted == MergeTool.Hugin && !HuginReady)
        {
            // Rezept bzw. Vorauswahl Hugin ohne bereites Hugin: nicht still auf die eigene Kette (W13)
            AddToolNote((_start.Tool == MergeTool.Hugin ? "Dieses Panorama wurde mit Hugin gerechnet" : "Vorauswahl „Mit Hugin rechnen“")
                + " — Hugin ist nicht bereit (" + (_hugin?.Reason ?? MergeTexts.HuginNotInstalled).TrimEnd('.') + "); gerechnet wird mit der eigenen Kette.");
        }

        NotifyTool();
    }

    private void ChooseToolFromUi(MergeTool tool)
    {
        if (_tool == tool || (tool == MergeTool.Hugin && !HuginReady))
        {
            NotifyTool();
            return;
        }

        _tool = tool;
        foreach (var note in _toolNotes)
        {
            Notes.Remove(note);
        }

        _toolNotes.Clear();
        NotifyTool();
        if (_suppress || !_loaded)
        {
            return;
        }

        _ = RememberQuietlyAsync(() => _service.RememberToolAsync(tool, CancellationToken.None));
        _ = RestartPreviewAsync(); // anderes Werkzeug: neue Vorschau-Sitzung (eigene Ausrichtung)
    }

    private void NotifyTool()
    {
        OnPropertyChanged(nameof(UseHugin));
        OnPropertyChanged(nameof(Tool));
        OnPropertyChanged(nameof(HuginReady));
        OnPropertyChanged(nameof(CanUseHugin));
        OnPropertyChanged(nameof(HuginText));
        OnPropertyChanged(nameof(HuginHint));
        OnPropertyChanged(nameof(ShowHuginLink));
        UpdateProjectionAvailability();
    }

    /// <summary>„Nur verschieben“ gibt es nur mit der eigenen Kette; war es gewählt, gilt Automatisch.</summary>
    private void UpdateProjectionAvailability()
    {
        foreach (var p in Projections)
        {
            var unavailable = _tool == MergeTool.Hugin && p.Projection == PanoramaProjection.ShiftOnly;
            p.IsAvailable = !unavailable;
            p.UnavailableReason = unavailable ? MergeTexts.HuginNoShiftOnly : null;
        }

        if (_tool == MergeTool.Hugin && SelectedProjection == PanoramaProjection.ShiftOnly)
        {
            SelectProjection(PanoramaProjection.Auto);
            AddToolNote(MergeTexts.HuginNoShiftOnly.TrimEnd('.') + " — gerechnet wird mit „Automatisch“."); // W14
        }
    }

    /// <summary>„Modelle &amp; Daten…“: Einstellungen im Hauptfenster auf dem Reiter öffnen.</summary>
    [RelayCommand]
    private void OpenModelPackages() => _results?.OpenModelPackages();

    /// <summary>
    /// Hugin und das LaMa-Modell nach dem Laden in Modelle &amp; Daten neu prüfen (Fenster wieder aktiv, W15). Wirft nie — der Aufruf kommt aus
    /// <c>Activated</c> (async void): ein Abbrechen beim Schließen landete sonst als „Unerwarteter Fehler“ (W8).
    /// </summary>
    internal async Task RefreshHuginAsync()
    {
        if (!_loaded || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var before = HuginReady;
        try
        {
            _hugin = await _service.GetHuginStatusAsync(_life.Token).ConfigureAwait(true);
            await CheckInpaintAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return; // Fenster wird geschlossen
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Zusammenfügen: Hugin nicht prüfbar");
            return;
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // Werkzeug nur vor dem Speichern umstellen (W12: beim Speichern bzw. danach passte die Schrittliste bzw. „Rückgängig“ sonst nicht)
        if (before != HuginReady && !HuginReady && _tool == MergeTool.Hugin && Phase == MergePhase.Setup)
        {
            _tool = MergeTool.Lumora; // Hugin entfernt: zurück zur eigenen Kette
            NotifyTool();
            _ = RestartPreviewAsync();
            return;
        }

        NotifyTool();
    }
}
