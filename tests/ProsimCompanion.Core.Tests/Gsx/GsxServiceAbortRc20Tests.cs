using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Skalarki;
using ProsimCompanion.Gsx.Automation;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Protocol;
using ProsimCompanion.Gsx.Services;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>
/// Commit CC (rc.20; ESSA 2026-12-18): the pilot aborted a stuck catering and a stuck
/// refuelling in GSX. The wire showed the message "Catering aborted" and then the state
/// requested (4) → available (1), with no active (5) and no completed (6). The app's
/// "called, requested, available again = completed" rule reported both as Completed. The
/// state sequences below are the ones of that wire log.
/// </summary>
public sealed class GsxServiceAbortRc20Tests
{
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 18, 23, 0, 0, TimeSpan.Zero));
    private readonly GsxServiceLifecycleTracker _tracker;
    private readonly List<(string Id, GsxServiceLifecycleEvent Event)> _events = [];

    public GsxServiceAbortRc20Tests()
    {
        _tracker = new GsxServiceLifecycleTracker(NullLogger<GsxServiceLifecycleTracker>.Instance, null, _clock);
        _tracker.ServiceEvent += (id, lifecycleEvent) => _events.Add((id, lifecycleEvent));
    }

    private static Dictionary<string, GsxServiceInfo> Services(params (string Id, GsxServiceState State)[] entries)
        => entries.ToDictionary(
            entry => entry.Id,
            entry => new GsxServiceInfo(entry.Id, entry.Id, null, entry.State, true, false, null, null),
            StringComparer.OrdinalIgnoreCase);

    private void State(string id, GsxServiceState state) => _tracker.Process(Services((id, state)));

    // ---- the tracker ----

    [Fact]
    public void TheFlight_RequestedThenAbortedMessageThenAvailable_IsAborted_NotCompleted()
    {
        _tracker.MarkCalled("Refueling");
        State("Refueling", GsxServiceState.Callable);
        State("Refueling", GsxServiceState.Requested);          // 23:08:39
        _clock.Advance(TimeSpan.FromMinutes(11));
        _tracker.NoteMessage("Refueling aborted");               // 23:19:29.192
        _clock.Advance(TimeSpan.FromMilliseconds(126));
        State("Refueling", GsxServiceState.Callable);           // 23:19:29.318, state 4 → 1

        Assert.Equal(
            [("Refueling", GsxServiceLifecycleEvent.Requested), ("Refueling", GsxServiceLifecycleEvent.Aborted)],
            _events);
        Assert.False(_tracker.IsCompleted("Refueling"));
        Assert.False(_tracker.IsPending("Refueling"));
        Assert.True(_tracker.SnapshotCycles()["Refueling"].Aborted);
    }

    [Fact]
    public void TheFlight_TheSecondRunAfterTheAbort_FiresAllItsEdges()
    {
        _tracker.MarkCalled("Refueling");
        State("Refueling", GsxServiceState.Requested);
        _tracker.NoteMessage("Refueling aborted");
        State("Refueling", GsxServiceState.Callable);
        _events.Clear();

        State("Refueling", GsxServiceState.Requested);          // 23:19:43, the pilot asked again
        Assert.False(_tracker.SnapshotCycles()["Refueling"].Aborted);
        State("Refueling", GsxServiceState.Active);             // 23:21:22
        State("Refueling", GsxServiceState.Completed);          // 23:25:02
        State("Refueling", GsxServiceState.Callable);           // 23:25:12

        Assert.Equal(
            [("Refueling", GsxServiceLifecycleEvent.Requested),
             ("Refueling", GsxServiceLifecycleEvent.Active),
             ("Refueling", GsxServiceLifecycleEvent.Completed)],
            _events);
        Assert.True(_tracker.IsCompleted("Refueling"));
    }

    [Fact]
    public void AnAbortTheAppDidNotCall_IsAbortedToo()
    {
        State("Catering", GsxServiceState.Requested);           // asked in the GSX menu
        _tracker.NoteMessage("Catering aborted");
        State("Catering", GsxServiceState.Callable);

        Assert.Contains(("Catering", GsxServiceLifecycleEvent.Aborted), _events);
    }

    [Fact]
    public void WithNoAbortedMessage_TheReturnToAvailableRuleStands()
    {
        // Water never shows Active: called, requested, available again = completed (round 4).
        _tracker.MarkCalled("Water");
        State("Water", GsxServiceState.Requested);
        State("Water", GsxServiceState.Callable);

        Assert.Equal(
            [("Water", GsxServiceLifecycleEvent.Requested), ("Water", GsxServiceLifecycleEvent.Completed)],
            _events);
    }

    [Fact]
    public void AnOldAbortedMessage_DoesNotCount()
    {
        _tracker.MarkCalled("Water");
        _tracker.NoteMessage("Water aborted");
        _clock.Advance(GsxServiceLifecycleTracker.AbortMessageWindow + TimeSpan.FromSeconds(1));
        State("Water", GsxServiceState.Requested);
        State("Water", GsxServiceState.Callable);

        Assert.Contains(("Water", GsxServiceLifecycleEvent.Completed), _events);
    }

    [Fact]
    public void AMessageForAnotherService_DoesNotCount()
    {
        _tracker.MarkCalled("Water");
        State("Water", GsxServiceState.Requested);
        _tracker.NoteMessage("Catering aborted");
        State("Water", GsxServiceState.Callable);

        Assert.Contains(("Water", GsxServiceLifecycleEvent.Completed), _events);
    }

    [Fact]
    public void AnAbortOfAnActiveService_KeepsTheOldRule()
    {
        // Not observed on the wire: an active service that returns to available is completed, as before.
        State("Catering", GsxServiceState.Requested);
        State("Catering", GsxServiceState.Active);
        _tracker.NoteMessage("Catering aborted");
        State("Catering", GsxServiceState.Callable);

        Assert.Contains(("Catering", GsxServiceLifecycleEvent.Completed), _events);
        Assert.DoesNotContain(("Catering", GsxServiceLifecycleEvent.Aborted), _events);
    }

    [Theory]
    [InlineData("Catering aborted", "Catering")]
    [InlineData("Refueling aborted", "Refueling")]
    [InlineData("  refueling ABORTED. ", "refueling")]
    [InlineData("Boarding completed", null)]
    [InlineData("aborted", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void AbortedServiceName_ReadsTheMessage(string? message, string? expected)
        => Assert.Equal(expected, GsxServiceLifecycleTracker.AbortedServiceName(message));

    [Fact]
    public void ASecondRunAfterARealCompletion_OpensANewCycle()
    {
        State("Catering", GsxServiceState.Requested);
        State("Catering", GsxServiceState.Active);
        State("Catering", GsxServiceState.Completed);
        State("Catering", GsxServiceState.Callable);
        _events.Clear();

        State("Catering", GsxServiceState.Requested);           // asked again in the GSX menu

        Assert.Equal([("Catering", GsxServiceLifecycleEvent.Requested)], _events);
        Assert.False(_tracker.IsCompleted("Catering"));
        State("Catering", GsxServiceState.Active);
        State("Catering", GsxServiceState.Completed);
        Assert.True(_tracker.IsCompleted("Catering"));
    }

    [Fact]
    public void ASeededCompletion_WithTheServiceStillRunning_DoesNotOpenANewCycle()
    {
        // The startup resync seeds while GSX still shows the service active: that reading is
        // the tail of the same run, and no edge is replayed.
        State("Boarding", GsxServiceState.Active);
        _events.Clear();
        _tracker.SeedCompleted("Boarding");

        State("Boarding", GsxServiceState.Active);

        Assert.Empty(_events);
        Assert.True(_tracker.IsCompleted("Boarding"));
    }

    [Fact]
    public void AToggle_KeepsItsOneCycle()
    {
        State(GsxServiceIds.OperateJetways, GsxServiceState.Active);
        State(GsxServiceIds.OperateJetways, GsxServiceState.Completed);
        State(GsxServiceIds.OperateJetways, GsxServiceState.Callable);
        _events.Clear();

        State(GsxServiceIds.OperateJetways, GsxServiceState.Requested);
        State(GsxServiceIds.OperateJetways, GsxServiceState.Active);

        Assert.DoesNotContain((GsxServiceIds.OperateJetways, GsxServiceLifecycleEvent.Active), _events);
    }

    // ---- the mirror ----

    [Fact]
    public void TheMirror_GivesTheTextOfAVisibleMessage_AndNoStateUpdate()
    {
        var mirror = new GsxStateMirror();
        var messages = new List<string>();
        var updates = 0;
        mirror.MessageSeen += messages.Add;
        mirror.Updated += _ => updates++;

        mirror.ApplyState("message", JsonNode.Parse("""{ "text": "Catering aborted", "visible": true }"""));
        mirror.ApplyState("message", JsonNode.Parse("""{ "text": "", "visible": false }"""));

        Assert.Equal(["Catering aborted"], messages);
        Assert.Equal(0, updates);
    }

    // ---- the sequencer ----

    private static readonly DepartureServiceStep[] Steps =
    [
        new("Refueling", GsxServiceActivation.AfterCalled, GsxServiceConstraint.Always),
        new("Catering", GsxServiceActivation.AfterCalled, GsxServiceConstraint.Always),
        new("Boarding", GsxServiceActivation.AfterAllCompleted, GsxServiceConstraint.Always),
    ];

    private static DeparturePlan Next(
        Dictionary<string, GsxServiceInfo> services,
        Dictionary<string, DepartureCycleView> cycles,
        Func<string, string?>? incomplete = null,
        bool force = false)
        => DepartureSequencer.Next(
            Steps, services, id => cycles.GetValueOrDefault(id), null,
            flightPlanAvailable: true, requireOfp: true, isTurnaround: false, forceNext: force,
            incomplete: incomplete);

    private static readonly DepartureCycleView Done = new(true, true, true, true);
    private static readonly DepartureCycleView AbortedView = new(false, false, false, false, Aborted: true);

    [Fact]
    public void AnAbortedStep_IsNotCalledAgain_AndBoardingWaitsForIt()
    {
        var plan = Next(
            Services(("Refueling", GsxServiceState.Callable), ("Catering", GsxServiceState.Callable), ("Boarding", GsxServiceState.Callable)),
            new() { ["Refueling"] = AbortedView, ["Catering"] = Done });

        Assert.Null(plan.Trigger);
        Assert.False(plan.AllDone);
        Assert.Contains(("Refueling", DepartureSequencer.AbortedHoldReason), plan.Holds);
        Assert.Contains(plan.Holds, hold => hold.ServiceId == "Boarding");
    }

    [Fact]
    public void AnAbortedStep_LetsTheNextAfterCalledStepRun()
    {
        var plan = Next(
            Services(("Refueling", GsxServiceState.Callable), ("Catering", GsxServiceState.Callable), ("Boarding", GsxServiceState.Callable)),
            new() { ["Refueling"] = AbortedView });

        Assert.Equal("Catering", plan.Trigger);
    }

    [Fact]
    public void AnAbortedStep_ThatIsRequestedAgain_IsRunning()
    {
        var plan = Next(
            Services(("Refueling", GsxServiceState.Requested), ("Catering", GsxServiceState.Callable), ("Boarding", GsxServiceState.Callable)),
            new() { ["Refueling"] = new(true, true, false, false), ["Catering"] = Done });

        Assert.Null(plan.Trigger);
        Assert.DoesNotContain(plan.Holds, hold => hold.Reason == DepartureSequencer.AbortedHoldReason);
        Assert.False(plan.AllDone);
    }

    [Fact]
    public void ACompletedStepTheShellCallsIncomplete_StaysOpen()
    {
        var services = Services(("Refueling", GsxServiceState.Callable), ("Catering", GsxServiceState.Callable), ("Boarding", GsxServiceState.Callable));
        var cycles = new Dictionary<string, DepartureCycleView> { ["Refueling"] = Done, ["Catering"] = Done };

        var open = Next(services, cycles, id => id == "Refueling" ? "short" : null);
        var closed = Next(services, cycles);

        Assert.Null(open.Trigger);
        Assert.Contains(("Refueling", "short"), open.Holds);
        Assert.Equal("Boarding", closed.Trigger);
    }

    // ---- the fuel check ----

    [Theory]
    [InlineData(4176, 5200, true)]      // the flight: 1,024 kg short
    [InlineData(5099, 5200, true)]
    [InlineData(5100, 5200, false)]     // inside the 100 kg tolerance
    [InlineData(5200, 5200, false)]
    [InlineData(6000, 5200, false)]
    [InlineData(4176, 0, false)]        // no figure, no check
    public void RefuelShortfallRule_Check(double fobKg, double figureKg, bool isShort)
        => Assert.Equal(isShort, RefuelShortfallRule.Check(fobKg, figureKg) is not null);

    [Fact]
    public void RefuelShortfallRule_TheFlight_IsOneTonneShort()
    {
        var shortfall = RefuelShortfallRule.Check(4176, 5200);

        Assert.NotNull(shortfall);
        Assert.Equal("4.2", RefuelShortfallRule.Tonnes(shortfall.FobKg));
        Assert.Equal("1.0", RefuelShortfallRule.Tonnes(shortfall.ShortKg));
    }

    [Fact]
    public void RefuelShortReason_EndsWhenTheCrewLowersTheFigure()
    {
        var latched = new RefuelShortfall(4176, 5200);

        Assert.StartsWith("refuelling ended at 4176 kg, 1024 kg short", DeparturePumpGatherer.RefuelShortReason(latched, 5200));
        Assert.Null(DeparturePumpGatherer.RefuelShortReason(latched, 4200));
        Assert.Null(DeparturePumpGatherer.RefuelShortReason(null, 5200));
    }

    [Fact]
    public void TheShortfallStore_ClearsOnTheFlightCycleReset()
    {
        var signals = new GroundOpsSignals();
        using var store = new RefuelShortfallStore(signals);
        store.Set(new RefuelShortfall(4176, 5200));
        Assert.NotNull(store.Current);

        signals.RaiseFlightCycleReset(FlightCycleResetKind.Arrival);

        Assert.Null(store.Current);
    }
}
