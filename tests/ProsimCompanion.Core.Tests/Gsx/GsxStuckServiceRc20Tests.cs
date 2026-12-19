using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Commands;
using ProsimCompanion.Core.Commands.Handlers;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Skalarki;
using ProsimCompanion.Gsx.Automation;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Protocol;
using ProsimCompanion.Gsx.Services;
using ProsimCompanion.Speech.Crew;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>
/// Commit CD (rc.20; ESSA 2026-12-18): catering was requested at 23:00:21 and refuelling at
/// 23:08:39; neither went active (the vehicles never came) until the pilot aborted both at
/// 23:19. The notice (option, off by default) tells the pilot after N minutes, and "Skip
/// &lt;service&gt;" lets the next services continue without a command to GSX.
/// </summary>
public sealed class GsxStuckServiceRc20Tests
{
    private static readonly DateTimeOffset CateringRequested = new(2026, 12, 18, 23, 0, 21, TimeSpan.Zero);
    private static readonly DateTimeOffset RefuelRequested = new(2026, 12, 18, 23, 8, 39, TimeSpan.Zero);

    private static readonly DepartureServiceStep[] Steps =
    [
        new("Catering", GsxServiceActivation.AfterCalled, GsxServiceConstraint.Always),
        new("Refueling", GsxServiceActivation.AfterCalled, GsxServiceConstraint.Always),
        new("Boarding", GsxServiceActivation.AfterAllCompleted, GsxServiceConstraint.Always),
    ];

    private static Dictionary<string, GsxServiceInfo> Services(params (string Id, GsxServiceState State)[] entries)
        => entries.ToDictionary(
            entry => entry.Id,
            entry => new GsxServiceInfo(entry.Id, entry.Id, null, entry.State, true, false, null, null),
            StringComparer.OrdinalIgnoreCase);

    // ---- the rule ----

    [Theory]
    [InlineData(7, 59, 8, null)]
    [InlineData(8, 0, 8, 8)]
    [InlineData(15, 30, 8, 15)]
    [InlineData(3, 0, 2, 3)]
    public void StuckMinutes_CountsWholeMinutesFromTheRequest(int minutes, int seconds, int threshold, int? expected)
        => Assert.Equal(
            expected,
            GsxStuckServiceRule.StuckMinutes(CateringRequested, CateringRequested + new TimeSpan(0, minutes, seconds), threshold));

    [Fact]
    public void StuckMinutes_WithNoRequest_IsNull()
        => Assert.Null(GsxStuckServiceRule.StuckMinutes(null, CateringRequested, 8));

    [Fact]
    public void NewNotices_NamesARequestOnce_AndANewRequestAgain()
    {
        var first = new GsxStuckServiceView("Catering", 8, CateringRequested);
        var later = first with { Minutes = 12 };
        var again = new GsxStuckServiceView("Catering", 8, CateringRequested.AddMinutes(30));

        Assert.Equal([first], GsxStuckServiceRule.NewNotices([], [first]));
        Assert.Empty(GsxStuckServiceRule.NewNotices([first], [later]));
        Assert.Equal([again], GsxStuckServiceRule.NewNotices([first], [again]));
        Assert.True(GsxStuckServiceRule.SameRequests([first], [later]));
        Assert.False(GsxStuckServiceRule.SameRequests([first], []));
    }

    // ---- the tracker's stamp ----

    [Fact]
    public void TheTracker_GivesTheTimeOfTheRequest_WhileTheServiceIsOnlyRequested()
    {
        var clock = new ManualClock(CateringRequested);
        var tracker = new GsxServiceLifecycleTracker(NullLogger<GsxServiceLifecycleTracker>.Instance, null, clock);

        tracker.Process(Services(("Catering", GsxServiceState.Requested)));
        clock.Advance(TimeSpan.FromMinutes(9));
        tracker.Process(Services(("Catering", GsxServiceState.Requested)));
        Assert.Equal(CateringRequested, tracker.SnapshotCycles()["Catering"].RequestedSinceUtc);

        tracker.Process(Services(("Catering", GsxServiceState.Active)));
        Assert.Null(tracker.SnapshotCycles()["Catering"].RequestedSinceUtc);
    }

    // ---- which services are stuck ----

    private static DepartureCycleView Requested(DateTimeOffset since) => new(true, true, false, false, RequestedSinceUtc: since);

    [Fact]
    public void TheFlight_At2309_CateringIsStuck_RefuellingNotYet()
    {
        var stuck = DeparturePumpGatherer.StuckServices(
            Steps,
            Services(("Catering", GsxServiceState.Requested), ("Refueling", GsxServiceState.Requested), ("Boarding", GsxServiceState.Callable)),
            id => id == "Catering" ? Requested(CateringRequested) : id == "Refueling" ? Requested(RefuelRequested) : default,
            pilotSkipped: [],
            now: new DateTimeOffset(2026, 12, 18, 23, 9, 0, TimeSpan.Zero),
            thresholdMinutes: 8);

        Assert.Equal([new GsxStuckServiceView("Catering", 8, CateringRequested)], stuck);
    }

    [Fact]
    public void AnActiveOrASkippedService_IsNotStuck()
    {
        var now = CateringRequested.AddMinutes(20);
        DepartureCycleView Cycle(string id) => Requested(CateringRequested);

        Assert.Empty(DeparturePumpGatherer.StuckServices(
            Steps, Services(("Catering", GsxServiceState.Active)), Cycle, [], now, 8));
        Assert.Empty(DeparturePumpGatherer.StuckServices(
            Steps, Services(("Catering", GsxServiceState.Requested)), Cycle, ["catering"], now, 8));
    }

    // ---- the sequencer ----

    private static DeparturePlan Next(
        Dictionary<string, GsxServiceInfo> services,
        Dictionary<string, DepartureCycleView> cycles,
        params string[] pilotSkipped)
        => DepartureSequencer.Next(
            Steps, services, id => cycles.GetValueOrDefault(id), null,
            flightPlanAvailable: true, requireOfp: true, isTurnaround: false, forceNext: false,
            pilotSkip: id => pilotSkipped.Contains(id, StringComparer.OrdinalIgnoreCase));

    [Fact]
    public void WithTwoServicesStuck_BoardingWaits()
    {
        var plan = Next(
            Services(("Catering", GsxServiceState.Requested), ("Refueling", GsxServiceState.Requested), ("Boarding", GsxServiceState.Callable)),
            new() { ["Catering"] = Requested(CateringRequested), ["Refueling"] = Requested(RefuelRequested) });

        Assert.Null(plan.Trigger);
    }

    [Fact]
    public void SkipOfBothStuckServices_LetsBoardingStart_AndTheSkipsAreNamed()
    {
        var plan = Next(
            Services(("Catering", GsxServiceState.Requested), ("Refueling", GsxServiceState.Requested), ("Boarding", GsxServiceState.Callable)),
            new() { ["Catering"] = Requested(CateringRequested), ["Refueling"] = Requested(RefuelRequested) },
            "Catering", "Refueling");

        Assert.Equal("Boarding", plan.Trigger);
        Assert.Contains(("Catering", DepartureSequencer.PilotSkipReason), plan.Skipped);
        Assert.Contains(("Refueling", DepartureSequencer.PilotSkipReason), plan.Skipped);
    }

    [Fact]
    public void ASkippedServiceThatGoesActive_IsRunningAgain()
    {
        var plan = Next(
            Services(("Catering", GsxServiceState.Active), ("Refueling", GsxServiceState.Callable), ("Boarding", GsxServiceState.Callable)),
            new() { ["Catering"] = new(true, true, true, false), ["Refueling"] = new(true, true, true, true) },
            "Catering");

        Assert.DoesNotContain(plan.Skipped, skip => skip.ServiceId == "Catering");
        Assert.Null(plan.Trigger);          // boarding waits for the catering that is really running
    }

    [Fact]
    public void AnAbortedService_CanBeSkipped()
    {
        var plan = Next(
            Services(("Catering", GsxServiceState.Callable), ("Refueling", GsxServiceState.Callable), ("Boarding", GsxServiceState.Callable)),
            new() { ["Catering"] = new(true, true, true, true), ["Refueling"] = new(false, false, false, false, Aborted: true) },
            "Refueling");

        Assert.Equal("Boarding", plan.Trigger);
    }

    // ---- the board ----

    [Fact]
    public void TheBoard_ShowsTheStuckText_AndTheSkipWinsOverTheStandingRequest()
    {
        var services = Services(("Catering", GsxServiceState.Requested), ("Refueling", GsxServiceState.Requested), ("Boarding", GsxServiceState.Callable));
        var cycles = new Dictionary<string, DepartureCycleView> { ["Catering"] = Requested(CateringRequested), ["Refueling"] = Requested(RefuelRequested) };
        var plan = Next(services, cycles, "Refueling");
        IReadOnlyList<GsxStuckServiceView> stuck = [new("Catering", 9, CateringRequested)];

        var rows = DeparturePumpEffectPlanner.BoardRows(Steps, plan, services, id => cycles.GetValueOrDefault(id), inFlight: null, stuck);

        var catering = rows.Single(row => row.ServiceId == "Catering");
        Assert.Equal(GsxServiceStage.Requested, catering.Stage);
        Assert.StartsWith("on its way for 9 minutes", catering.Detail);
        Assert.True(GsxStuckServiceRule.OffersSkip(catering, stuck));

        var refuel = rows.Single(row => row.ServiceId == "Refueling");
        Assert.Equal(GsxServiceStage.Skipped, refuel.Stage);
        Assert.Equal(DepartureSequencer.PilotSkipReason, refuel.Detail);
        Assert.False(GsxStuckServiceRule.OffersSkip(refuel, stuck));
    }

    [Fact]
    public void TheBoard_OffersSkip_OnAnAbortedRow_AndNotOnAnOrdinaryHold()
    {
        Assert.True(GsxStuckServiceRule.OffersSkip(new("Refueling", GsxServiceStage.Held, DepartureSequencer.AbortedHoldReason), []));
        Assert.False(GsxStuckServiceRule.OffersSkip(new("Boarding", GsxServiceStage.Held, "waiting for all earlier services to complete"), []));
        Assert.False(GsxStuckServiceRule.OffersSkip(new("Catering", GsxServiceStage.Requested, null), []));
    }

    // ---- Skip <service> ----

    private static (GsxServiceSkipControl Control, GsxServiceSkipStore Store, GsxDiagnosticsStore Diagnostics) SkipControl(
        params GsxServiceBoardRow[] board)
    {
        var diagnostics = new GsxDiagnosticsStore();
        diagnostics.UpdateServiceBoard(board);
        var store = new GsxServiceSkipStore(new GroundOpsSignals());
        return (new GsxServiceSkipControl(store, diagnostics), store, diagnostics);
    }

    [Fact]
    public void Skip_OfARequestedService_NotesIt_AndTellsTheObservers()
    {
        var (control, store, _) = SkipControl(new GsxServiceBoardRow("Catering", GsxServiceStage.Requested, null));
        var changes = 0;
        store.Changed += () => changes++;

        var outcome = control.Skip("catering", "web");

        Assert.Equal(GsxServiceSkipStatus.Skipped, outcome.Status);
        Assert.Equal("Catering", outcome.ServiceId);
        Assert.True(store.IsSkipped("Catering"));
        Assert.Equal(1, changes);
        Assert.Equal(GsxServiceSkipStatus.AlreadySkipped, control.Skip("Catering", "web").Status);
    }

    [Theory]
    [InlineData(GsxServiceStage.Active)]
    [InlineData(GsxServiceStage.Completed)]
    [InlineData(GsxServiceStage.Skipped)]
    public void Skip_OfARunningOrFinishedService_IsRefused(GsxServiceStage stage)
    {
        var (control, store, _) = SkipControl(new GsxServiceBoardRow("Catering", stage, null));

        Assert.Equal(GsxServiceSkipStatus.NotSkippable, control.Skip("Catering", "web").Status);
        Assert.False(store.IsSkipped("Catering"));
    }

    [Fact]
    public void Skip_OfAServiceThatIsNotOnTheBoard_IsRefused()
    {
        var (control, _, _) = SkipControl();

        Assert.Equal(GsxServiceSkipStatus.NotOnTheBoard, control.Skip("Catering", "web").Status);
    }

    [Fact]
    public void TheSkips_EndWithTheFlightCycle()
    {
        var signals = new GroundOpsSignals();
        using var store = new GsxServiceSkipStore(signals);
        store.Skip("Catering");

        signals.RaiseFlightCycleReset(FlightCycleResetKind.Arrival);

        Assert.Empty(store.Snapshot());
    }

    [Fact]
    public async Task TheCommand_SkipsTheService()
    {
        var (control, store, _) = SkipControl(new GsxServiceBoardRow("Refueling", GsxServiceStage.Requested, null));
        var registry = new CommandRegistry();
        GsxCommandHandlers.Register(registry, null, null, null, control);

        var done = await registry.ExecuteAsync<GsxSkipServiceRequest, CommandResult>("gsx.skipService", new GsxSkipServiceRequest { Service = "Refueling" });
        var again = await registry.ExecuteAsync<GsxSkipServiceRequest, CommandResult>("gsx.skipService", new GsxSkipServiceRequest { Service = "Refueling" });
        var unknown = await registry.ExecuteAsync<GsxSkipServiceRequest, CommandResult>("gsx.skipService", new GsxSkipServiceRequest { Service = "Towing" });

        Assert.Equal(CommandOutcome.Success, done.Outcome);
        Assert.True(store.IsSkipped("Refueling"));
        Assert.Equal(CommandOutcome.AlreadySatisfied, again.Outcome);
        Assert.Equal(CommandOutcome.PreconditionFailed, unknown.Outcome);
    }

    [Fact]
    public async Task TheCommand_WithNoGsx_IsUnavailable_AndWithNoService_IsAValidationError()
    {
        var bare = new CommandRegistry();
        GsxCommandHandlers.Register(bare, null, null);
        var (control, _, _) = SkipControl();
        var registry = new CommandRegistry();
        GsxCommandHandlers.Register(registry, null, null, null, control);

        var unavailable = await bare.ExecuteAsync<GsxSkipServiceRequest, CommandResult>("gsx.skipService", new GsxSkipServiceRequest { Service = "Catering" });

        Assert.Equal(CommandOutcome.Unavailable, unavailable.Outcome);
        await Assert.ThrowsAsync<CommandValidationException>(
            () => registry.ExecuteAsync<GsxSkipServiceRequest, CommandResult>("gsx.skipService", new GsxSkipServiceRequest()));
    }

    // ---- the First Officer's line ----

    [Theory]
    [InlineData("Catering", 8, "Catering has been on its way for 8 minutes — GSX may be stuck.")]
    [InlineData("Refueling", 11, "The fuel truck has been on its way for 11 minutes — GSX may be stuck.")]
    [InlineData("DeIce", 9, "De-icing has been on its way for 9 minutes — GSX may be stuck.")]
    public void TheAdvisory_NamesTheServiceAndTheMinutes(string service, int minutes, string expected)
        => Assert.Equal(expected, StuckServiceAdvisoryService.ComposeAdvisory(service, minutes));

    [Fact]
    public void TheOption_IsOffByDefault_WithEightMinutes()
    {
        var options = new GsxOptions();

        Assert.False(options.StuckServiceNotice);
        Assert.Equal(8, options.StuckServiceMinutes);
    }
}
