using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Commands;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx.Automation;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Protocol;
using ProsimCompanion.Gsx.Sync;

namespace ProsimCompanion.Gsx.Services;

/// <summary>
/// Implements the Core <see cref="IGsxServiceControl"/> seam: pre-flight checks against the
/// state mirror + lifecycle cycles (never raw ordinals, never the menu), then dispatch through
/// the shared <see cref="IGsxTriggerSlot"/> — the SAME serialized service.trigger path every
/// sender uses, so a user command can never rapid-fire GSX alongside the automation.
///
/// By-design refusals (documented in docs/integrations/command-api.md):
/// - <b>Pushback</b> is beacon-orchestrated (<see cref="GsxPushbackSequenceService"/>): doors
///   close, jetway retracts and equipment clears on randomized crew delays before the call
///   goes out. A direct trigger would race that sequence (or push with the jetway attached),
///   so the command always answers NotCallable with the supported flow.
/// - <b>Jetway/stairs connect</b> while ground preparation is still running: the prep
///   coordinator owns that step (second-writer risk), so the command yields to it.
/// </summary>
public sealed class GsxServiceControl : IGsxServiceControl, IDisposable
{
    private const string JetwayServiceId = GsxServiceIds.OperateJetways;
    private const string StairsServiceId = GsxServiceIds.OperateStairs;


    private readonly IGsxRemoteApi _api;
    private readonly GsxServiceLifecycleTracker _lifecycle;
    private readonly IGsxTriggerSlot _slot;
    private readonly IGsxGroundPrepStatus _groundPrep;
    private readonly IFlightPhaseSource _flightPhase;
    private readonly IGsxFlightPlanStatus _flightPlan;
    private readonly SimSessionStore _simSession;
    private readonly IOptionsMonitor<GsxOptions> _options;
    private readonly FuelConfirmationStore _fuelConfirmation;
    private readonly IEfbInitOverrides _initOverrides;
    private readonly OfpStore _ofpStore;
    private readonly GsxDiagnosticsStore _diagnostics;
    private readonly GroundOpsSignals _groundOpsSignals;
    private readonly IGsxDepartureStarter _departure;
    private readonly IGroundPowerEquipment _groundPower;
    private readonly IGsxJetwayRetraction _jetwayRetraction;
    private readonly ILogger<GsxServiceControl> _logger;
    private readonly PushbackTickLatches? _pushbackLatches;
    private readonly IDataRefSubscription<double> _jetwayLvar;
    private readonly IDataRefSubscription<double> _fuelTotal;
    private readonly IDataRefSubscription<double> _plannedFuel;

    private readonly Sync.GsxJetwayEvidence? _jetwayEvidence;

    public GsxServiceControl(
        IGsxRemoteApi api,
        GsxServiceLifecycleTracker lifecycle,
        IGsxTriggerSlot slot,
        IGsxGroundPrepStatus groundPrep,
        IFlightPhaseSource flightPhase,
        IGsxFlightPlanStatus flightPlan,
        SimSessionStore simSession,
        ISimVars simVars,
        IProsimDataRefs prosim,
        FuelConfirmationStore fuelConfirmation,
        IEfbInitOverrides initOverrides,
        OfpStore ofpStore,
        GsxDiagnosticsStore diagnostics,
        GroundOpsSignals groundOpsSignals,
        IOptionsMonitor<GsxOptions> options,
        IGsxDepartureStarter departure,
        IGroundPowerEquipment groundPower,
        IGsxJetwayRetraction jetwayRetraction,
        ILogger<GsxServiceControl> logger,
        PushbackTickLatches? pushbackLatches = null,
        Sync.GsxJetwayEvidence? jetwayEvidence = null)
    {
        _pushbackLatches = pushbackLatches;
        _jetwayEvidence = jetwayEvidence;
        ArgumentNullException.ThrowIfNull(departure);
        ArgumentNullException.ThrowIfNull(groundPower);
        ArgumentNullException.ThrowIfNull(jetwayRetraction);
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(lifecycle);
        ArgumentNullException.ThrowIfNull(slot);
        ArgumentNullException.ThrowIfNull(groundPrep);
        ArgumentNullException.ThrowIfNull(flightPhase);
        ArgumentNullException.ThrowIfNull(flightPlan);
        ArgumentNullException.ThrowIfNull(simSession);
        ArgumentNullException.ThrowIfNull(simVars);
        ArgumentNullException.ThrowIfNull(prosim);
        ArgumentNullException.ThrowIfNull(fuelConfirmation);
        ArgumentNullException.ThrowIfNull(initOverrides);
        ArgumentNullException.ThrowIfNull(ofpStore);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(groundOpsSignals);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _api = api;
        _lifecycle = lifecycle;
        _slot = slot;
        _groundPrep = groundPrep;
        _flightPhase = flightPhase;
        _flightPlan = flightPlan;
        _simSession = simSession;
        _fuelConfirmation = fuelConfirmation;
        _initOverrides = initOverrides;
        _ofpStore = ofpStore;
        _diagnostics = diagnostics;
        _groundOpsSignals = groundOpsSignals;
        _options = options;
        _logger = logger;
        _departure = departure;
        _groundPower = groundPower;
        _jetwayRetraction = jetwayRetraction;

        _jetwayLvar = simVars.Subscribe(GsxLvarNames.Jetway);
        _fuelTotal = prosim.Subscribe(ProsimDataRefNames.FuelTotal);
        _plannedFuel = prosim.Subscribe(ProsimDataRefNames.EfbPlannedFuel);
    }

    public void Dispose()
    {
        _jetwayLvar.Dispose();
        _fuelTotal.Dispose();
        _plannedFuel.Dispose();
    }

    public async Task<GsxServiceCallOutcome> TryCallAsync(
        GsxServiceAction action,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await TryCallCoreAsync(action, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Service call {Action} failed", action);
            return new(GsxServiceCallStatus.Rejected, $"The call failed unexpectedly: {ex.Message}");
        }
    }

    private async Task<GsxServiceCallOutcome> TryCallCoreAsync(
        GsxServiceAction action,
        CancellationToken cancellationToken)
    {
        // Pushback is beacon-orchestrated by design — never triggered directly (it would race
        // the door/jetway/equipment sequence, or push with the jetway still attached). Since
        // 2026-11-14 the request is not refused but handed to that sequence: it is latched and
        // the sequence calls the tug at ready-for-push, also with its automatic call off
        // (owner's flight: beacon on, auto-call off, and the GSX menu was the only way to push).
        if (action == GsxServiceAction.RequestPushback)
        {
            if (!_options.CurrentValue.BeaconPushbackSequenceEnabled || _pushbackLatches is null)
            {
                return new(
                    GsxServiceCallStatus.NotCallable,
                    "The beacon pushback sequence is disabled (gsx.beaconPushbackSequenceEnabled) "
                    + "— request pushback from the GSX menu.");
            }

            if (_lifecycle.IsPending(PushbackTickGatherer.PushbackServiceId)
                || _lifecycle.IsCompleted(PushbackTickGatherer.PushbackServiceId))
            {
                return new(GsxServiceCallStatus.AlreadySatisfied, "Pushback is already called.");
            }

            // The FO's de-icing reminder hangs on the request (rc.19); raised on every
            // request, the subscriber keeps its own once-only rule.
            _groundOpsSignals.RaisePushbackRequested();
            if (_pushbackLatches.RequestPushback())
            {
                const string Reason = "pushback requested by the pilot — the tug is called at ready-for-push";
                _logger.LogInformation("GSX {Action}: {Reason}", "pushback sequence", Reason);
                _diagnostics.RecordDecision(new GsxDecisionView(DateTimeOffset.UtcNow, "pushback sequence", Reason));
            }

            return new(
                GsxServiceCallStatus.Called,
                "Pushback requested — the beacon sequence calls the tug as soon as it is ready "
                + "(departure services complete, beacon on, APU running, its steps done).");
        }

        // Session gate (ADR-0006 / issue #50): the automatic pillars already hold outside the
        // MSFS session; the on-demand path must not slip past them. Unknown (SimConnect
        // absent) deliberately does NOT block — degrade, not fail.
        switch (_simSession.Phase)
        {
            case SimSessionPhase.NotInSession:
                return new(
                    GsxServiceCallStatus.Unavailable,
                    "MSFS is not in a flight session — load into the flight deck first.");
            case SimSessionPhase.Walkaround:
                return new(
                    GsxServiceCallStatus.NotCallable,
                    "You are on the walkaround — ground services wait for the flight deck.");
        }

        switch (_api.Readiness)
        {
            case GsxReadiness.Disconnected:
                return new(GsxServiceCallStatus.Unavailable, "GSX is not connected.");
            case GsxReadiness.ConnectedGsxNotRunning:
                return new(GsxServiceCallStatus.Unavailable, "GSX is not running.");
        }

        return action switch
        {
            GsxServiceAction.RetractJetway => await RetractAsync(JetwayServiceId, "jetway", cancellationToken).ConfigureAwait(false),
            GsxServiceAction.RetractStairs => await RetractAsync(StairsServiceId, "stairs", cancellationToken).ConfigureAwait(false),
            GsxServiceAction.ConfirmFuel => await ConfirmFuelAsync(cancellationToken).ConfigureAwait(false),
            GsxServiceAction.DisconnectGpu => await DisconnectGpuAsync(cancellationToken).ConfigureAwait(false),
            _ => await RequestAsync(action, cancellationToken).ConfigureAwait(false),
        };
    }

    /// <summary>The surface behind this call: the command registry's async-local when the
    /// call came through a command (voice / hail / api / streamdeck / command), else a
    /// direct seam call from a web page.</summary>
    private static string CallSource => CommandRegistry.CurrentSource ?? "web";

    /// <summary>"Disconnect ground power" (issue #170): the ProSim GPU goes away behind the
    /// external-power interlock. GSX's GPU service is not triggered — its truck follows.</summary>
    private async Task<GsxServiceCallOutcome> DisconnectGpuAsync(CancellationToken cancellationToken)
    {
        var (result, detail) = await _groundPower.DisconnectGpuAsync(cancellationToken).ConfigureAwait(false);
        return result switch
        {
            GroundPowerResult.Written => new(GsxServiceCallStatus.Called, detail),
            GroundPowerResult.AlreadyThere => new(GsxServiceCallStatus.AlreadySatisfied, detail),
            GroundPowerResult.Interlocked => new(GsxServiceCallStatus.NotCallable, detail),
            _ => new(GsxServiceCallStatus.Rejected, detail),
        };
    }

    /// <summary>GSX offers no GPU service at this stand (or lists it as unavailable): the
    /// crew still gets ground power — the ProSim unit the preparation chain would place — and
    /// is told which one answered (issue #170).</summary>
    private async Task<GsxServiceCallOutcome> ConnectProsimGpuAsync(string why, CancellationToken cancellationToken)
    {
        var (result, detail) = await _groundPower.ConnectGpuAsync(cancellationToken).ConfigureAwait(false);
        return result switch
        {
            GroundPowerResult.Written => new(GsxServiceCallStatus.Called, $"{why} — ProSim ground power connected instead."),
            GroundPowerResult.AlreadyThere => new(GsxServiceCallStatus.AlreadySatisfied, $"{why} — {Decapitalize(detail)}"),
            _ => new(GsxServiceCallStatus.Rejected, $"{why} — {Decapitalize(detail)}"),
        };
    }

    /// <summary>Boarding / Refueling called before the departure sequence started (issue
    /// #169): the cycle starts now, with the pax target armed from the current plan first —
    /// never GSX's stale count from the previous leg. Returns the refusal when it cannot.</summary>
    private async Task<GsxServiceCallOutcome?> StartCycleForAsync(GsxServiceAction action, CancellationToken cancellationToken)
    {
        if (action is not (GsxServiceAction.RequestBoarding or GsxServiceAction.RequestRefuel) || _departure.Started)
        {
            return null;
        }

        var start = await _departure
            .StartForServiceCallAsync(CallSource, requirePaxTarget: action == GsxServiceAction.RequestBoarding, cancellationToken)
            .ConfigureAwait(false);
        return start.Started ? null : new(GsxServiceCallStatus.NotCallable, start.Refusal ?? "The departure sequence could not be started.");
    }

    /// <summary>
    /// The crew confirms the block fuel (2026-09-19, real-world SOP): the confirmation is
    /// recorded FIRST — it releases the sequencer's <c>onFuelConfirmed</c> hold even when the
    /// truck cannot be ordered right now (plan gate, slot busy) — and then the refuel is
    /// requested through the normal path, which also covers the top-up after a completed
    /// refuel. The figure is the INIT FUEL RAMP override, else the OFP, else the EFB planned
    /// fuel (<see cref="EffectiveBlockFuel"/>).
    /// </summary>
    private async Task<GsxServiceCallOutcome> ConfirmFuelAsync(CancellationToken cancellationToken)
    {
        var figure = EffectiveFigure();
        if (!figure.HasValue)
        {
            return new(
                GsxServiceCallStatus.NotCallable,
                "No block-fuel figure to confirm yet — import the SimBrief OFP or enter FUEL RAMP on the INIT page.");
        }

        // The decision is recorded before the store changes: Confirm() pumps the sequencer on
        // this thread, and its "trigger Refueling" line must not read as sent before the
        // confirmation that released it (EFHK 2026-10-04, issue #157). The sequencer's call
        // then holds the trigger slot, so the request below answers "already called" — it
        // never sends Refueling a second time.
        var reconfirmed = _fuelConfirmation.Confirmed;
        RecordDecision(
            "fuel confirmed",
            $"{figure.Kg:F0} kg ({SourceLabel(figure.Source)}) confirmed by the crew{(reconfirmed ? " (re-confirmed)" : "")}");
        _fuelConfirmation.Confirm(figure.Kg, "confirm");

        var outcome = await RequestAsync(GsxServiceAction.RequestRefuel, cancellationToken).ConfigureAwait(false);
        var prefix = $"Fuel figure {figure.Kg:F0} kg confirmed";
        return outcome.Status switch
        {
            GsxServiceCallStatus.Called => new(GsxServiceCallStatus.Called, $"{prefix} — refueling requested."),
            GsxServiceCallStatus.AlreadySatisfied => new(GsxServiceCallStatus.AlreadySatisfied, $"{prefix} — {Decapitalize(outcome.Detail)}"),
            // NotCallable / Unavailable / Rejected: the confirmation stands — the departure
            // sequence orders the truck itself once the gate clears.
            _ => outcome with { Detail = $"{prefix}. {outcome.Detail}" },
        };
    }

    private BlockFuelFigure EffectiveFigure()
        => EffectiveBlockFuel.Resolve(_initOverrides.Snapshot(), _ofpStore.Current, _plannedFuel.Value);

    /// <summary>The sequencer's pre-call tankering rule (<see cref="RefuelCore.TankeringSkipReason"/>)
    /// applied to an on-demand request. The EFB planned-fuel fallback counts as settled only
    /// once the OFP import has landed (the sequencer also accepts a 90 s settle window, which
    /// a one-shot command has no way to observe — a not-yet-settled figure simply orders the
    /// truck as before, never a wrong skip).</summary>
    private string? TankeringSkipReason()
        => RefuelCore.TankeringSkipReason(
            _options.CurrentValue.SkipRefuelOnTankering,
            _flightPlan.FlightPlanAvailable,
            planFiguresSettled: _flightPlan.OfpImported,
            _fuelTotal.Value,
            EffectiveBlockFuel.PlanKg(_initOverrides.Snapshot(), _ofpStore.Current),
            _plannedFuel.Value);

    private static string SourceLabel(BlockFuelSource source) => source switch
    {
        BlockFuelSource.Override => "INIT override",
        BlockFuelSource.Ofp => "OFP block fuel",
        BlockFuelSource.EfbPlannedFuel => "EFB planned fuel",
        _ => "no figure",
    };

    private void RecordDecision(string action, string reason)
    {
        _logger.LogInformation("GSX {Action}: {Reason}", action, reason);
        _diagnostics.RecordDecision(new GsxDecisionView(DateTimeOffset.UtcNow, action, reason));
    }

    private async Task<GsxServiceCallOutcome> RequestAsync(
        GsxServiceAction action,
        CancellationToken cancellationToken)
    {
        var serviceId = ServiceIdFor(action);
        var display = DisplayNameFor(action);

        // Flight-plan gate (ADR-0006 / issue #50): the sequencer has always held these until a
        // plan exists; the on-demand path (voice, web, API) now applies the same rule instead
        // of going straight to GSX. Every pre-takeoff ground phase is gated (issue #60: the
        // old Preflight/ColdAndDark-only gate let plan-less requests through in other ground
        // phases) — an arrival deboarding or a turnaround already in progress never is.
        if (action is GsxServiceAction.RequestRefuel or GsxServiceAction.RequestCatering or GsxServiceAction.RequestBoarding
            && _options.CurrentValue.RequireOfpBeforeDeparture
            && (_flightPhase.CurrentPhase.IsAtGate()
                || _flightPhase.CurrentPhase is FlightPhase.PushbackAndStart or FlightPhase.TaxiOut)
            && !_flightPlan.FlightPlanAvailable)
        {
            return new(
                GsxServiceCallStatus.NotCallable,
                "No flight plan yet — import the SimBrief OFP or load the plan in the MCDU "
                + $"before calling {display} (gsx.requireOfpBeforeDeparture).");
        }

        if (action is GsxServiceAction.RequestJetway or GsxServiceAction.RequestStairs)
        {
            if (action == GsxServiceAction.RequestJetway
                && (_jetwayEvidence?.Read((int)_jetwayLvar.Value) ?? Sync.GsxJetwayPresence.Read(_api.Mirror.Services, (int)_jetwayLvar.Value)) is { Exists: false } noJetway)
            {
                // GSX's service list first, the jetway LVAR only without it (GsxJetwayPresence,
                // 2026-12-09). Refuse instead of "succeeding" invisibly.
                return new(
                    GsxServiceCallStatus.NotCallable,
                    $"There is no jetway at this stand ({noJetway.Source}) — try gsx.requestStairs.");
            }

            // Ground prep owns the connect step while it is running — yielding avoids a second
            // writer racing the coordinator's own trigger/verify cycle.
            if (GroundPrepOwnsJetwayStairs())
            {
                return new(
                    GsxServiceCallStatus.NotCallable,
                    "Ground preparation is still running — the jetway/stairs are connected "
                    + "automatically once it reaches that step.");
            }
        }

        // Issue #169: a hail/command that calls Boarding or Refueling first starts the cycle
        // (pax target armed from THIS plan), after the plan gate above and before any GSX
        // state check — a refusal here must read as "load the OFP", not "not callable".
        if (await StartCycleForAsync(action, cancellationToken).ConfigureAwait(false) is { } startRefusal)
        {
            return startRefusal;
        }

        var service = _api.Mirror.Services.GetValueOrDefault(serviceId);
        if (action == GsxServiceAction.RequestGpu
            && (service is null || service.State is GsxServiceState.NotAvailable or GsxServiceState.Bypassed))
        {
            // Issue #170: no GSX GPU at this stand — the ProSim unit answers the hail instead.
            return await ConnectProsimGpuAsync(
                service is null ? "GSX offers no GPU service at this stand" : $"GSX reports its GPU as {service.SemanticState ?? service.State.ToString()}",
                cancellationToken).ConfigureAwait(false);
        }

        if (service is null)
        {
            return new(
                GsxServiceCallStatus.NotCallable,
                $"GSX does not offer {display} in the current gate context.");
        }

        // Fuel top-up (2026-09-19, real-world SOP): the crew raised the block fuel AFTER the
        // truck completed. A completed Refueling is not "already satisfied" when the fuel on
        // board is short of the current figure — the cycle is re-armed and the truck ordered
        // again. GSX allows a second refuel; the refuel sync latches the new target on the
        // new Active edge.
        if (action == GsxServiceAction.RequestRefuel
            && !_lifecycle.IsPending(serviceId)
            && (service.State == GsxServiceState.Completed || _lifecycle.IsCompleted(serviceId)))
        {
            return await RequestRefuelTopUpAsync(service, display, cancellationToken).ConfigureAwait(false);
        }

        // The jetway/stairs trigger is a TOGGLE: Active/Completed means connected — never
        // re-fire (that would retract it). For plain services those states mean the request
        // already holds. Either way: AlreadySatisfied.
        switch (service.State)
        {
            case GsxServiceState.Requested:
                return new(GsxServiceCallStatus.AlreadySatisfied, $"{display} is already requested — crew en route.");
            case GsxServiceState.Active:
                return IsToggle(action)
                    ? new(GsxServiceCallStatus.AlreadySatisfied, $"The {display} is already connected.")
                    : new(GsxServiceCallStatus.AlreadySatisfied, $"{display} is already in progress.");
            case GsxServiceState.Completed:
                return IsToggle(action)
                    ? new(GsxServiceCallStatus.AlreadySatisfied, $"The {display} is already connected.")
                    : new(GsxServiceCallStatus.AlreadySatisfied, $"{display} has already completed this turnaround.");
            case GsxServiceState.Bypassed:
                return new(GsxServiceCallStatus.NotCallable, $"GSX has bypassed {display} this turnaround.");
        }

        if (_lifecycle.IsPending(serviceId))
        {
            return new(GsxServiceCallStatus.AlreadySatisfied, $"{display} has already been called — awaiting GSX.");
        }

        if (!IsToggle(action) && _lifecycle.IsCompleted(serviceId))
        {
            // A completion the startup resync only assumed never stands in the crew's way
            // (EHAM 2026-11-01): forget the seed and call the service as a fresh cycle.
            if (_lifecycle.IsSeededOnly(serviceId))
            {
                _lifecycle.Unseed(serviceId);
                _logger.LogInformation("GSX {Service}: the crew's call overrides the startup-resync seed", display);
            }
            else
            {
                return new(GsxServiceCallStatus.AlreadySatisfied, $"{display} has already completed this turnaround.");
            }
        }

        // Tankering pre-skip on the command path (ticket t-20260929-1933, 2026-09-28 EDDN):
        // the sequencer has refused to order the truck when the FOB already meets the plan
        // since #117, but "confirm fuel" / "request refuel" (voice, web, API) went straight
        // to GSX — the truck animated for five minutes, the sync moved no fuel and the crew
        // then announced "refueling complete, 9.6 tonnes" for a 4,800 kg plan. Same rule,
        // same wording, and the prelim-loadsheet edge the missing refuel-active edge would
        // have raised.
        if (action == GsxServiceAction.RequestRefuel && TankeringSkipReason() is { } tankering)
        {
            RecordDecision("skip Refueling", tankering);
            RecordDecision("refuel skipped for tankering", "preliminary loadsheet trigger raised in place of the refuel-active edge");
            _groundOpsSignals.RaiseRefuelServiceActive();
            // The request still stands as the crew's confirmation of the figure — the
            // onFuelConfirmed hold must not re-offer a truck the plan does not need.
            ConfirmCurrentFigure("request");
            return new(GsxServiceCallStatus.AlreadySatisfied, $"{display} is not needed — {tankering}.");
        }

        if (service.State != GsxServiceState.Callable)
        {
            return new(
                GsxServiceCallStatus.NotCallable,
                $"{display} is not callable right now (GSX reports '{service.SemanticState ?? "unknown"}').");
        }

        if (!service.CanTrigger)
        {
            return new(
                GsxServiceCallStatus.NotCallable,
                $"GSX reports {display} cannot be triggered right now.");
        }

        var outcome = await DispatchAsync(serviceId, display, cancellationToken).ConfigureAwait(false);
        if (action == GsxServiceAction.RequestRefuel && outcome.Status == GsxServiceCallStatus.Called)
        {
            // A direct refuel request IS the crew's confirmation of the current figure — it
            // releases the onFuelConfirmed hold so the sequencer never re-offers the truck.
            ConfirmCurrentFigure("request");
        }
        return outcome;
    }

    /// <summary>Second Refueling call in one turnaround: only when the fuel on board is short
    /// of the effective figure (25 kg tolerance, the tankering rule); otherwise the completed
    /// refuel stands.</summary>
    private async Task<GsxServiceCallOutcome> RequestRefuelTopUpAsync(
        GsxServiceInfo service,
        string display,
        CancellationToken cancellationToken)
    {
        var figure = EffectiveFigure();
        var fob = _fuelTotal.Value;
        if (!figure.HasValue)
        {
            return new(GsxServiceCallStatus.AlreadySatisfied, $"{display} has already completed this turnaround.");
        }

        if (fob >= figure.Kg - RefuelCore.TankeringToleranceKg)
        {
            return new(
                GsxServiceCallStatus.AlreadySatisfied,
                $"{display} has already completed — {fob:F0} kg on board meets the {figure.Kg:F0} kg figure; no top-up needed.");
        }

        if (service.State != GsxServiceState.Callable || !service.CanTrigger)
        {
            return new(
                GsxServiceCallStatus.NotCallable,
                $"GSX still reports the previous refuel finishing ('{service.SemanticState ?? service.State.ToString()}') — request the top-up again in a moment.");
        }

        _lifecycle.RearmCycle(GsxServiceIds.Refueling);
        RecordDecision(
            "refuel top-up",
            $"FOB {fob:F0} kg is below the {figure.Kg:F0} kg figure ({SourceLabel(figure.Source)}) after a completed refuel — Refueling re-called");

        var outcome = await DispatchAsync(GsxServiceIds.Refueling, display, cancellationToken).ConfigureAwait(false);
        if (outcome.Status == GsxServiceCallStatus.Called)
        {
            ConfirmCurrentFigure("top-up");
            return new(GsxServiceCallStatus.Called, $"Top-up requested — {fob:F0} kg on board, {figure.Kg:F0} kg ordered.");
        }
        return outcome;
    }

    private void ConfirmCurrentFigure(string source)
    {
        var figure = EffectiveFigure();
        if (figure.HasValue && !_fuelConfirmation.Confirmed)
        {
            _fuelConfirmation.Confirm(figure.Kg, source);
            RecordDecision("fuel confirmed", $"{figure.Kg:F0} kg ({SourceLabel(figure.Source)}) implied by the refuel {source}");
        }
    }

    /// <summary>Retract path for the operate toggles: only a service currently reading
    /// Active/Completed (connected) may be triggered — anything else means the requested state
    /// (retracted) already holds.</summary>
    private async Task<GsxServiceCallOutcome> RetractAsync(
        string serviceId,
        string display,
        CancellationToken cancellationToken)
    {
        var service = _api.Mirror.Services.GetValueOrDefault(serviceId);
        if (service is null || service.State is not (GsxServiceState.Active or GsxServiceState.Completed))
        {
            return new(GsxServiceCallStatus.AlreadySatisfied, $"The {display} is not connected — nothing to retract.");
        }

        if (!service.CanTrigger)
        {
            // Spec §3: retract via trigger only when canTrigger; the gate-menu operate intent
            // is the manual fallback.
            return new(
                GsxServiceCallStatus.NotCallable,
                $"GSX cannot retract the {display} right now — use the GSX gate menu.");
        }

        // One retraction owner (issue #225): the jetway service holds the per-cycle
        // "retraction sent" latch it shares with the beacon sequence, the on-final hook and
        // the stairs-after-departure step, so the crew's "retract jetway" at the same moment
        // never toggles a retraction already on its way back ON. (Before this the command
        // went out as a WATCHED call — the connect predicate read the still-connected service
        // as "confirmed" at once, and a retry-once could re-fire it.)
        var dispatch = await _jetwayRetraction
            .RetractAsync(serviceId, CallSource, cancellationToken)
            .ConfigureAwait(false);
        return dispatch.Status switch
        {
            GsxTriggerDispatchStatus.Dispatched => new(
                GsxServiceCallStatus.Called,
                $"{Capitalize(display)} retracting — GSX has the request."),
            GsxTriggerDispatchStatus.Busy when string.Equals(
                    dispatch.BusyServiceId, serviceId, StringComparison.OrdinalIgnoreCase)
                => new(GsxServiceCallStatus.AlreadySatisfied, $"The {display} retraction is already under way — give GSX a moment."),
            GsxTriggerDispatchStatus.Busy => new(
                GsxServiceCallStatus.NotCallable,
                $"Waiting for GSX to confirm {dispatch.BusyServiceId ?? "another service"} — "
                + "one call goes out at a time; try again in a few seconds."),
            _ => new(GsxServiceCallStatus.Rejected, $"GSX rejected the call ({dispatch.RejectCode ?? "unknown"})."),
        };
    }

    private async Task<GsxServiceCallOutcome> DispatchAsync(
        string serviceId,
        string display,
        CancellationToken cancellationToken)
    {
        // Retry-once (#76): an on-demand call has no sequencer re-offering it, so a silent
        // drop gets one automatic re-send before the user is told to try again.
        var dispatch = await _slot
            .TryDispatchAsync(
                new GsxTriggerRequest(serviceId, "command") { RetryOnce = true },
                cancellationToken)
            .ConfigureAwait(false);
        return dispatch.Status switch
        {
            GsxTriggerDispatchStatus.Dispatched => new(
                GsxServiceCallStatus.Called,
                $"{Capitalize(display)} requested — awaiting GSX confirmation."),
            GsxTriggerDispatchStatus.Busy when string.Equals(
                    dispatch.BusyServiceId, serviceId, StringComparison.OrdinalIgnoreCase)
                => new(GsxServiceCallStatus.AlreadySatisfied, $"{Capitalize(display)} has already been called — awaiting GSX."),
            GsxTriggerDispatchStatus.Busy => new(
                GsxServiceCallStatus.NotCallable,
                $"Waiting for GSX to confirm {dispatch.BusyServiceId ?? "another service"} — "
                + "one call goes out at a time; try again in a few seconds."),
            _ => new(GsxServiceCallStatus.Rejected, $"GSX rejected the call ({dispatch.RejectCode ?? "unknown"})."),
        };
    }

    /// <summary>Connect requests yield to the ground-prep coordinator only while it is actually
    /// in its window (Preflight/ColdAndDark with the auto-connect feature on) — PrepComplete is
    /// also false in unrelated phases (it resets after flight), which must not block an arrival
    /// jetway call.</summary>
    private bool GroundPrepOwnsJetwayStairs()
    {
        var options = _options.CurrentValue;
        return options.AutomationEnabled
            && options.AutoConnectJetwayOrStairs
            && !_groundPrep.PrepComplete
            && _flightPhase.CurrentPhase.IsAtGate();
    }

    private static bool IsToggle(GsxServiceAction action)
        => action is GsxServiceAction.RequestJetway or GsxServiceAction.RequestStairs;

    private static string ServiceIdFor(GsxServiceAction action) => action switch
    {
        GsxServiceAction.RequestRefuel => GsxServiceIds.Refueling,
        GsxServiceAction.RequestCatering => GsxServiceIds.Catering,
        GsxServiceAction.RequestBoarding => GsxServiceIds.Boarding,
        GsxServiceAction.RequestDeboarding => GsxServiceIds.Deboarding,
        GsxServiceAction.RequestJetway => JetwayServiceId,
        GsxServiceAction.RequestStairs => StairsServiceId,
        GsxServiceAction.RequestGpu => GsxServiceIds.Gpu,
        GsxServiceAction.RequestDeice => GsxServiceIds.DeIce,
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "No direct service id."),
    };

    private static string DisplayNameFor(GsxServiceAction action) => action switch
    {
        GsxServiceAction.RequestRefuel => "refueling",
        GsxServiceAction.RequestCatering => "catering",
        GsxServiceAction.RequestBoarding => "boarding",
        GsxServiceAction.RequestDeboarding => "deboarding",
        GsxServiceAction.RequestJetway => "jetway",
        GsxServiceAction.RequestStairs => "stairs",
        GsxServiceAction.RequestGpu => "the GPU",
        GsxServiceAction.DisconnectGpu => "the GPU",
        GsxServiceAction.RequestDeice => "de-icing",
        _ => action.ToString(),
    };

    private static string Capitalize(string text)
        => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private static string Decapitalize(string text)
        => text.Length == 0 ? text : char.ToLowerInvariant(text[0]) + text[1..];
}
