using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Commands;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx;
using ProsimCompanion.Gsx.Automation;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Services;
using ProsimCompanion.Gsx.Sync;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

public sealed class GsxServiceControlTests
{
    private readonly Mock<IGsxRemoteApi> _api = new();
    private readonly GsxStateMirror _mirror = new();
    private readonly GsxServiceLifecycleTracker _lifecycle = new(NullLogger<GsxServiceLifecycleTracker>.Instance);
    private readonly Mock<IGsxTriggerSlot> _dispatcher = new();
    private readonly Mock<IGsxGroundPrepStatus> _groundPrep = new();
    private readonly Mock<IFlightPhaseSource> _flightPhase = new();
    private readonly Mock<IGsxFlightPlanStatus> _flightPlan = new();
    private readonly SimSessionStore _simSession = new();
    private readonly Mock<IDataRefSubscription> _jetwayLvar = new();
    private readonly GsxOptions _options = new();

    // Fuel figure inputs (2026-09-19 confirm/top-up): FOB, the EFB planned-fuel dataref, the
    // INIT override snapshot and the OFP store.
    private readonly Mock<IDataRefSubscription> _fuelTotal = new();
    private readonly Mock<IDataRefSubscription> _plannedFuel = new();
    private readonly Mock<IEfbInitOverrides> _initOverrides = new();
    private readonly OfpStore _ofpStore = new();
    private readonly GroundOpsSignals _signals = new();
    private readonly FuelConfirmationStore _fuelConfirmation;
    private readonly GsxDiagnosticsStore _diagnostics = new();

    // Issue #169 (cycle start from a hail) and #170 (ground power): the departure starter
    // answers "started" unless a test says otherwise; the ProSim GPU seam records its calls.
    private readonly Mock<IGsxDepartureStarter> _departure = new();
    private readonly Mock<IGroundPowerEquipment> _groundPower = new();

    // Issue #225: retractions go through the jetway service's latch, never the slot directly.
    private readonly Mock<IGsxJetwayRetraction> _retraction = new();
    private double _fob;
    private double _plannedFuelKg;
    private Dictionary<string, double> _overrides = new(StringComparer.OrdinalIgnoreCase);

    public GsxServiceControlTests()
    {
        _fuelConfirmation = new FuelConfirmationStore(_ofpStore, _signals);
    }

    private GsxServiceControl CreateControl()
    {
        _api.SetupGet(a => a.Readiness).Returns(GsxReadiness.Ready);
        _api.SetupGet(a => a.Mirror).Returns(_mirror);

        _jetwayLvar.Setup(s => s.GetValue(It.IsAny<double>())).Returns(0.0);
        var simVars = new Mock<ISimVars>();
        simVars
            .Setup(s => s.SubscribeDynamic(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DataRefTier>()))
            .Returns(_jetwayLvar.Object);

        _fuelTotal.Setup(s => s.GetValue(It.IsAny<double>())).Returns(() => _fob);
        _plannedFuel.Setup(s => s.GetValue(It.IsAny<double>())).Returns(() => _plannedFuelKg);
        var prosim = new Mock<IProsimDataRefs>();
        prosim
            .Setup(p => p.SubscribeDynamic(ProsimDataRefNames.FuelTotal.Name, It.IsAny<DataRefTier>()))
            .Returns(_fuelTotal.Object);
        prosim
            .Setup(p => p.SubscribeDynamic(ProsimDataRefNames.EfbPlannedFuel.Name, It.IsAny<DataRefTier>()))
            .Returns(_plannedFuel.Object);
        _initOverrides.Setup(o => o.Snapshot()).Returns(() => _overrides);

        var options = new Mock<IOptionsMonitor<GsxOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(() => _options);

        _groundPrep.SetupGet(p => p.PrepComplete).Returns(true);
        _flightPhase.SetupGet(f => f.CurrentPhase).Returns(FlightPhase.Preflight);
        _flightPlan.SetupGet(f => f.FlightPlanAvailable).Returns(true);
        _dispatcher
            .Setup(d => d.TryDispatchAsync(
                It.IsAny<GsxTriggerRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GsxTriggerDispatch(GsxTriggerDispatchStatus.Dispatched));

        // Default: the cycle is already running, so the pre-#169 tests see no start step. A
        // test that cares re-sets Started / the start outcome AFTER CreateControl (Moq takes
        // the latest setup).
        _departure.SetupGet(d => d.Started).Returns(true);
        _departure
            .Setup(d => d.StartForServiceCallAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DepartureStartForCallOutcome.Ok);
        _groundPower
            .Setup(g => g.ConnectGpuAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((GroundPowerResult.Written, "Ground power connected."));
        _groundPower
            .Setup(g => g.DisconnectGpuAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((GroundPowerResult.Written, "Ground power disconnected."));
        _retraction
            .Setup(r => r.RetractAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GsxTriggerDispatch(GsxTriggerDispatchStatus.Dispatched));

        return new GsxServiceControl(
            _api.Object,
            _lifecycle,
            _dispatcher.Object,
            _groundPrep.Object,
            _flightPhase.Object,
            _flightPlan.Object,
            _simSession,
            simVars.Object,
            prosim.Object,
            _fuelConfirmation,
            _initOverrides.Object,
            _ofpStore,
            _diagnostics,
            _signals,
            options.Object,
            _departure.Object,
            _groundPower.Object,
            _retraction.Object,
            NullLogger<GsxServiceControl>.Instance,
            _pushbackLatches);
    }

    // Null = the control was built without the beacon sequence's latches (the old shape).
    private ProsimCompanion.Gsx.Sync.PushbackTickLatches? _pushbackLatches;

    [Fact]
    public async Task Pushback_IsHandedToTheBeaconSequence_LatchedOnce_NeverTriggeredDirectly()
    {
        _pushbackLatches = new ProsimCompanion.Gsx.Sync.PushbackTickLatches();
        var control = CreateControl();
        SeedService("Pushback", "available");

        var first = await control.TryCallAsync(GsxServiceAction.RequestPushback);
        var second = await control.TryCallAsync(GsxServiceAction.RequestPushback);

        Assert.Equal(GsxServiceCallStatus.Called, first.Status);
        Assert.Equal(GsxServiceCallStatus.Called, second.Status);
        Assert.True(_pushbackLatches.PushbackRequested);
        Assert.Single(_diagnostics.Snapshot().RecentDecisions, d => d.Reason.Contains("requested by the pilot", StringComparison.Ordinal));
        _dispatcher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Pushback_WithTheBeaconSequenceOff_PointsAtTheGsxMenu()
    {
        _pushbackLatches = new ProsimCompanion.Gsx.Sync.PushbackTickLatches();
        _options.BeaconPushbackSequenceEnabled = false;
        var control = CreateControl();

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestPushback);

        Assert.Equal(GsxServiceCallStatus.NotCallable, outcome.Status);
        Assert.False(_pushbackLatches.PushbackRequested);
    }

    /// <summary>Loads an OFP with the given block fuel — the "plan" every fuel decision reads.</summary>
    private void SeedOfp(double blockKg)
        => _ofpStore.Set(new OfpData { RequestId = "req-1", FuelPlanRampKg = blockKg });

    private void SetSessionPhase(SimSessionPhase phase)
        => _simSession.Publish(SimSessionSnapshot.Empty with { Phase = phase });

    /// <summary>Seeds the mirror with one service in the given semantic wire state.</summary>
    private void SeedService(string id, string state, bool canTrigger = true)
        => _mirror.ApplyState("services", new JsonArray(new JsonObject
        {
            ["id"] = id,
            ["state"] = state,
            ["canTrigger"] = canTrigger,
        }));

    [Fact]
    public async Task Disconnected_IsUnavailable()
    {
        var control = CreateControl();
        _api.SetupGet(a => a.Readiness).Returns(GsxReadiness.Disconnected);

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestRefuel);

        Assert.Equal(GsxServiceCallStatus.Unavailable, outcome.Status);
    }

    [Fact]
    public async Task ServiceMissingFromMirror_IsNotCallable()
    {
        var control = CreateControl();

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestCatering);

        Assert.Equal(GsxServiceCallStatus.NotCallable, outcome.Status);
    }

    [Fact]
    public async Task CallableService_DispatchesThroughTheSerializedSlot()
    {
        var control = CreateControl();
        SeedService("Refueling", "available");

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestRefuel);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
        _dispatcher.Verify(
            d => d.TryDispatchAsync(It.Is<GsxTriggerRequest>(r => r.ServiceId == "Refueling"), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData("requested")]
    [InlineData("performing")]
    [InlineData("completed")]
    public async Task ServiceAlreadyUnderway_IsAlreadySatisfied_AndNeverReFired(string state)
    {
        var control = CreateControl();
        SeedService("Boarding", state);

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestBoarding);

        Assert.Equal(GsxServiceCallStatus.AlreadySatisfied, outcome.Status);
        _dispatcher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CompletedCycle_WithMirrorBackToAvailable_IsAlreadySatisfied()
    {
        // Quick services bounce back to "available" after completing (return-to-available
        // rule) — the lifecycle latch, not the mirror, remembers the completed cycle.
        var control = CreateControl();
        SeedService("Refueling", "performing");
        _lifecycle.Process(_mirror.Services);
        SeedService("Refueling", "available");
        _lifecycle.Process(_mirror.Services);

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestRefuel);

        Assert.Equal(GsxServiceCallStatus.AlreadySatisfied, outcome.Status);
        _dispatcher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task PendingCall_IsAlreadySatisfied()
    {
        var control = CreateControl();
        SeedService("Catering", "available");
        _lifecycle.MarkCalled("Catering");

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestCatering);

        Assert.Equal(GsxServiceCallStatus.AlreadySatisfied, outcome.Status);
        _dispatcher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CannotTrigger_IsNotCallable()
    {
        var control = CreateControl();
        SeedService("Boarding", "available", canTrigger: false);

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestBoarding);

        Assert.Equal(GsxServiceCallStatus.NotCallable, outcome.Status);
    }

    [Fact]
    public async Task BusySlot_OtherService_IsNotCallable_WithTheBlockingService()
    {
        var control = CreateControl();
        SeedService("Catering", "available");
        _dispatcher
            .Setup(d => d.TryDispatchAsync(It.Is<GsxTriggerRequest>(r => r.ServiceId == "Catering"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GsxTriggerDispatch(GsxTriggerDispatchStatus.Busy, BusyServiceId: "Refueling"));

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestCatering);

        Assert.Equal(GsxServiceCallStatus.NotCallable, outcome.Status);
        Assert.Contains("Refueling", outcome.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BusySlot_SameService_IsAlreadySatisfied()
    {
        var control = CreateControl();
        SeedService("Catering", "available");
        _dispatcher
            .Setup(d => d.TryDispatchAsync(It.Is<GsxTriggerRequest>(r => r.ServiceId == "Catering"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GsxTriggerDispatch(GsxTriggerDispatchStatus.Busy, BusyServiceId: "Catering"));

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestCatering);

        Assert.Equal(GsxServiceCallStatus.AlreadySatisfied, outcome.Status);
    }

    [Fact]
    public async Task GsxRejection_IsRejected_WithTheWireCode()
    {
        var control = CreateControl();
        SeedService("DeIce", "available");
        _dispatcher
            .Setup(d => d.TryDispatchAsync(It.Is<GsxTriggerRequest>(r => r.ServiceId == "DeIce"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GsxTriggerDispatch(GsxTriggerDispatchStatus.Rejected, RejectCode: "no_gate"));

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestDeice);

        Assert.Equal(GsxServiceCallStatus.Rejected, outcome.Status);
        Assert.Contains("no_gate", outcome.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pushback_IsNotCallableByDesign_BeaconFlowExplained()
    {
        var control = CreateControl();
        SeedService("Pushback", "available");

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestPushback);

        Assert.Equal(GsxServiceCallStatus.NotCallable, outcome.Status);
        Assert.Contains("beacon", outcome.Detail, StringComparison.OrdinalIgnoreCase);
        _dispatcher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Jetway_AtJetwaylessStand_IsNotCallable_WhenGsxListsItAsNotAvailable()
    {
        var control = CreateControl();
        SeedService("OperateJetways", "unavailable");
        _jetwayLvar.Setup(s => s.GetValue(It.IsAny<double>())).Returns(1.0);

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestJetway);

        Assert.Equal(GsxServiceCallStatus.NotCallable, outcome.Status);
        Assert.Contains("stairs", outcome.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Jetway_GsxListsItCallable_AStaleLvarOf2DoesNotRefuseTheCall()
    {
        // 2026-12-08 EGLL 546R: the LVAR read 2 at a stand whose jetway GSX connected at once.
        var control = CreateControl();
        SeedService("OperateJetways", "available");
        _jetwayLvar.Setup(s => s.GetValue(It.IsAny<double>())).Returns(2.0);

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestJetway);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
    }

    [Fact]
    public async Task Jetway_NoStateFromGsx_TheLvarOf2StillRefuses()
    {
        var control = CreateControl();
        _jetwayLvar.Setup(s => s.GetValue(It.IsAny<double>())).Returns(2.0);

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestJetway);

        Assert.Equal(GsxServiceCallStatus.NotCallable, outcome.Status);
        Assert.Contains("jetway LVAR=2", outcome.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JetwayConnect_WhileGroundPrepRuns_YieldsToTheCoordinator()
    {
        var control = CreateControl();
        SeedService("OperateJetways", "available");
        _groundPrep.SetupGet(p => p.PrepComplete).Returns(false);

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestJetway);

        Assert.Equal(GsxServiceCallStatus.NotCallable, outcome.Status);
        _dispatcher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task JetwayConnect_PrepIncompleteButOutsidePrepWindow_StillDispatches()
    {
        // PrepComplete is false after flight too (the coordinator resets) — that must not
        // block an arrival-side jetway call.
        var control = CreateControl();
        SeedService("OperateJetways", "available");
        _groundPrep.SetupGet(p => p.PrepComplete).Returns(false);
        _flightPhase.SetupGet(f => f.CurrentPhase).Returns(FlightPhase.Shutdown);

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestJetway);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
    }

    [Fact]
    public async Task ConnectedJetway_RequestConnect_IsAlreadySatisfied_NeverToggledOff()
    {
        var control = CreateControl();
        SeedService("OperateJetways", "performing");

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestJetway);

        Assert.Equal(GsxServiceCallStatus.AlreadySatisfied, outcome.Status);
        _dispatcher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RetractJetway_NothingConnected_IsAlreadySatisfied()
    {
        var control = CreateControl();
        SeedService("OperateJetways", "available");

        var outcome = await control.TryCallAsync(GsxServiceAction.RetractJetway);

        Assert.Equal(GsxServiceCallStatus.AlreadySatisfied, outcome.Status);
        _dispatcher.VerifyNoOtherCalls();
    }

    /// <summary>Issue #225: the crew's retraction goes through the jetway service's latch (the
    /// one retraction path), never straight to the slot as a watched call.</summary>
    [Fact]
    public async Task RetractJetway_Connected_TriggersTheToggle()
    {
        var control = CreateControl();
        SeedService("OperateJetways", "completed");

        var outcome = await control.TryCallAsync(GsxServiceAction.RetractJetway);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
        _retraction.Verify(r => r.RetractAsync("OperateJetways", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _dispatcher.VerifyNoOtherCalls();
    }

    /// <summary>Issue #225: "retract jetway" the moment the departure sequence already sent the
    /// retraction is answered as already under way — the toggle is not sent a second time.</summary>
    [Fact]
    public async Task RetractJetway_AlreadySentThisCycle_IsAlreadySatisfied()
    {
        var control = CreateControl();
        SeedService("OperateJetways", "completed");
        _retraction
            .Setup(r => r.RetractAsync("OperateJetways", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GsxTriggerDispatch(GsxTriggerDispatchStatus.Busy, "OperateJetways"));

        var outcome = await control.TryCallAsync(GsxServiceAction.RetractJetway);

        Assert.Equal(GsxServiceCallStatus.AlreadySatisfied, outcome.Status);
        Assert.Contains("already under way", outcome.Detail);
        _dispatcher.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(GsxServiceAction.RequestRefuel, "Refueling")]
    [InlineData(GsxServiceAction.RequestCatering, "Catering")]
    [InlineData(GsxServiceAction.RequestBoarding, "Boarding")]
    public async Task NoFlightPlan_InPrepPhase_RefusesPlanGatedServices(GsxServiceAction action, string serviceId)
    {
        var control = CreateControl();
        SeedService(serviceId, "available");
        _flightPlan.SetupGet(f => f.FlightPlanAvailable).Returns(false);

        var outcome = await control.TryCallAsync(action);

        Assert.Equal(GsxServiceCallStatus.NotCallable, outcome.Status);
        Assert.Contains("flight plan", outcome.Detail, StringComparison.OrdinalIgnoreCase);
        _dispatcher.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(FlightPhase.ColdAndDark)]
    [InlineData(FlightPhase.Preflight)]
    [InlineData(FlightPhase.PushbackAndStart)]
    [InlineData(FlightPhase.TaxiOut)]
    public async Task NoFlightPlan_AnyPreTakeoffGroundPhase_RefusesPlanGatedServices(FlightPhase phase)
    {
        // Issue #60: the gate used to cover only Preflight/ColdAndDark, so plan-less requests
        // slipped through in the other pre-takeoff ground phases.
        var control = CreateControl();
        SeedService("Refueling", "available");
        _flightPlan.SetupGet(f => f.FlightPlanAvailable).Returns(false);
        _flightPhase.SetupGet(f => f.CurrentPhase).Returns(phase);

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestRefuel);

        Assert.Equal(GsxServiceCallStatus.NotCallable, outcome.Status);
        Assert.Contains("flight plan", outcome.Detail, StringComparison.OrdinalIgnoreCase);
        _dispatcher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task NoFlightPlan_RequireOfpDisabled_StillDispatches()
    {
        var control = CreateControl();
        SeedService("Refueling", "available");
        _flightPlan.SetupGet(f => f.FlightPlanAvailable).Returns(false);
        _options.RequireOfpBeforeDeparture = false;

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestRefuel);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
    }

    [Fact]
    public async Task NoFlightPlan_OutsidePrepPhases_NeverPlanGated()
    {
        // An arrival-side call (deboarding phase context) must not be held hostage to the
        // NEXT leg's plan.
        var control = CreateControl();
        SeedService("Deboarding", "available");
        _flightPlan.SetupGet(f => f.FlightPlanAvailable).Returns(false);
        _flightPhase.SetupGet(f => f.CurrentPhase).Returns(FlightPhase.Shutdown);

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestDeboarding);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
    }

    [Fact]
    public async Task NotInSession_IsUnavailable()
    {
        var control = CreateControl();
        SeedService("Refueling", "available");
        SetSessionPhase(SimSessionPhase.NotInSession);

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestRefuel);

        Assert.Equal(GsxServiceCallStatus.Unavailable, outcome.Status);
        _dispatcher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Walkaround_IsNotCallable()
    {
        var control = CreateControl();
        SeedService("Refueling", "available");
        SetSessionPhase(SimSessionPhase.Walkaround);

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestRefuel);

        Assert.Equal(GsxServiceCallStatus.NotCallable, outcome.Status);
        _dispatcher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task UnknownSession_DegradesOpen_AndDispatches()
    {
        // SimConnect absent (phase Unknown) must not block the on-demand path — degrade,
        // not fail. The store's default IS Unknown; make the intent explicit anyway.
        var control = CreateControl();
        SeedService("Refueling", "available");
        SetSessionPhase(SimSessionPhase.Unknown);

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestRefuel);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
    }

    [Fact]
    public async Task RequestGpu_MapsToTheGpuServiceId()
    {
        var control = CreateControl();
        SeedService("GPU", "available");

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestGpu);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
        _dispatcher.Verify(
            d => d.TryDispatchAsync(It.Is<GsxTriggerRequest>(r => r.ServiceId == "GPU"), It.IsAny<CancellationToken>()),
            Times.Once);
        _groundPower.Verify(g => g.ConnectGpuAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- Ground power (issue #170) ----

    [Fact]
    public async Task RequestGpu_WhenGsxOffersNoGpuAtTheStand_ConnectsTheProsimUnitAndSaysSo()
    {
        var control = CreateControl();
        SeedService("Refueling", "available"); // a gate context without a GPU service

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestGpu);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
        Assert.Contains("ProSim ground power connected instead", outcome.Detail, StringComparison.Ordinal);
        _groundPower.Verify(g => g.ConnectGpuAsync(It.IsAny<CancellationToken>()), Times.Once);
        _dispatcher.Verify(
            d => d.TryDispatchAsync(It.IsAny<GsxTriggerRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RequestGpu_WhenGsxListsTheGpuAsUnavailable_FallsBackToProsim()
    {
        var control = CreateControl();
        SeedService("GPU", "unavailable", canTrigger: false);

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestGpu);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
        _groundPower.Verify(g => g.ConnectGpuAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DisconnectGpu_WritesTheProsimUnitOff_NeverTriggersGsx()
    {
        var control = CreateControl();
        SeedService("GPU", "performing");

        var outcome = await control.TryCallAsync(GsxServiceAction.DisconnectGpu);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
        _groundPower.Verify(g => g.DisconnectGpuAsync(It.IsAny<CancellationToken>()), Times.Once);
        _dispatcher.Verify(
            d => d.TryDispatchAsync(It.IsAny<GsxTriggerRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DisconnectGpu_Interlocked_IsNotCallableWithTheReason()
    {
        var control = CreateControl();
        _groundPower
            .Setup(g => g.DisconnectGpuAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((GroundPowerResult.Interlocked, "External power is still feeding the aircraft — switch EXT PWR off first."));

        var outcome = await control.TryCallAsync(GsxServiceAction.DisconnectGpu);

        Assert.Equal(GsxServiceCallStatus.NotCallable, outcome.Status);
        Assert.Contains("EXT PWR", outcome.Detail, StringComparison.Ordinal);
    }

    // ---- Cycle start from an on-demand call (issue #169) ----

    [Fact]
    public async Task RequestBoarding_BeforeTheCycleStarted_StartsItWithThePaxTargetArmedFirst()
    {
        var control = CreateControl();
        _departure.SetupGet(d => d.Started).Returns(false);
        SeedService("Boarding", "available");

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestBoarding);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
        // A direct seam call (web page) carries no command source → "web"; Boarding
        // requires the pax target to be armed before the trigger goes out.
        _departure.Verify(d => d.StartForServiceCallAsync("web", true, It.IsAny<CancellationToken>()), Times.Once);
        _dispatcher.Verify(
            d => d.TryDispatchAsync(It.Is<GsxTriggerRequest>(r => r.ServiceId == "Boarding"), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RequestBoarding_WhenTheStartIsRefused_NeverReachesGsx()
    {
        var control = CreateControl();
        _departure.SetupGet(d => d.Started).Returns(false);
        _departure
            .Setup(d => d.StartForServiceCallAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DepartureStartForCallOutcome.Refused("No flight plan loaded yet — load the OFP first."));
        SeedService("Boarding", "available");

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestBoarding);

        Assert.Equal(GsxServiceCallStatus.NotCallable, outcome.Status);
        Assert.Contains("load the OFP first", outcome.Detail, StringComparison.Ordinal);
        _dispatcher.Verify(
            d => d.TryDispatchAsync(It.IsAny<GsxTriggerRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RequestRefuel_BeforeTheCycleStarted_StartsItWithoutRequiringThePaxTarget()
    {
        var control = CreateControl();
        _departure.SetupGet(d => d.Started).Returns(false);
        SeedService("Refueling", "available");
        SeedOfp(6000);
        _fob = 1000;

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestRefuel);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
        _departure.Verify(d => d.StartForServiceCallAsync("web", false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RequestBoarding_ThroughACommand_CarriesTheCommandSource()
    {
        var control = CreateControl();
        _departure.SetupGet(d => d.Started).Returns(false);
        SeedService("Boarding", "available");
        var registry = new CommandRegistry();
        registry.Register<EmptyCommandRequest, CommandResult>(
            "gsx.requestBoarding",
            async (_, ct) => CommandResult.Ok((await control.TryCallAsync(GsxServiceAction.RequestBoarding, ct)).Detail));

        _ = await registry.ExecuteAsync<EmptyCommandRequest, CommandResult>(
            "gsx.requestBoarding", new EmptyCommandRequest(), source: "hail");

        _departure.Verify(d => d.StartForServiceCallAsync("hail", true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RequestCatering_BeforeTheCycleStarted_DoesNotStartIt()
    {
        var control = CreateControl();
        _departure.SetupGet(d => d.Started).Returns(false);
        SeedService("Catering", "available");

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestCatering);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
        _departure.Verify(
            d => d.StartForServiceCallAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- Fuel confirmation + top-up (2026-09-19, real-world SOP) ----

    /// <summary>Runs one complete Refueling cycle through the lifecycle tracker (performing →
    /// available = completed by the return-to-available rule).</summary>
    private void CompleteRefuelCycle()
    {
        SeedService("Refueling", "performing");
        _lifecycle.Process(_mirror.Services);
        SeedService("Refueling", "available");
        _lifecycle.Process(_mirror.Services);
    }

    [Fact]
    public async Task ConfirmFuel_RecordsTheFigure_AndOrdersTheTruck()
    {
        var control = CreateControl();
        SeedService("Refueling", "available");
        SeedOfp(7000);
        _fob = 3000;

        var outcome = await control.TryCallAsync(GsxServiceAction.ConfirmFuel);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
        Assert.Contains("7000 kg confirmed", outcome.Detail, StringComparison.Ordinal);
        Assert.True(_fuelConfirmation.Confirmed);
        Assert.Equal(7000, _fuelConfirmation.Snapshot().ConfirmedKg);
        _dispatcher.Verify(
            d => d.TryDispatchAsync(It.Is<GsxTriggerRequest>(r => r.ServiceId == "Refueling"), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ConfirmFuel_UsesTheInitOverride_OverTheOfp()
    {
        var control = CreateControl();
        SeedService("Refueling", "available");
        SeedOfp(7000);
        _overrides[IEfbInitOverrides.FuelRampKg] = 7850; // rounds up to 7900

        var outcome = await control.TryCallAsync(GsxServiceAction.ConfirmFuel);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
        Assert.Equal(7900, _fuelConfirmation.Snapshot().ConfirmedKg);
    }

    [Fact]
    public async Task ConfirmFuel_WithoutAnyFigure_IsNotCallable_AndConfirmsNothing()
    {
        var control = CreateControl();
        SeedService("Refueling", "available");

        var outcome = await control.TryCallAsync(GsxServiceAction.ConfirmFuel);

        Assert.Equal(GsxServiceCallStatus.NotCallable, outcome.Status);
        Assert.False(_fuelConfirmation.Confirmed);
        _dispatcher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ConfirmFuel_StandsEvenWhenTheTruckCannotBeOrderedYet()
    {
        // Plan gate refuses the call (no flight plan) — the confirmation is still recorded so
        // the sequencer orders the truck itself once the plan arrives.
        var control = CreateControl();
        _flightPlan.SetupGet(f => f.FlightPlanAvailable).Returns(false);
        SeedService("Refueling", "available");
        _plannedFuelKg = 6500;

        var outcome = await control.TryCallAsync(GsxServiceAction.ConfirmFuel);

        Assert.Equal(GsxServiceCallStatus.NotCallable, outcome.Status);
        Assert.True(_fuelConfirmation.Confirmed);
        _dispatcher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DirectRefuelRequest_ImpliesConfirmation()
    {
        var control = CreateControl();
        SeedService("Refueling", "available");
        SeedOfp(7000);

        await control.TryCallAsync(GsxServiceAction.RequestRefuel);

        Assert.True(_fuelConfirmation.Confirmed);
        Assert.Equal("request", _fuelConfirmation.Snapshot().Source);
    }

    [Fact]
    public async Task CompletedRefuel_WithFobShortOfARaisedFigure_IsReCalledAsATopUp()
    {
        var control = CreateControl();
        SeedOfp(7000);
        CompleteRefuelCycle();
        _fob = 7000;
        _overrides[IEfbInitOverrides.FuelRampKg] = 8000; // the crew raised it afterwards

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestRefuel);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
        Assert.Contains("Top-up", outcome.Detail, StringComparison.Ordinal);
        Assert.False(_lifecycle.IsCompleted("Refueling")); // re-armed for the second run
        _dispatcher.Verify(
            d => d.TryDispatchAsync(It.Is<GsxTriggerRequest>(r => r.ServiceId == "Refueling"), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CompletedRefuel_WithFobMeetingTheFigure_StaysAlreadySatisfied()
    {
        var control = CreateControl();
        SeedOfp(7000);
        CompleteRefuelCycle();
        _fob = 6990; // within the 25 kg tolerance

        var outcome = await control.TryCallAsync(GsxServiceAction.ConfirmFuel);

        Assert.Equal(GsxServiceCallStatus.AlreadySatisfied, outcome.Status);
        Assert.Contains("no top-up needed", outcome.Detail, StringComparison.Ordinal);
        Assert.True(_lifecycle.IsCompleted("Refueling"));
        _dispatcher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CompletedRefuel_WhileGsxStillReportsCompleting_AsksToRetry()
    {
        var control = CreateControl();
        SeedOfp(8000);
        SeedService("Refueling", "performing");
        _lifecycle.Process(_mirror.Services);
        SeedService("Refueling", "completed");
        _lifecycle.Process(_mirror.Services);
        _fob = 7000;

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestRefuel);

        Assert.Equal(GsxServiceCallStatus.NotCallable, outcome.Status);
        Assert.True(_lifecycle.IsCompleted("Refueling")); // not re-armed
        _dispatcher.VerifyNoOtherCalls();
    }

    // ---- Tankering pre-skip on the command path (ticket t-20260929-1933, 2026-09-28 EDDN) ----

    [Fact]
    public async Task ConfirmFuel_WithFobAlreadyMeetingThePlan_SkipsTheTruck_AndRaisesThePrelimEdge()
    {
        // The EDDN signature: 4,800 kg OFP block, 9,576 kg on board, "confirm fuel" ordered
        // the truck anyway; the sync then moved nothing and the crew announced 9.6 tonnes.
        var control = CreateControl();
        SeedService("Refueling", "available");
        SeedOfp(4800);
        _fob = 9576;
        var prelimEdges = 0;
        _signals.RefuelServiceActive += () => prelimEdges++;

        var outcome = await control.TryCallAsync(GsxServiceAction.ConfirmFuel);

        Assert.Equal(GsxServiceCallStatus.AlreadySatisfied, outcome.Status);
        Assert.Contains("4800 kg confirmed", outcome.Detail, StringComparison.Ordinal);
        Assert.Contains("tankering", outcome.Detail, StringComparison.Ordinal);
        Assert.True(_fuelConfirmation.Confirmed);
        Assert.Equal(1, prelimEdges);
        _dispatcher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DirectRefuelRequest_WithFobAlreadyMeetingThePlan_SkipsTheTruck_AndStillConfirms()
    {
        var control = CreateControl();
        SeedService("Refueling", "available");
        SeedOfp(7100);
        _fob = 7080; // within the 25 kg tolerance

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestRefuel);

        Assert.Equal(GsxServiceCallStatus.AlreadySatisfied, outcome.Status);
        Assert.Contains("GSX refuel not called", outcome.Detail, StringComparison.Ordinal);
        Assert.True(_fuelConfirmation.Confirmed);
        Assert.Equal("request", _fuelConfirmation.Snapshot().Source);
        _dispatcher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task TankeringPreSkip_OptionOff_OrdersTheTruck()
    {
        var control = CreateControl();
        _options.SkipRefuelOnTankering = false;
        SeedService("Refueling", "available");
        SeedOfp(4800);
        _fob = 9576;

        var outcome = await control.TryCallAsync(GsxServiceAction.ConfirmFuel);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
        _dispatcher.Verify(
            d => d.TryDispatchAsync(It.Is<GsxTriggerRequest>(r => r.ServiceId == "Refueling"), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task TankeringPreSkip_UnsettledEfbFigure_OrdersTheTruck()
    {
        // No OFP, import not landed: the EFB planned fuel may still be the previous leg's
        // (#118) — a one-shot command never skips on it, it orders the truck as before.
        var control = CreateControl();
        SeedService("Refueling", "available");
        _plannedFuelKg = 2300;
        _fob = 9576;

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestRefuel);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
    }

    // EHAM 2026-11-01: "request catering" was refused with "already completed this
    // turnaround" on a completion the startup resync had only assumed.
    [Fact]
    public async Task SeededCompletion_NeverRefusesTheCrewsCall()
    {
        var control = CreateControl();
        SeedService("Catering", "available");
        _lifecycle.SeedCompleted("Catering");
        Assert.True(_lifecycle.IsSeededOnly("Catering"));

        var outcome = await control.TryCallAsync(GsxServiceAction.RequestCatering);

        Assert.Equal(GsxServiceCallStatus.Called, outcome.Status);
        Assert.False(_lifecycle.IsCompleted("Catering"));
        _dispatcher.Verify(
            d => d.TryDispatchAsync(It.Is<GsxTriggerRequest>(r => r.ServiceId == "Catering"), It.IsAny<CancellationToken>()),
            Times.Once);
    }
}
