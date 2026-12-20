using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Skalarki;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Core.Tests.TechLog;
using ProsimCompanion.Gsx.Automation;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Protocol;
using ProsimCompanion.Gsx.Services;
using ProsimCompanion.Gsx.Sync;
using ProsimCompanion.Speech.Crew;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>
/// rc.21, DH (flight of 2026-12-19, finding E4): boarding stayed requested for 15 minutes, the
/// pilot used "Complete now" in GSX, GSX reported the boarding complete with no active phase.
/// The boarding sync loads passengers only after an active phase, so ProSim had nobody on
/// board; the app closed the cargo doors, called the departure complete and the cabin said
/// "boarding complete". Now a completed boarding with nobody on board is not counted as done.
/// </summary>
public sealed class BoardingNoPassengersRc21Tests
{
    private sealed class FakePaxCheck : IBoardingPaxCheck
    {
        public BoardingShortfall? Result { get; set; }

        public BoardingShortfall? Empty() => Result;
    }

    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero));
    private readonly FakePaxCheck _pax = new() { Result = new BoardingShortfall(150, 0) };
    private readonly BoardingShortfallStore _store = new(new GroundOpsSignals());
    private readonly GsxServiceLifecycleTracker _tracker;
    private readonly List<(string Id, GsxServiceLifecycleEvent Event)> _events = [];

    public BoardingNoPassengersRc21Tests()
    {
        _tracker = new GsxServiceLifecycleTracker(NullLogger<GsxServiceLifecycleTracker>.Instance, null, _clock, _pax, _store);
        _tracker.ServiceEvent += (id, lifecycleEvent) => _events.Add((id, lifecycleEvent));
    }

    private static Dictionary<string, GsxServiceInfo> Services(params (string Id, GsxServiceState State)[] entries)
        => entries.ToDictionary(
            entry => entry.Id,
            entry => new GsxServiceInfo(entry.Id, entry.Id, null, entry.State, true, false, null, null),
            StringComparer.OrdinalIgnoreCase);

    private void State(string id, GsxServiceState state) => _tracker.Process(Services((id, state)));

    // ---- the tracker ----

    /// <summary>GSX shows the boarding complete, the cabin is empty, and the boarding sync
    /// could seat nobody: the state the safety net holds.</summary>
    private void CompletedWithNobodySeated()
    {
        State("Boarding", GsxServiceState.Requested);
        State("Boarding", GsxServiceState.Completed);
        _tracker.BoardingSeated(0);
    }

    /// <summary>The flight: requested 22:08:04, "Complete now" 22:23:59, no active phase. The
    /// boarding sync is asked to seat the passengers; its answer completes the boarding.</summary>
    [Fact]
    public void TheFlight_CompleteNow_AsksTheSyncToSeatThePassengers_ThenTheBoardingIsComplete()
    {
        _tracker.MarkCalled("Boarding");
        State("Boarding", GsxServiceState.Requested);
        _clock.Advance(TimeSpan.FromMinutes(16));
        State("Boarding", GsxServiceState.Completed);
        State("Boarding", GsxServiceState.Completed); // GSX keeps the state: no second event

        Assert.Equal(
            [("Boarding", GsxServiceLifecycleEvent.Requested), ("Boarding", GsxServiceLifecycleEvent.CompletedNow)],
            _events);
        Assert.False(_tracker.IsCompleted("Boarding")); // not yet: no consumer of Completed acts
        Assert.Null(_store.Current);

        _tracker.BoardingSeated(150);
        _pax.Result = null; // ProSim has the seats now
        State("Boarding", GsxServiceState.Completed);

        Assert.Equal(
            [("Boarding", GsxServiceLifecycleEvent.Requested), ("Boarding", GsxServiceLifecycleEvent.CompletedNow), ("Boarding", GsxServiceLifecycleEvent.Completed)],
            _events);
        Assert.True(_tracker.IsCompleted("Boarding"));
        Assert.False(_tracker.SnapshotCycles()["Boarding"].NoPassengers);
        Assert.Null(_store.Current);
    }

    /// <summary>ProSim can show the new seats a moment after the write: the answer of the
    /// sync counts, and a pass in between with the old reading does not undo it.</summary>
    [Fact]
    public void AfterTheSyncSeatedThem_AStaleEmptyReading_DoesNotOpenTheBoardingAgain()
    {
        State("Boarding", GsxServiceState.Requested);
        State("Boarding", GsxServiceState.Completed);
        _tracker.BoardingSeated(150);
        State("Boarding", GsxServiceState.Completed); // the check still reads 0 on board

        Assert.True(_tracker.IsCompleted("Boarding"));
        Assert.DoesNotContain(_events, e => e.Event == GsxServiceLifecycleEvent.CompletedEmpty);
    }

    /// <summary>The safety net: the sync seated nobody (0 on board after the attempt).</summary>
    [Fact]
    public void WhenTheSyncSeatsNobody_TheBoardingIsNotACompletion()
    {
        CompletedWithNobodySeated();
        State("Boarding", GsxServiceState.Completed);

        Assert.Equal(
            [("Boarding", GsxServiceLifecycleEvent.Requested), ("Boarding", GsxServiceLifecycleEvent.CompletedNow), ("Boarding", GsxServiceLifecycleEvent.CompletedEmpty)],
            _events);
        Assert.False(_tracker.IsCompleted("Boarding"));
        Assert.False(_tracker.IsPending("Boarding"));
        Assert.True(_tracker.SnapshotCycles()["Boarding"].NoPassengers);
        Assert.Equal(new BoardingShortfall(150, 0), _store.Current);
    }

    /// <summary>The safety net with no answer at all (30 s): the cabin is still empty.</summary>
    [Fact]
    public void WhenTheSyncDoesNotAnswer_TheEmptyCabinCountsAfterThirtySeconds()
    {
        State("Boarding", GsxServiceState.Requested);
        State("Boarding", GsxServiceState.Completed);
        _clock.Advance(TimeSpan.FromSeconds(29));
        State("Boarding", GsxServiceState.Completed);
        Assert.DoesNotContain(_events, e => e.Event == GsxServiceLifecycleEvent.CompletedEmpty);

        _clock.Advance(TimeSpan.FromSeconds(1));
        State("Boarding", GsxServiceState.Completed);

        Assert.Equal(GsxServiceLifecycleEvent.CompletedEmpty, _events[^1].Event);
        Assert.NotNull(_store.Current);

        _tracker.BoardingSeated(150); // a late answer: nobody waits for it
        Assert.False(_tracker.IsCompleted("Boarding"));
    }

    [Fact]
    public void WhenPassengersAreOnBoardLater_TheCompletionCounts()
    {
        CompletedWithNobodySeated();
        _pax.Result = null; // the pilot loaded the passengers in ProSim
        State("Boarding", GsxServiceState.Completed);

        Assert.Equal(GsxServiceLifecycleEvent.Completed, _events[^1].Event);
        Assert.True(_tracker.IsCompleted("Boarding"));
        Assert.False(_tracker.SnapshotCycles()["Boarding"].NoPassengers);
        Assert.Null(_store.Current);
    }

    [Fact]
    public void ASecondBoarding_FiresAllItsEdges_AndCompletes()
    {
        CompletedWithNobodySeated();
        _events.Clear();

        State("Boarding", GsxServiceState.Requested); // the pilot requests boarding again
        Assert.Null(_store.Current);
        State("Boarding", GsxServiceState.Active);
        _pax.Result = null;                           // the boarding sync seats the passengers
        State("Boarding", GsxServiceState.Completed);

        Assert.Equal(
            [("Boarding", GsxServiceLifecycleEvent.Requested), ("Boarding", GsxServiceLifecycleEvent.Active), ("Boarding", GsxServiceLifecycleEvent.Completed)],
            _events);
        Assert.True(_tracker.IsCompleted("Boarding"));
    }

    [Fact]
    public void ANormalBoarding_WithPassengersOnBoard_CompletesAsBefore()
    {
        _pax.Result = null;
        State("Boarding", GsxServiceState.Requested);
        State("Boarding", GsxServiceState.Active);
        State("Boarding", GsxServiceState.Completed);
        _tracker.BoardingSeated(0); // an answer that nobody waits for does nothing

        Assert.DoesNotContain(_events, e => e.Event is GsxServiceLifecycleEvent.CompletedEmpty or GsxServiceLifecycleEvent.CompletedNow);
        Assert.True(_tracker.IsCompleted("Boarding"));
        Assert.Null(_store.Current);
    }

    [Fact]
    public void TheReturnToAvailableRule_HasTheSameCheck()
    {
        _tracker.MarkCalled("Boarding");
        State("Boarding", GsxServiceState.Requested);
        State("Boarding", GsxServiceState.Callable);
        State("Boarding", GsxServiceState.Callable);
        _tracker.BoardingSeated(0);
        State("Boarding", GsxServiceState.Callable);

        Assert.Equal(
            [("Boarding", GsxServiceLifecycleEvent.Requested), ("Boarding", GsxServiceLifecycleEvent.CompletedNow), ("Boarding", GsxServiceLifecycleEvent.CompletedEmpty)],
            _events);
        Assert.False(_tracker.IsCompleted("Boarding"));
    }

    [Fact]
    public void AnotherService_IsNotChecked()
    {
        _tracker.MarkCalled("Catering");
        State("Catering", GsxServiceState.Requested);
        State("Catering", GsxServiceState.Completed);

        Assert.True(_tracker.IsCompleted("Catering"));
    }

    [Fact]
    public void ACycleReset_ClearsTheShortfall()
    {
        CompletedWithNobodySeated();
        Assert.NotNull(_store.Current);

        _tracker.ResetCycle();

        Assert.Null(_store.Current);
    }

    /// <summary>The sync seats on "Complete now" only while the app loads the passengers, and
    /// never plan-less when a plan is required (then the safety net holds the boarding).</summary>
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public void TheSync_SeatsOnCompleteNow_OnlyWhenItLoadsThePassengers_AndHasAPlan(bool enabled, bool holdForPlan, bool seat)
        => Assert.Equal(seat, BoardingCore.SeatOnCompleteNow(enabled, holdForPlan));

    [Fact]
    public void WithNoCheck_ACompletedBoardingCountsAsBefore()
    {
        var tracker = new GsxServiceLifecycleTracker(NullLogger<GsxServiceLifecycleTracker>.Instance, null, _clock);
        tracker.Process(Services(("Boarding", GsxServiceState.Requested)));
        tracker.Process(Services(("Boarding", GsxServiceState.Completed)));

        Assert.True(tracker.IsCompleted("Boarding"));
    }

    // ---- the rule and the reader ----

    [Theory]
    [InlineData(0, 150, true)]    // booked, nobody on board
    [InlineData(3, 150, false)]   // some are on board: GSX's own count is the boarding sync's matter
    [InlineData(0, 0, false)]     // a ferry flight: nobody booked
    [InlineData(null, 150, false)] // ProSim has not sent the seat map: no proof
    [InlineData(0, null, false)]
    public void TheRule(int? onBoard, int? booked, bool empty)
        => Assert.Equal(empty, BoardingPaxRule.Check(onBoard, booked) is not null);

    [Fact]
    public void TheReader_CountsTheSeatStringsOfProSim_AndAnswersOnlyWhileTheAppLoadsThePassengers()
    {
        var prosim = new FakeDataRefs();
        var options = new GsxOptions { AutomationEnabled = true, BoardingSyncEnabled = true };
        using var check = new BoardingPaxCheck(prosim, OptionsSupport.Monitor(options));
        var booked = new bool[180];
        booked[0] = booked[5] = booked[9] = true;

        Assert.Null(check.Empty()); // nothing from ProSim yet

        prosim.Values[ProsimDataRefNames.PaxBookedString.Name] = SeatMap.Build(booked);
        prosim.Values[ProsimDataRefNames.PaxSeatOccupationString.Name] = SeatMap.Build(new bool[180]);
        Assert.Equal(new BoardingShortfall(3, 0), check.Empty());

        prosim.Values[ProsimDataRefNames.PaxSeatOccupationString.Name] = SeatMap.Build(booked);
        Assert.Null(check.Empty());

        prosim.Values[ProsimDataRefNames.PaxSeatOccupationString.Name] = SeatMap.Build(new bool[180]);
        options.BoardingSyncEnabled = false; // another program owns the cabin
        Assert.Null(check.Empty());
        Assert.Empty(prosim.Writes);
    }

    // ---- the sequencer and the board ----

    private static readonly DepartureServiceStep[] Steps =
    [
        new("Refueling", GsxServiceActivation.AfterCalled, GsxServiceConstraint.Always),
        new("Catering", GsxServiceActivation.AfterCalled, GsxServiceConstraint.Always),
        new("Boarding", GsxServiceActivation.AfterAllCompleted, GsxServiceConstraint.Always),
    ];

    private static readonly DepartureCycleView Done = new(true, true, true, true);

    [Fact]
    public void TheSequencer_KeepsBoardingOpen_DoesNotCallItAgain_AndTheDepartureIsNotComplete()
    {
        var plan = DepartureSequencer.Next(
            Steps,
            Services(("Refueling", GsxServiceState.Completed), ("Catering", GsxServiceState.Completed), ("Boarding", GsxServiceState.Completed)),
            id => id == "Boarding" ? new DepartureCycleView(false, false, false, false, NoPassengers: true) : Done,
            null, flightPlanAvailable: true, requireOfp: true, isTurnaround: false, forceNext: false);

        Assert.Null(plan.Trigger);
        Assert.False(plan.AllDone);
        Assert.Contains(("Boarding", DepartureSequencer.NoPassengersHoldReason), plan.Holds);
        Assert.StartsWith(BoardingPaxRule.DetailStart, DepartureSequencer.NoPassengersHoldReason, StringComparison.Ordinal);
    }

    [Fact]
    public void TheBoard_OffersSkip_OnTheHeldBoarding()
    {
        var row = new GsxServiceBoardRow("Boarding", GsxServiceStage.Held, DepartureSequencer.NoPassengersHoldReason);

        Assert.True(GsxStuckServiceRule.OffersSkip(row, []));
        Assert.False(GsxStuckServiceRule.OffersSkip(row with { Detail = "waiting for catering" }, []));
    }

    // ---- the First Officer ----

    [Fact]
    public void TheFirstOfficer_SaysItOnce_AndAgainOnlyForANewReport()
    {
        var arbiter = new FakeArbiter();
        using var service = new StuckServiceAdvisoryService(
            new GsxDiagnosticsStore(), arbiter, NullLogger<StuckServiceAdvisoryService>.Instance, null, null, _store);
        service.Start();

        _store.Set(new BoardingShortfall(150, 0));
        _store.Set(new BoardingShortfall(150, 0));
        var line = Assert.Single(arbiter.Requests);
        Assert.Equal("Boarding shows complete but no passengers are on board.", line.Text);
        Assert.Equal("fo.boarding-empty", line.Tag);

        _store.Clear();
        _store.Set(new BoardingShortfall(150, 0));
        Assert.Equal(2, arbiter.Requests.Count);
    }

    [Fact]
    public void WithTheGroundVoicesOff_TheLineIsNotSaid()
    {
        var arbiter = new FakeArbiter();
        using var service = new StuckServiceAdvisoryService(
            new GsxDiagnosticsStore(), arbiter, NullLogger<StuckServiceAdvisoryService>.Instance, null,
            OptionsSupport.Monitor(new GsxOptions { GroundVoicesEnabled = false }), _store);
        service.Start();

        _store.Set(new BoardingShortfall(150, 0));

        Assert.Empty(arbiter.Requests);
    }
}
