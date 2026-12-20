using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx.Automation;
using ProsimCompanion.Gsx.Services;

namespace ProsimCompanion.Gsx.Sync;

/// <summary>
/// Progressive boarding sync, the predecessors' seat-map model: the planned map comes from
/// <c>efb.passengers.booked.string</c>; as GSX's boarded counter
/// (<c>L:FSDT_GSX_NUMPASSENGERS_BOARDING_TOTAL</c> — live count; <c>NUMPASSENGERS</c> is the
/// planned total, smoke-test verified) rises, planned seats fill in order and the occupation
/// string is written back — ProSim derives zone loads and CG from it, so partial loads stay
/// CG-realistic by construction. Cargo follows GSX's percentage against the planned cargo
/// weight. Falls back to capacity-proportional zone amounts when no booked seat map exists.
/// EFB boarding status is kept in step ("inProg"/"completed").
///
/// Deboarding mirrors in reverse (predecessor semantics: DEBOARDING_TOTAL counts UP as pax
/// leave): seats empty from the FRONT of the cabin, cargo drains by GSX's unload percentage,
/// and completion reconciles to an empty aircraft. The raw counters stay decision-logged so
/// live sessions keep teaching us their shape.
/// </summary>
public sealed class GsxBoardingSync : IDisposable
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    private readonly GsxServiceLifecycleTracker _lifecycle;
    private readonly Core.EventLog.JsonlEventLog? _eventLog;
    private readonly GsxProsimWriter _writer;
    private readonly IOptionsMonitor<GsxOptions> _options;
    private readonly GsxDiagnosticsStore _diagnostics;
    private readonly IGsxFlightPlanStatus _flightPlan;
    private readonly ILogger<GsxBoardingSync> _logger;
    private readonly IDataRefSubscription<double> _plannedTotalLvar;
    private readonly IDataRefSubscription<double> _boardedLvar;
    private readonly IDataRefSubscription<double> _cargoPercent;
    private readonly IDataRefSubscription<double> _deboardTotal;
    private readonly IDataRefSubscription<double> _deboardCargoPercent;
    private readonly IDataRefSubscription<string?> _bookedSeatString;
    private readonly IDataRefSubscription<string?> _seatOccupationString;
    private readonly IDataRefSubscription<int>[] _zoneCapacities;
    private readonly IDataRefSubscription<double> _plannedCargo;
    private readonly IDataRefSubscription<double> _cargoFwdCapacity;
    private readonly IDataRefSubscription<double> _cargoAftCapacity;
    private readonly Timer _timer;
    private volatile bool _boardingActive;
    private volatile bool _pendingPlanArm;
    private volatile bool _deboardingActive;
    private bool[] _plannedMap = [];
    private bool[] _boardedMap = [];
    private bool _seatMapMode;
    private int _lastWrittenBoarded = -1;
    private double _lastWrittenCargoPct = -1;
    private bool[] _deboardMap = [];
    private int _deboardStartCount;
    private int _lastWrittenDeboard = -1;
    private double _lastWrittenDeboardCargoPct = -1;
    private GsxBoardingCountersView? _lastPublishedCounters;
    private int _ticking;

    public GsxBoardingSync(
        GsxServiceLifecycleTracker lifecycle,
        IProsimDataRefs prosim,
        ISimVars simVars,
        GsxProsimWriter writer,
        IGsxFlightPlanStatus flightPlan,
        IOptionsMonitor<GsxOptions> options,
        GsxDiagnosticsStore diagnostics,
        ILogger<GsxBoardingSync> logger,
        Core.EventLog.JsonlEventLog? eventLog = null)
    {
        _lifecycle = lifecycle;
        _eventLog = eventLog;
        ArgumentNullException.ThrowIfNull(lifecycle);
        ArgumentNullException.ThrowIfNull(prosim);
        ArgumentNullException.ThrowIfNull(simVars);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(flightPlan);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(logger);

        _writer = writer;
        _flightPlan = flightPlan;
        _options = options;
        _diagnostics = diagnostics;
        _logger = logger;

        // Counter semantics per the 2026-08-02 live session: NUMPASSENGERS holds the planned
        // total from the start; BOARDING_TOTAL counts up progressively as pax walk aboard.
        _plannedTotalLvar = simVars.Subscribe(GsxLvarNames.NumPassengers);
        _boardedLvar = simVars.Subscribe(GsxLvarNames.NumPassengersBoardingTotal);
        _cargoPercent = simVars.Subscribe(GsxLvarNames.BoardingCargoPercent);
        _deboardTotal = simVars.Subscribe(GsxLvarNames.NumPassengersDeboardingTotal);
        _deboardCargoPercent = simVars.Subscribe(GsxLvarNames.DeboardingCargoPercent);

        _bookedSeatString = prosim.Subscribe(ProsimDataRefNames.PaxBookedString);
        _seatOccupationString = prosim.Subscribe(ProsimDataRefNames.PaxSeatOccupationString);
        _zoneCapacities =
        [
            prosim.Subscribe(ProsimDataRefNames.PaxZone1Capacity),
            prosim.Subscribe(ProsimDataRefNames.PaxZone2Capacity),
            prosim.Subscribe(ProsimDataRefNames.PaxZone3Capacity),
            prosim.Subscribe(ProsimDataRefNames.PaxZone4Capacity),
        ];
        _plannedCargo = prosim.Subscribe(ProsimDataRefNames.EfbPlannedCargoKg);
        _cargoFwdCapacity = prosim.Subscribe(ProsimDataRefNames.CargoForwardCapacity);
        _cargoAftCapacity = prosim.Subscribe(ProsimDataRefNames.CargoAftCapacity);

        lifecycle.ServiceEvent += OnServiceEvent;
        _timer = new Timer(_ => _ = TickAsync(), null, TickInterval, TickInterval);
    }

    public void Dispose()
    {
        _timer.Dispose();
        _plannedTotalLvar.Dispose();
        _boardedLvar.Dispose();
        _cargoPercent.Dispose();
        _deboardTotal.Dispose();
        _deboardCargoPercent.Dispose();
        _bookedSeatString.Dispose();
        _seatOccupationString.Dispose();
        foreach (var zone in _zoneCapacities)
        {
            zone.Dispose();
        }
        _plannedCargo.Dispose();
        _cargoFwdCapacity.Dispose();
        _cargoAftCapacity.Dispose();
    }

    private bool Enabled => _options.CurrentValue.AutomationEnabled && _options.CurrentValue.BoardingSyncEnabled;

    /// <summary>Planned pax total from GSX's counter LVAR (armed by the automation with the
    /// booked manifest); null while unarmed. Cached reads only — added for the status API.</summary>
    public int? PaxTotal
    {
        get
        {
            var total = (int)_plannedTotalLvar.Value;
            return total > 0 ? total : null;
        }
    }

    /// <summary>Pax boarded so far per GSX's live boarding counter; null while the planned
    /// total is unknown (the counter alone means nothing).</summary>
    public int? PaxBoarded => PaxTotal is null ? null : (int)_boardedLvar.Value;

    /// <summary>Passengers still aboard while a deboard runs: planned total minus GSX's
    /// cumulative (up-counting by design) DEBOARDING_TOTAL. Null outside a deboarding session —
    /// the boarding counter freezes then, which left the Stream Deck deboard key stuck at
    /// total/total (issue #37).</summary>
    public int? PaxRemaining
    {
        get
        {
            if (!_deboardingActive || PaxTotal is not int total)
            {
                return null;
            }

            return Math.Max(0, total - (int)_deboardTotal.Value);
        }
    }

    private void OnServiceEvent(string serviceId, GsxServiceLifecycleEvent lifecycleEvent)
    {
        if (serviceId.Equals("Boarding", StringComparison.OrdinalIgnoreCase))
        {
            switch (lifecycleEvent)
            {
                case GsxServiceLifecycleEvent.Active when Enabled:
                    // Plan gate on ARMING (issue #60): a GSX-side boarding request with no
                    // flight plan must not latch OFP-derived seat maps/cargo — the sync holds
                    // and arms from the tick once a plan arrives. Deboarding (arrival flow,
                    // nothing OFP-derived to latch) is deliberately never plan-gated.
                    if (BoardingCore.ShouldHoldForPlan(
                        _options.CurrentValue.RequireOfpBeforeDeparture,
                        _flightPlan.FlightPlanAvailable))
                    {
                        _pendingPlanArm = true;
                        RecordDecision(
                            "boarding sync",
                            "GSX is boarding without a flight plan — sync holds until one arrives "
                            + "(gsx.requireOfpBeforeDeparture); no manifest latched");
                        break;
                    }

                    StartBoarding();
                    break;

                case GsxServiceLifecycleEvent.Completed when _pendingPlanArm:
                    _pendingPlanArm = false;
                    RecordDecision("boarding sync", "GSX boarding completed while holding for a flight plan — no pax/cargo were loaded");
                    break;

                case GsxServiceLifecycleEvent.Completed when _boardingActive:
                    _boardingActive = false;
                    _ = FinalizeBoardingAsync();
                    break;

                case GsxServiceLifecycleEvent.CompletedNow:
                    _ = CompleteNowAsync();
                    break;
            }
        }
        else if (serviceId.Equals("Deboarding", StringComparison.OrdinalIgnoreCase))
        {
            switch (lifecycleEvent)
            {
                case GsxServiceLifecycleEvent.Active when DeboardEnabled:
                    StartDeboarding();
                    break;

                case GsxServiceLifecycleEvent.Completed when _deboardingActive:
                    _deboardingActive = false;
                    _ = FinalizeDeboardingAsync();
                    break;
            }
        }
    }

    private bool DeboardEnabled => Enabled && _options.CurrentValue.DeboardingSyncEnabled;

    /// <summary>The deboard map starts from the CURRENT occupation (what actually boarded),
    /// and drains from the front as GSX's up-counting DEBOARDING_TOTAL rises.</summary>
    private void StartDeboarding()
    {
        _deboardMap = SeatMap.Parse(_seatOccupationString.Value);
        _deboardStartCount = _deboardMap.Count(seat => seat);
        _lastWrittenDeboard = -1;
        _lastWrittenDeboardCargoPct = -1;
        _deboardingActive = true;
        RecordDecision("deboarding sync", $"activated — {_deboardStartCount} pax aboard to deboard");
    }

    private void StartBoarding()
    {
        _boardingActive = true;
        _lastWrittenBoarded = -1;
        _lastWrittenCargoPct = -1;
        _seatMapMode = false;
        _plannedMap = [];
        _boardedMap = [];

        RecordDecision("boarding sync", $"activated — GSX planned {_plannedTotalLvar.Value:F0} pax");
        _ = _writer.WriteAsync(ProsimDataRefNames.EfbBoardingStatus.Name, "inProg");
    }

    /// <summary>
    /// Establishes the planned seat map: the OFP-derived booked string when present, otherwise a
    /// synthesized capacity-proportional map from GSX's planned count (written back to the
    /// booked dataref so ProSim's manifest agrees). Zone-amount writes are gone for good — those
    /// datarefs are read-only (owner-verified CanWrite=False); the seat-occupation string is the
    /// only real loading path, exactly as the predecessor did it.
    /// </summary>
    private async Task<bool> EnsureMapsAsync()
    {
        if (_seatMapMode)
        {
            return true;
        }

        var booked = SeatMap.Parse(_bookedSeatString.Value);
        if (booked.Any(seat => seat))
        {
            _plannedMap = booked;
            _boardedMap = new bool[booked.Length];
            _seatMapMode = true;
            RecordDecision("boarding sync", $"seat-map mode — {booked.Count(s => s)} booked seats from the EFB manifest");
            return true;
        }

        var planned = (int)_plannedTotalLvar.Value;
        var capacities = _zoneCapacities.Select(zone => zone.Value).ToArray();
        if (planned <= 0 || capacities.Sum() <= 0)
        {
            RecordDecision("boarding sync", "waiting for pax data (no booked map, GSX planned count/zone capacities not ready)");
            return false;
        }

        _plannedMap = SeatMap.SynthesizeBooked(planned, capacities);
        _boardedMap = new bool[_plannedMap.Length];
        _seatMapMode = true;
        RecordDecision("boarding sync", $"seat-map mode — synthesized {planned} booked seats (capacity-proportional, randomized within zones; no OFP manifest)");
        _ = await _writer.WriteAsync(ProsimDataRefNames.PaxBookedString.Name, SeatMap.Build(_plannedMap)).ConfigureAwait(false);
        return true;
    }

    private async Task TickAsync()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
        {
            return;
        }

        try
        {
            // The tick's what-to-sync decisions are the pure core (campaign #78); this shell
            // performs the writes and tracks their success.
            var plan = BoardingCore.PlanTick(new BoardingCore.TickInputs(
                BoardingActive: _boardingActive,
                PendingPlanArm: _pendingPlanArm,
                DeboardingActive: _deboardingActive,
                Enabled: Enabled,
                DeboardEnabled: DeboardEnabled,
                PlanAvailable: _flightPlan.FlightPlanAvailable,
                BoardedCounter: (int)_boardedLvar.Value,
                LastWrittenBoarded: _lastWrittenBoarded,
                CargoPercent: _cargoPercent.Value,
                LastWrittenCargoPct: _lastWrittenCargoPct,
                DeboardCounter: (int)_deboardTotal.Value,
                LastWrittenDeboard: _lastWrittenDeboard,
                HaveDeboardMap: _deboardMap.Length > 0,
                DeboardStartCount: _deboardStartCount,
                DeboardCargoPercent: _deboardCargoPercent.Value,
                LastWrittenDeboardCargoPct: _lastWrittenDeboardCargoPct));

            if (plan.ArmBoardingNow)
            {
                _pendingPlanArm = false;
                RecordDecision("boarding sync", "flight plan arrived mid-service — arming now");
                StartBoarding();
            }

            if (plan.SyncBoardedSeats && await EnsureMapsAsync().ConfigureAwait(false))
            {
                await WriteBoardedAsync((int)_boardedLvar.Value).ConfigureAwait(false);
            }

            if (plan.SyncBoardingCargo)
            {
                await WriteCargoAsync(_cargoPercent.Value).ConfigureAwait(false);
            }

            if (plan.SyncDeboardedSeats)
            {
                // Raw counters stay visible for semantics verification (first live run).
                _logger.LogDebug(
                    "Deboarding counters: NUMPASSENGERS={Planned}, DEBOARD_TOTAL={Deboarded}, CARGO%={CargoPct}",
                    _plannedTotalLvar.Value,
                    (int)_deboardTotal.Value,
                    _deboardCargoPercent.Value);
                await WriteDeboardedAsync((int)_deboardTotal.Value).ConfigureAwait(false);
            }

            if (plan.SyncDeboardCargo)
            {
                _lastWrittenDeboardCargoPct = _deboardCargoPercent.Value;
                await WriteCargoAsync(plan.DeboardRemainingCargoPercent).ConfigureAwait(false);
            }

            PublishCounters();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Boarding sync tick failed");
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
        }
    }

    /// <summary>
    /// GSX reports the boarding complete with nobody on board (rc.21, DH; flight of
    /// 2026-12-19: "Complete now" in the GSX menu on a boarding that stayed requested, so no
    /// active phase and no passenger was seated). "Complete now" is the pilot's order to end
    /// the boarding: every booked passenger is seated at once and the cargo goes to 100 %, on
    /// the path a normal boarding ends on (<see cref="FinalizeBoardingAsync"/>), so the
    /// loadsheet and the zero-fuel weight are right. The tracker gets the number seated; with
    /// none it keeps the boarding open (the safety net).
    /// </summary>
    private async Task CompleteNowAsync()
    {
        var booked = 0;
        var seated = 0;
        try
        {
            var holdForPlan = BoardingCore.ShouldHoldForPlan(
                _options.CurrentValue.RequireOfpBeforeDeparture, _flightPlan.FlightPlanAvailable);
            if (BoardingCore.SeatOnCompleteNow(Enabled, holdForPlan))
            {
                _pendingPlanArm = false;
                if (!_boardingActive)
                {
                    StartBoarding();
                }

                // Off before the writes: the 1 Hz tick must not write a counter of GSX over them.
                _boardingActive = false;
                (booked, seated) = await FinalizeBoardingAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Boarding 'complete now': the passengers could not be seated");
            seated = 0;
        }

        RecordDecision(
            "boarding sync",
            seated > 0
                ? $"GSX completed the boarding with nobody on board ('Complete now') — {seated} of {booked} booked passengers seated at once, cargo 100%"
                : "GSX completed the boarding with nobody on board ('Complete now') — no passenger could be seated; boarding stays open");
        _eventLog?.Record("boarding.completed-now", new { booked, seated });
        _lifecycle.BoardingSeated(seated);
    }

    /// <returns>The booked seats and the seats that are taken in ProSim now (0 when the seat
    /// map could not be made or the write failed).</returns>
    private async Task<(int Booked, int Seated)> FinalizeBoardingAsync()
    {
        var planned = (int)_plannedTotalLvar.Value;
        var final = planned;
        var seated = 0;
        if (await EnsureMapsAsync().ConfigureAwait(false))
        {
            var outcome = BoardingCore.Reconcile(
                _plannedMap.Count(seat => seat), planned, _lastWrittenBoarded, _plannedMap.Length);
            final = outcome.FinalCount;
            if (outcome.Differs)
            {
                await AdoptBoardedCountAsync(outcome).ConfigureAwait(false);
            }
            else
            {
                await WriteBoardedAsync(final).ConfigureAwait(false);
            }

            // The write took (WriteBoardedAsync keeps the count only then).
            seated = _lastWrittenBoarded == final ? _boardedMap.Count(seat => seat) : 0;
        }
        await WriteCargoAsync(100).ConfigureAwait(false);
        await _writer.WriteAsync(ProsimDataRefNames.EfbBoardingStatus.Name, "completed").ConfigureAwait(false);
        RecordDecision("boarding sync", $"completed — reconciled at {final} pax, cargo 100%");
        return (_plannedMap.Count(seat => seat), seated);
    }

    /// <summary>
    /// GSX boarded another number than the manifest: the boarded count wins (2026-12-09). More
    /// than booked — the extra passengers get free seats; fewer — the seats nobody took stay
    /// empty. The booked string is then written to match the occupation, so everything that
    /// reads either (the final loadsheet and its LMC from ProSim's zone loads, the deboard
    /// target, a restart's "everybody aboard" proof) sees one figure.
    /// </summary>
    private async Task AdoptBoardedCountAsync(BoardingCore.BoardingReconciliation outcome)
    {
        if (outcome.FinalCount > outcome.ManifestCount)
        {
            SeatMap.BookExtra(_plannedMap, outcome.FinalCount - outcome.ManifestCount);
        }

        await WriteBoardedAsync(outcome.FinalCount).ConfigureAwait(false);
        _plannedMap = [.. _boardedMap];
        await _writer.WriteAsync(ProsimDataRefNames.PaxBookedString.Name, SeatMap.Build(_plannedMap)).ConfigureAwait(false);
        RecordDecision(
            "boarding sync",
            $"GSX boarded {outcome.FinalCount} passengers, the manifest had {outcome.ManifestCount} — "
            + "the boarded count is used from here (seat map, loadsheet, deboarding)");
    }

    /// <summary>Empties seats front-first until remaining = start − deboarded, writing the
    /// occupation string back so ProSim's zone loads and CG track the deboard.</summary>
    private async Task WriteDeboardedAsync(int deboardedCount)
    {
        var targetRemaining = Math.Max(0, _deboardStartCount - deboardedCount);
        var unseated = SeatMap.DrainBoarded(_deboardMap, targetRemaining);
        if (unseated > 0 || deboardedCount != _lastWrittenDeboard)
        {
            var ok = await _writer.WriteAsync(
                ProsimDataRefNames.PaxSeatOccupationString.Name,
                SeatMap.Build(_deboardMap)).ConfigureAwait(false);
            if (ok)
            {
                _lastWrittenDeboard = deboardedCount;
            }
            _logger.LogDebug(
                "Deboarding: {Deboarded} off, {Remaining} remain (-{Unseated} this update, written {Ok})",
                deboardedCount,
                targetRemaining,
                unseated,
                ok);
        }
    }

    private async Task FinalizeDeboardingAsync()
    {
        if (_deboardMap.Length > 0)
        {
            Array.Clear(_deboardMap);
            await _writer.WriteAsync(
                ProsimDataRefNames.PaxSeatOccupationString.Name,
                SeatMap.Build(_deboardMap)).ConfigureAwait(false);
        }
        await WriteCargoAsync(0).ConfigureAwait(false);
        RecordDecision("deboarding sync", "completed — aircraft empty (pax 0, cargo 0)");
    }

    private async Task WriteBoardedAsync(int boardedCount)
    {
        var seated = SeatMap.FillBoarded(_plannedMap, _boardedMap, boardedCount);
        if (seated > 0 || boardedCount != _lastWrittenBoarded)
        {
            var ok = await _writer.WriteAsync(
                ProsimDataRefNames.PaxSeatOccupationString.Name,
                SeatMap.Build(_boardedMap)).ConfigureAwait(false);
            if (ok)
            {
                _lastWrittenBoarded = boardedCount;
            }
            _logger.LogDebug(
                "Boarding: {Boarded} aboard, +{Seated} seated this update (written {Ok})",
                boardedCount,
                seated,
                ok);
        }
    }

    private async Task WriteCargoAsync(double percent)
    {
        var planned = _plannedCargo.Value;
        if (planned <= 0)
        {
            return;
        }

        var loaded = planned * Math.Clamp(percent, 0, 100) / 100.0;
        var (forward, aft) = LoadMath.SplitCargo(
            loaded,
            _cargoFwdCapacity.Value,
            _cargoAftCapacity.Value);
        var ok = await _writer.WriteAsync(ProsimDataRefNames.CargoForwardAmount.Name, forward).ConfigureAwait(false)
            & await _writer.WriteAsync(ProsimDataRefNames.CargoAftAmount.Name, aft).ConfigureAwait(false);
        if (ok)
        {
            _lastWrittenCargoPct = percent;
        }
        _logger.LogDebug("Boarding cargo {Percent}% -> fwd {Fwd:F0} kg, aft {Aft:F0} kg (written {Ok})", percent, forward, aft, ok);
    }

    /// <summary>Pushes the pax/cargo counters to the diagnostics store (Flight Status rows).
    /// All reads are cached; publishes only on change, so the idle cost is one record compare
    /// per tick. Null until GSX reports a planned pax total — the page renders "—".</summary>
    private void PublishCounters()
    {
        var target = (int)_plannedTotalLvar.Value;
        var view = target <= 0
            ? null
            : new GsxBoardingCountersView(
                target,
                (int)_boardedLvar.Value,
                (int)_deboardTotal.Value,
                Math.Round(_cargoPercent.Value),
                Math.Round(_deboardCargoPercent.Value));
        if (!Equals(view, _lastPublishedCounters))
        {
            _lastPublishedCounters = view;
            _diagnostics.UpdateBoardingCounters(view);
        }
    }

    private void RecordDecision(string action, string reason)
    {
        _logger.LogInformation("GSX {Action}: {Reason}", action, reason);
        _diagnostics.RecordDecision(new GsxDecisionView(DateTimeOffset.UtcNow, action, reason));
    }
}


