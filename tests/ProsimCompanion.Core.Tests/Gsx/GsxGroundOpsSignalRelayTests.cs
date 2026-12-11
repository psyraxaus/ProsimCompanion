using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Protocol;
using ProsimCompanion.Gsx.Services;
using ProsimCompanion.Gsx.Sync;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>Issue #90: the two paths that re-fired a milestone inside one ground-ops cycle —
/// a service vanishing from the mirror (its tracker latches reset) and the substring de-ice
/// match over two spellings — are absorbed by the relay's own once-per-cycle memory, which
/// only the real flight-cycle reset clears.</summary>
public sealed class GsxGroundOpsSignalRelayTests : IDisposable
{
    private readonly GsxServiceLifecycleTracker _tracker = new(NullLogger<GsxServiceLifecycleTracker>.Instance);
    private readonly GroundOpsSignals _signals = new();
    private readonly DeiceActivityStore _activity;
    private readonly JsonlEventLog _eventLog = new(Directory.CreateTempSubdirectory("pc-tests-").FullName, NullLogger<JsonlEventLog>.Instance);
    private readonly StubSimVars _simVars = new(fluidType: 1); // a zero-based index: 1 = Type II
    private readonly GsxGroundOpsSignalRelay _relay;
    private readonly List<string> _raised = [];

    public GsxGroundOpsSignalRelayTests()
    {
        _activity = new DeiceActivityStore(_signals);
        _relay = new GsxGroundOpsSignalRelay(_tracker, _signals, _simVars, _activity, _eventLog,
            NullLogger<GsxGroundOpsSignalRelay>.Instance);
        _signals.RefuelServiceActive += () => _raised.Add("refuel-active");
        _signals.RefuelCompleted += () => _raised.Add("refuel-completed");
        _signals.BoardingStarted += () => _raised.Add("boarding-started");
        _signals.BoardingCompleted += () => _raised.Add("boarding-completed");
        _signals.ArrivalCompleted += () => _raised.Add("deboarding-completed");
        _signals.DeiceCompleted += type => _raised.Add($"deice-completed:{type}");
    }

    public void Dispose()
    {
        _relay.Dispose();
        _activity.Dispose();
        _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static Dictionary<string, GsxServiceInfo> Services(params (string Id, GsxServiceState State)[] entries)
        => entries.ToDictionary(
            entry => entry.Id,
            entry => new GsxServiceInfo(entry.Id, entry.Id, null, entry.State, false, false, null, null),
            StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void NormalCycle_RelaysEachMilestoneOnce()
    {
        _tracker.Process(Services(("Refueling", GsxServiceState.Active)));
        _tracker.Process(Services(("Refueling", GsxServiceState.Completed)));
        _tracker.Process(Services(("Refueling", GsxServiceState.Completed), ("Boarding", GsxServiceState.Active)));
        _tracker.Process(Services(("Refueling", GsxServiceState.Completed), ("Boarding", GsxServiceState.Completed)));
        _tracker.Process(Services(("Refueling", GsxServiceState.Completed), ("Boarding", GsxServiceState.Completed), ("DeIce", GsxServiceState.Completed)));

        Assert.Equal(
            ["refuel-active", "refuel-completed", "boarding-started", "boarding-completed", "deice-completed:2"],
            _raised);
    }

    [Fact]
    public void LeakPath1_MirrorVanishAndReturn_DoesNotRefireMilestones()
    {
        _tracker.Process(Services(("Boarding", GsxServiceState.Active)));
        _tracker.Process(Services(("Boarding", GsxServiceState.Completed)));

        // Couatl restart mid-turnaround: the mirror empties, then the services reappear with
        // the same states. The tracker's cycle for Boarding is gone, so it re-fires both edges.
        _tracker.Process(Services(("GPU", GsxServiceState.Callable)));
        _tracker.Process(Services(("Boarding", GsxServiceState.Active)));
        _tracker.Process(Services(("Boarding", GsxServiceState.Completed)));

        Assert.Single(_raised, "boarding-completed");
        // Phase evidence passes through every time — the engine is idempotent and must not be
        // starved after a sim reload that never crossed the arrival reset.
        Assert.Equal(2, _raised.Count(r => r == "boarding-started"));
    }

    [Fact]
    public void LeakPath1_RefuelVanishAndReturn_SingleActiveAndCompleted()
    {
        _tracker.Process(Services(("Refueling", GsxServiceState.Active)));
        _tracker.Process(Services(("Refueling", GsxServiceState.Completed)));
        _tracker.Process(Services(("Catering", GsxServiceState.Callable)));           // Refueling vanished
        _tracker.Process(Services(("Refueling", GsxServiceState.Active)));            // tracker: fresh cycle
        _tracker.Process(Services(("Refueling", GsxServiceState.Completed)));

        Assert.Equal(["refuel-active", "refuel-completed"], _raised);
    }

    [Fact]
    public void LeakPath2_TwoDeiceSpellingsInOneMirror_RelayOnce()
    {
        _tracker.Process(Services(("DeIce", GsxServiceState.Completed), ("De-Ice", GsxServiceState.Completed)));

        Assert.Single(_raised, "deice-completed:2");
    }

    [Fact]
    public void FlightCycleReset_ReArmsEveryMilestone()
    {
        _tracker.Process(Services(("Boarding", GsxServiceState.Completed), ("DeIce", GsxServiceState.Completed)));

        // The GSX arrival reset: tracker cycles cleared, then the hub's reset.
        _tracker.ResetCycle();
        _signals.RaiseFlightCycleReset();
        _tracker.Process(Services(("Boarding", GsxServiceState.Completed), ("DeIce", GsxServiceState.Completed)));

        Assert.Equal(
            ["boarding-completed", "deice-completed:2", "boarding-completed", "deice-completed:2"],
            _raised);
    }

    // ---- De-icing completes once per treatment, on the first of two witnesses (EFHK 2026-12-11) ----

    [Fact]
    public void Deice_LvarState6_CompletesTheTreatment_AndTheLateServicesEdgeAddsNothing()
    {
        // 02:36:32Z 0 -> 4, 02:37:59Z 5, 02:40:08Z 6; the Remote API's Completed came at 02:40:48Z.
        _simVars.SetDeiceState(0);
        _simVars.SetDeiceState(4);
        _simVars.SetDeiceState(5);
        Assert.Empty(_raised);

        _simVars.SetDeiceState(6);
        Assert.Equal(["deice-completed:2"], _raised);

        _tracker.Process(Services(("DeIce", GsxServiceState.Completed)));
        _simVars.SetDeiceState(0);
        Assert.Equal(["deice-completed:2"], _raised);
    }

    [Fact]
    public void Deice_ASecondTreatment_WithoutAServicesEdge_CompletesToo()
    {
        // The second treatment of the flight: 02:46:34Z state 4, 02:48:03Z 5, 02:50:15Z 6 -
        // and no gsx-service DeIce Completed after it.
        foreach (var state in new[] { 0, 4, 5, 6 })
        {
            _simVars.SetDeiceState(state);
        }

        _tracker.Process(Services(("DeIce", GsxServiceState.Completed)));
        foreach (var state in new[] { 0, 1, 4, 5, 6, 0 })
        {
            _simVars.SetDeiceState(state);
        }

        Assert.Equal(["deice-completed:2", "deice-completed:2"], _raised);
    }

    [Fact]
    public void Deice_TheCompletedTreatment_IsRememberedForTheDeparture_AndRecorded()
    {
        using var store = new DeiceRequestStore(_signals);
        using var relay = new GsxGroundOpsSignalRelay(_tracker, _signals, _simVars, _activity, _eventLog,
            NullLogger<GsxGroundOpsSignalRelay>.Instance, store);
        _activity.RecordMenuAnswer(4, 75);
        foreach (var state in new[] { 0, 4, 5, 6 })
        {
            _simVars.SetDeiceState(state);
        }

        var completed = store.Snapshot().Completed;
        Assert.NotNull(completed);
        Assert.Equal(4, completed.FluidType);
        Assert.Equal(75, completed.Concentration);
        Assert.Equal("lvar", completed.Source);
    }

    [Fact]
    public void Core_DeiceLvar_TheFirstReadingIsAStateNotAnEdge()
    {
        // The app starts with the treatment already complete: the session that saw it reported it.
        var core = new GroundOpsSignalRelayCore();
        Assert.False(core.OnDeiceLvar(6));
        Assert.Null(core.TryTake("DeIce", GsxServiceLifecycleEvent.Completed, out var suppressed));
        Assert.True(suppressed);

        // A new treatment under way re-arms it.
        Assert.False(core.OnDeiceLvar(0));
        Assert.False(core.OnDeiceLvar(4));
        Assert.True(core.OnDeiceLvar(6));
        Assert.False(core.OnDeiceLvar(6));
    }

    [Fact]
    public void Core_DeiceWithoutTheLvar_IsOncePerCycle_AsBefore()
    {
        var core = new GroundOpsSignalRelayCore();
        Assert.Equal(GroundOpsRelaySignal.DeiceCompleted, core.TryTake("DeIce", GsxServiceLifecycleEvent.Completed, out _));
        Assert.Null(core.TryTake("De-Ice", GsxServiceLifecycleEvent.Completed, out var suppressed));
        Assert.True(suppressed);

        core.Reset();
        Assert.Equal(GroundOpsRelaySignal.DeiceCompleted, core.TryTake("DeIce", GsxServiceLifecycleEvent.Completed, out _));
    }

    // ---- The de-icing fluid on the completed edge (issue #166, EGLL 2026-11-14) ----

    [Fact]
    public void Deice_TheAppsMenuAnswer_IsTheFluid_NotTheRawLvar_Egll20261114()
    {
        // 04:42:06Z picked 'Fluid Type IV'; 04:42:07Z the LVAR read 3; 04:44:49Z the raw 3
        // went out and the card and the ground crew said Type III.
        _activity.RecordMenuAnswer(4, null);
        _simVars.FluidType = 3;

        _tracker.Process(Services(("DeIce", GsxServiceState.Completed)));

        Assert.Equal(["deice-completed:4"], _raised);
    }

    [Fact]
    public void Deice_WithoutAMenuAnswer_TheLvarIsAZeroBasedIndex_Efhk20261010()
    {
        // GSX sprayed Type I (its own choice) and the LVAR read 0 throughout: Type I, not "unknown".
        _simVars.FluidType = 0;

        _tracker.Process(Services(("DeIce", GsxServiceState.Completed)));

        Assert.Equal(["deice-completed:1"], _raised);
    }

    [Fact]
    public void Deice_WithoutAMenuAnswerOrADeliveredLvar_TheFluidIsUnknown()
    {
        _simVars.FluidType = null;

        _tracker.Process(Services(("DeIce", GsxServiceState.Completed)));

        Assert.Equal(["deice-completed:0"], _raised);
    }

    [Fact]
    public void Deice_AMenuAnswerOfTheLastCycle_IsNotThisCyclesFluid()
    {
        _activity.RecordMenuAnswer(4, 75);
        _tracker.ResetCycle();
        _signals.RaiseFlightCycleReset();
        _simVars.FluidType = 0;

        _tracker.Process(Services(("DeIce", GsxServiceState.Completed)));

        Assert.Equal(["deice-completed:1"], _raised);
    }

    [Fact]
    public void RefuelTopUp_SecondRunInOneCycle_DoesNotRelayAgain()
    {
        // The fuel top-up path (2026-09-19) re-arms Refueling for a second run so the refuel
        // sync hears its edges directly; the cross-feature milestones stay once per cycle —
        // the prelim loadsheet and the "refuel complete" notification already guard the same way.
        _tracker.Process(Services(("Refueling", GsxServiceState.Active)));
        _tracker.Process(Services(("Refueling", GsxServiceState.Completed)));
        _tracker.RearmCycle("Refueling");
        _tracker.Process(Services(("Refueling", GsxServiceState.Active)));
        _tracker.Process(Services(("Refueling", GsxServiceState.Completed)));

        Assert.Equal(["refuel-active", "refuel-completed"], _raised);
    }

    [Fact]
    public void Core_MapsOnlyTheKnownEdges()
    {
        Assert.Equal(GroundOpsRelaySignal.RefuelServiceActive, GroundOpsSignalRelayCore.Map("refueling", GsxServiceLifecycleEvent.Active));
        Assert.Equal(GroundOpsRelaySignal.DeiceCompleted, GroundOpsSignalRelayCore.Map("Deicing", GsxServiceLifecycleEvent.Completed));
        Assert.Null(GroundOpsSignalRelayCore.Map("Deicing", GsxServiceLifecycleEvent.Active));
        Assert.Null(GroundOpsSignalRelayCore.Map("Refueling", GsxServiceLifecycleEvent.Requested));
        Assert.Null(GroundOpsSignalRelayCore.Map("Catering", GsxServiceLifecycleEvent.Completed));
    }

    [Fact]
    public void Core_SuppressesSecondTakeUntilReset()
    {
        var core = new GroundOpsSignalRelayCore();

        Assert.Equal(GroundOpsRelaySignal.BoardingCompleted, core.TryTake("Boarding", GsxServiceLifecycleEvent.Completed, out var suppressed));
        Assert.False(suppressed);
        Assert.Null(core.TryTake("Boarding", GsxServiceLifecycleEvent.Completed, out suppressed));
        Assert.True(suppressed);
        Assert.True(core.HasRaised(GroundOpsRelaySignal.BoardingCompleted));

        core.Reset();
        Assert.Equal(GroundOpsRelaySignal.BoardingCompleted, core.TryTake("Boarding", GsxServiceLifecycleEvent.Completed, out suppressed));
        Assert.False(suppressed);
    }

    private sealed class StubSimVars(double? fluidType) : ISimVars
    {
        private StubSubscription? _state;

        /// <summary>L:FSDT_GSX_DEICING_TYPE as the sim reports it; null = not delivered.</summary>
        public double? FluidType { get; set; } = fluidType;

        /// <summary>L:FSDT_GSX_DEICING_STATE; null = not delivered.</summary>
        public double? DeiceState { get; private set; }

        /// <summary>The sim delivers a new L:FSDT_GSX_DEICING_STATE.</summary>
        public void SetDeiceState(int state)
        {
            DeiceState = state;
            _state?.Raise();
        }

        public IDataRefSubscription SubscribeDynamic(string simVarName, string unit, DataRefTier tier)
        {
            var subscription = new StubSubscription { Name = simVarName, Source = this };
            if (simVarName == ProsimCompanion.Gsx.GsxLvarNames.DeicingState.Name)
            {
                _state = subscription;
            }

            return subscription;
        }

        public Task WriteAsync(string simVarName, double value, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubSubscription : IDataRefSubscription
    {
        public required string Name { get; init; }
        public required StubSimVars Source { get; init; }
        public object? RawValue => Name == ProsimCompanion.Gsx.GsxLvarNames.DeicingState.Name ? Source.DeiceState : Source.FluidType;
        public bool IsStale => false;
        public DateTimeOffset? LastUpdatedUtc => null;
        public event EventHandler? ValueChanged;
        public void Raise() => ValueChanged?.Invoke(this, EventArgs.Empty);
        public T GetValue<T>(T fallback) => RawValue is T typed ? typed : fallback;
        public void Dispose() { }
    }
}
