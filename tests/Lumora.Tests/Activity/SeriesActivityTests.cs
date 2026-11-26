using CommunityToolkit.Mvvm.Messaging;
using Lumora.Services.Activity;
using Lumora.Services.Background;
using Lumora.Services.Messaging;

namespace Lumora.Tests.Activity;

/// <summary>
/// Serien erkennen in der Aktivitäts-Anzeige (ADR-0078 Punkt 4, Stufe 2): „Serien erkennen · 12 400 / 48 000“ nur, solange es läuft,
/// Pause über den Planer, unter „Zuletzt fertig“ nichts — still.
/// </summary>
public sealed class SeriesActivityTests : IDisposable
{
    private readonly StrongReferenceMessenger _messenger = new();
    private readonly ManualTimerTime _time = new();
    private readonly ActivityCenter _center;
    private readonly BackgroundPlanner _planner;
    private readonly ActivityBridge _bridge;

    public SeriesActivityTests()
    {
        _center = new ActivityCenter(_time);
        _planner = new BackgroundPlanner(time: _time);
        _bridge = new ActivityBridge(_center, _messenger, time: _time, planner: _planner);
        _bridge.Start();
    }

    public void Dispose()
    {
        _bridge.Dispose();
        _planner.Dispose();
        _center.Dispose();
    }

    [Fact]
    public void Eigener_Eintrag_nur_solange_es_laeuft_Pause_ueber_den_Planer_still_fertig()
    {
        _messenger.Send(new SeriesIndexStatusMessage(new SeriesIndexStatus(true, 12_400, 48_000)));

        var running = _center.GetOverview().Running.Single();
        running.Kind.Should().Be(ActivityKind.Series);
        running.Title.Should().Be("Serien erkennen");
        (running.Done, running.Total).Should().Be((12_400, 48_000));
        running.UserInitiated.Should().BeFalse();
        _center.SetPaused(running.Id, true).Should().BeTrue();
        _planner.IsPaused(BackgroundJob.Series).Should().BeTrue();
        _center.SetPaused(running.Id, false).Should().BeTrue();

        _messenger.Send(new SeriesIndexStatusMessage(SeriesIndexStatus.Idle));
        var overview = _center.GetOverview();
        overview.Running.Should().BeEmpty();
        overview.Recent.Should().BeEmpty("keine Meldung, kein Eintrag unter „Zuletzt fertig“");
    }
}
