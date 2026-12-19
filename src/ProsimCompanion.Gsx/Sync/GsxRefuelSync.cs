using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx.Automation;
using ProsimCompanion.Gsx.Services;

namespace ProsimCompanion.Gsx.Sync;

/// <summary>
/// Fuel transfer sync: while the GSX Refueling service is active AND the physical hose is
/// connected (LVAR — "the API drives the answer; LVARs drive the timing"), ProSim's fuel
/// quantity steps toward the refuel target each second at the configured rate; disconnecting
/// the hose pauses the transfer. Target: <c>aircraft.refuel.fuelTarget.kg</c>, falling back to
/// <c>efb.plannedfuel</c>. Every start/pause/resume/completion is decision-logged.
/// </summary>
public sealed class GsxRefuelSync : IDisposable
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    private readonly IProsimDataRefs _prosim;
    private readonly GsxProsimWriter _writer;
    private readonly IOptionsMonitor<GsxOptions> _options;
    private readonly GsxDiagnosticsStore _diagnostics;
    private readonly IGsxFlightPlanStatus _flightPlan;
    private readonly GroundOpsSignals _signals;
    private readonly ILogger<GsxRefuelSync> _logger;
    private readonly RefuelShortfallStore? _shortfall;
    private readonly IEfbInitOverrides? _initOverrides;
    private readonly OfpStore? _ofpStore;
    private readonly JsonlEventLog? _eventLog;
    private readonly IDataRefSubscription<double> _fuelTotal;
    private readonly IDataRefSubscription<double> _fuelTarget;
    private readonly IDataRefSubscription<double> _fuelTargetKg;
    private readonly IDataRefSubscription<double> _plannedFuel;
    private readonly IDataRefSubscription<double> _hoseConnected;
    private readonly Timer _timer;
    private readonly Lock _stateLock = new();
    private RefuelCore.RefuelState _state = RefuelCore.RefuelState.Idle;
    private string? _lastHoldReason;
    private int _ticking;

    public GsxRefuelSync(
        GsxServiceLifecycleTracker lifecycle,
        IProsimDataRefs prosim,
        ISimVars simVars,
        GsxProsimWriter writer,
        IGsxFlightPlanStatus flightPlan,
        IOptionsMonitor<GsxOptions> options,
        GsxDiagnosticsStore diagnostics,
        GroundOpsSignals signals,
        ILogger<GsxRefuelSync> logger,
        RefuelShortfallStore? shortfall = null,
        IEfbInitOverrides? initOverrides = null,
        OfpStore? ofpStore = null,
        JsonlEventLog? eventLog = null)
    {
        ArgumentNullException.ThrowIfNull(lifecycle);
        ArgumentNullException.ThrowIfNull(prosim);
        ArgumentNullException.ThrowIfNull(simVars);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(flightPlan);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(logger);

        _prosim = prosim;
        _writer = writer;
        _flightPlan = flightPlan;
        _options = options;
        _diagnostics = diagnostics;
        _signals = signals;
        _logger = logger;
        _shortfall = shortfall;
        _initOverrides = initOverrides;
        _ofpStore = ofpStore;
        _eventLog = eventLog;

        _fuelTotal = prosim.Subscribe(ProsimDataRefNames.FuelTotal);
        _fuelTarget = prosim.Subscribe(ProsimDataRefNames.RefuelFuelTarget);
        _fuelTargetKg = prosim.Subscribe(ProsimDataRefNames.RefuelFuelTargetKg);
        _plannedFuel = prosim.Subscribe(ProsimDataRefNames.EfbPlannedFuel);
        _hoseConnected = simVars.Subscribe(GsxLvarNames.FuelHoseConnected);

        lifecycle.ServiceEvent += OnServiceEvent;
        _timer = new Timer(_ => Tick(), null, TickInterval, TickInterval);
    }

    public void Dispose()
    {
        _timer.Dispose();
        _fuelTotal.Dispose();
        _fuelTarget.Dispose();
        _fuelTargetKg.Dispose();
        _plannedFuel.Dispose();
        _hoseConnected.Dispose();
    }

    private void OnServiceEvent(string serviceId, GsxServiceLifecycleEvent lifecycleEvent)
    {
        if (!serviceId.Equals("Refueling", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // All policy — plan gate on arming (#60), target latching, tankering skip, snap on
        // completion — is the pure core (campaign #78); this handler feeds it and applies.
        // A new run of the truck: the fuel check of the last one no longer stands (rc.20, CC).
        if (lifecycleEvent is GsxServiceLifecycleEvent.Requested or GsxServiceLifecycleEvent.Active)
        {
            _shortfall?.Clear();
        }

        switch (lifecycleEvent)
        {
            case GsxServiceLifecycleEvent.Active when Enabled:
                _lastHoldReason = null;
                _ = ApplyAsync(RunCore(state => RefuelCore.OnRefuelActive(state, GatherInputs())));
                break;

            case GsxServiceLifecycleEvent.Completed:
                var inputs = GatherInputs();
                var outcome = RunCore(state => RefuelCore.OnRefuelCompleted(state, inputs));
                // Latched before the board shows Completed: the ground crew's call and the
                // sequencer read it. The fuel on board is the figure after the core's snap.
                CheckShortfall(outcome.WriteFuelKg ?? inputs.CurrentKg);
                _ = ApplyAsync(outcome);
                break;
        }
    }

    /// <summary>The fuel check behind GSX's "refuelling complete" (rc.20, CC; ESSA 2026-12-18).
    /// Only the crew's own figure or the OFP counts: the EFB planned fuel can be the previous
    /// leg's (#118), and a wrong shortfall would hold the boarding.</summary>
    private void CheckShortfall(double fobKg)
    {
        if (_shortfall is null)
        {
            return;
        }

        var figure = EffectiveBlockFuel.Resolve(_initOverrides?.Snapshot(), _ofpStore?.Current, 0);
        var shortfall = figure.Source is BlockFuelSource.Override or BlockFuelSource.Ofp
            ? RefuelShortfallRule.Check(fobKg, figure.Kg)
            : null;
        _shortfall.Set(shortfall);
        if (shortfall is null)
        {
            return;
        }

        RecordDecision(
            "refuel sync",
            $"GSX reports refuel complete at {shortfall.FobKg:F0} kg, {shortfall.ShortKg:F0} kg short of the {shortfall.FigureKg:F0} kg block fuel — Refueling stays open");
        _eventLog?.Record("refuel.short", new
        {
            fobKg = Math.Round(shortfall.FobKg),
            figureKg = Math.Round(shortfall.FigureKg),
            shortKg = Math.Round(shortfall.ShortKg),
            figureSource = figure.Source.ToString(),
        });
    }

    private bool Enabled => _options.CurrentValue.AutomationEnabled && _options.CurrentValue.RefuelSyncEnabled;

    /// <summary>Transfer progress (0–100, current FOB against the latched target) while a
    /// transfer is active; null otherwise. Cached reads only — added for the status API.</summary>
    public double? ProgressPercent
    {
        get
        {
            var state = _state;
            if (!state.TransferActive)
            {
                return null;
            }

            var target = state.LatchedTargetKg;
            return target <= 0
                ? 0.0
                : Math.Clamp(_fuelTotal.Value / target * 100.0, 0.0, 100.0);
        }
    }

    /// <summary>Current fuel on board and the latched target in kg while a transfer is active;
    /// null otherwise. Cached reads only — the diagnostics GSX page's FUEL bar.</summary>
    public (double CurrentKg, double TargetKg)? Transfer
    {
        get
        {
            var state = _state;
            return state.TransferActive ? (_fuelTotal.Value, state.LatchedTargetKg) : null;
        }
    }

    private void Tick() => _ = TickAsync();

    private async Task TickAsync()
    {
        var state = _state;
        if ((!state.TransferActive && !state.PendingPlanArm) || !Enabled
            || Interlocked.Exchange(ref _ticking, 1) == 1)
        {
            return;
        }

        try
        {
            await ApplyAsync(RunCore(s => RefuelCore.Tick(s, GatherInputs()))).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Refuel sync tick failed");
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
        }
    }

    /// <summary>Snapshot of everything the core needs — cached dataref reads only.</summary>
    private RefuelCore.RefuelInputs GatherInputs()
    {
        var options = _options.CurrentValue;
        return new RefuelCore.RefuelInputs(
            RequireOfp: options.RequireOfpBeforeDeparture,
            PlanAvailable: _flightPlan.FlightPlanAvailable,
            HoseConnected: _hoseConnected.Value != 0,
            CurrentKg: _fuelTotal.Value,
            FuelTargetRaw: _fuelTarget.Value,
            FuelTargetKgRaw: _fuelTargetKg.Value,
            PlannedFuelRaw: _plannedFuel.Value,
            FinishOnHose: options.RefuelFinishOnHose,
            AllowDefuel: options.AllowDefuel,
            SkipOnTankering: options.SkipRefuelOnTankering,
            RefuelMethod: options.RefuelMethod,
            FixedRateKgPerSec: options.RefuelRateKgPerSec,
            TimeTargetSeconds: options.RefuelTimeTargetSeconds);
    }

    /// <summary>Runs a core transition under the state lock (events and ticks interleave).</summary>
    private RefuelCore.RefuelOutcome RunCore(Func<RefuelCore.RefuelState, RefuelCore.RefuelOutcome> transition)
    {
        lock (_stateLock)
        {
            var outcome = transition(_state);
            _state = outcome.State;
            return outcome;
        }
    }

    /// <summary>Performs the outcome's effects in the core's intended order: decisions, hold,
    /// power-on (before fuel moves), the awaited fuel write, power-off (after). A failed fuel
    /// write is logged and the rest skipped — the GSX Completed snap reconciles later.</summary>
    private async Task ApplyAsync(RefuelCore.RefuelOutcome outcome)
    {
        foreach (var decision in outcome.Decisions)
        {
            RecordDecision("refuel sync", decision);
        }
        if (outcome.Hold is not null)
        {
            HoldOnce(outcome.Hold);
        }
        if (outcome.SkippedForTankering)
        {
            // GSX still animates the truck and reports Completed — the "refueling complete"
            // upcall must not announce fuel that never moved (2026-09-28 EDDN).
            _signals.RaiseRefuelSkippedForTankering();
        }

        if (outcome.RefuelPower == true)
        {
            await SetRefuelPowerAsync(true).ConfigureAwait(false);
        }

        if (outcome.WriteFuelKg is { } fuelKg)
        {
            try
            {
                // Fuel quantity goes via the SDK (verified live) — awaited, never fire-and-forget.
                await _prosim.WriteAsync(ProsimDataRefNames.FuelTotal, fuelKg).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                RecordDecision("refuel sync", $"fuel write failed: {ex.Message}");
            }
        }

        if (outcome.RefuelPower == false)
        {
            await SetRefuelPowerAsync(false).ConfigureAwait(false);
        }
    }

    private void HoldOnce(string reason)
    {
        if (string.Equals(reason, _lastHoldReason, StringComparison.Ordinal))
        {
            return;
        }
        _lastHoldReason = reason;
        RecordDecision("refuel sync", reason);
    }

    private Task<bool> SetRefuelPowerAsync(bool on)
        // Refuel power is an EFB-domain toggle — gateway path, outcome logged by the writer.
        => _writer.WriteAsync(ProsimDataRefNames.RefuelPower, on);

    private void RecordDecision(string action, string reason)
    {
        _logger.LogInformation("GSX {Action}: {Reason}", action, reason);
        _diagnostics.RecordDecision(new GsxDecisionView(DateTimeOffset.UtcNow, action, reason));
    }
}

