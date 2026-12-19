using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Arbiter;

namespace ProsimCompanion.Speech.Crew;

/// <summary>
/// Ground-crew upcalls (ADR-0006 / issue #51): crew-initiated interphone calls to the flight
/// deck — ground power connected, chocks in place, refueling complete (with the fuel figure),
/// catering complete. Delivery mirrors the purser's CAB flow on INT: optional MECH call press
/// (the ACP lamp is the flight-deck cue), wait for an INT receive latch or the grace, then
/// speak in the GroundCrew role. Each call fires once per ground-ops cycle; edges are
/// baselined on first observation so a mid-turnaround app restart (startup resync) never
/// replays calls for state that already held. Detect-and-report plus the allow-listed MECH
/// call press — nothing else is written.
/// </summary>
public sealed class GroundCrewUpcallService : Core.Hosting.IStartupModule, IDisposable
{
    private readonly IProsimDataRefs _dataRefs;
    private readonly GsxDiagnosticsStore _diagnostics;
    private readonly GroundOpsSignals _signals;
    private readonly IFlightPhaseSource _flight;
    private readonly ISpeechArbiter _arbiter;
    private readonly IAcpChannel _acp;
    private readonly IOptionsMonitor<GroundCrewOptions> _options;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<GroundCrewUpcallService> _logger;
    private readonly IEfbInitOverrides? _initOverrides;
    private readonly OfpStore? _ofp;
    private readonly RefuelShortfallStore? _refuelShortfall;
    private readonly CancellationTokenSource _shutdown = new();

    // Boarding completed and the fuel warning has not been decided yet (rc.20, CC); the tick decides.
    private volatile bool _boardingCompletedPending;

    // The ground-voices master (gsx.groundVoicesEnabled, 2026-11-14); absent (tests) = on.
    private readonly IOptionsMonitor<GsxOptions>? _gsxOptions;

    private bool GroundVoicesOn => _gsxOptions?.CurrentValue.GroundVoicesEnabled != false;

    private IDataRefSubscription<bool>? _groundPower;
    private IDataRefSubscription<bool>? _chocks;
    private IDataRefSubscription<double>? _fuelTotal;

    private Timer? _timer;
    private volatile bool _busy;
    private GroundUpcallCore.UpcallState _state = GroundUpcallCore.UpcallState.Initial;

    public GroundCrewUpcallService(
        IProsimDataRefs dataRefs,
        GsxDiagnosticsStore diagnostics,
        GroundOpsSignals signals,
        IFlightPhaseSource flight,
        ISpeechArbiter arbiter,
        IAcpChannel acp,
        IOptionsMonitor<GroundCrewOptions> options,
        JsonlEventLog eventLog,
        ILogger<GroundCrewUpcallService> logger,
        IEfbInitOverrides? initOverrides = null,
        OfpStore? ofp = null,
        IOptionsMonitor<GsxOptions>? gsxOptions = null,
        RefuelShortfallStore? refuelShortfall = null)
    {
        _gsxOptions = gsxOptions;
        _refuelShortfall = refuelShortfall;
        ArgumentNullException.ThrowIfNull(dataRefs);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(flight);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(acp);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _dataRefs = dataRefs;
        _diagnostics = diagnostics;
        _signals = signals;
        _flight = flight;
        _arbiter = arbiter;
        _acp = acp;
        _options = options;
        _eventLog = eventLog;
        _logger = logger;
        _initOverrides = initOverrides;
        _ofp = ofp;
    }

    public void Start()
    {
        _groundPower = _dataRefs.Subscribe(ProsimDataRefNames.GroundPower);
        _chocks = _dataRefs.Subscribe(ProsimDataRefNames.Chocks);
        _fuelTotal = _dataRefs.Subscribe(ProsimDataRefNames.FuelTotal);

        _signals.FlightCycleReset += OnFlightCycleReset;
        _signals.RefuelSkippedForTankering += OnRefuelSkippedForTankering;
        _signals.DeiceCompleted += OnDeiceCompleted;
        _signals.BoardingCompleted += OnBoardingCompleted;
        _timer = new Timer(_ => Tick(), null, 1000, 1000);
    }

    public void Dispose()
    {
        _signals.FlightCycleReset -= OnFlightCycleReset;
        _signals.RefuelSkippedForTankering -= OnRefuelSkippedForTankering;
        _signals.DeiceCompleted -= OnDeiceCompleted;
        _signals.BoardingCompleted -= OnBoardingCompleted;
        _timer?.Dispose();
        _shutdown.Cancel();
        _shutdown.Dispose();
        _groundPower?.Dispose();
        _chocks?.Dispose();
        _fuelTotal?.Dispose();
    }

    // Arrival and new-plan resets alike (ADR-0019 §6): the upcall latches are per leg.
    private void OnFlightCycleReset(FlightCycleResetKind _)
        => _state = GroundUpcallCore.OnFlightCycleReset(_state);

    private void OnBoardingCompleted() => _boardingCompletedPending = true;

    private void OnRefuelSkippedForTankering()
    {
        _state = GroundUpcallCore.OnRefuelSkippedForTankering(_state);
        _logger.LogInformation("Refuel upcall suppressed — the refuel sync skipped the transfer for tankering");
    }

    private void Tick()
    {
        try
        {
            var options = _options.CurrentValue;
            // Flight-live gate (issue #114): ProSim pushes plausible data with no MSFS session.
            if (!options.Enabled || !GroundVoicesOn || _busy || !_flight.IsLive
                || _groundPower is not { } groundPower
                || _chocks is not { } chocks
                || _fuelTotal is not { } fuelTotal)
            {
                return;
            }

            // Disconnected ProSim must never trigger calls off held-over values.
            if (groundPower.IsStale || chocks.IsStale || fuelTotal.IsStale)
            {
                return;
            }

            // Edge/window/latch policy is the pure core (campaign #78 — CabinCrewCore's
            // pattern); this shell samples datarefs and delivers the chosen call.
            var board = _diagnostics.Snapshot().ServiceBoard;
            var (nextState, call) = GroundUpcallCore.Evaluate(_state, new GroundUpcallCore.UpcallSample(
                Phase: _flight.CurrentPhase,
                GroundPower: ReadNullableBool(groundPower),
                Chocks: ReadNullableBool(chocks),
                RefuelStage: StageOf(board, GsxServiceIds.Refueling),
                CateringStage: StageOf(board, GsxServiceIds.Catering),
                CallOnGroundPower: options.CallOnGroundPower,
                CallOnChocks: options.CallOnChocks,
                CallOnRefuelComplete: options.CallOnRefuelComplete,
                CallOnCateringComplete: options.CallOnCateringComplete,
                CallOnRefuelStarted: options.CallOnRefuelStarted));
            _state = nextState;

            switch (call)
            {
                case GroundUpcallCore.UpcallKind.GroundPower:
                    Run("ground.upcall.gpu", options.GroundPowerText);
                    break;
                case GroundUpcallCore.UpcallKind.Chocks:
                    Run("ground.upcall.chocks", options.ChocksText);
                    break;
                case GroundUpcallCore.UpcallKind.RefuelComplete:
                    // The fuel check (rc.20, CC): GSX says complete, the tanks say short.
                    if (_refuelShortfall?.Current is { } shortfall)
                    {
                        _state = GroundUpcallCore.OnRefuelEndedShort(_state);
                        Run("ground.upcall.refuelShort", FillShort(options.RefuelShortText, shortfall));
                    }
                    else
                    {
                        Run("ground.upcall.refuel", FillFuel(options.RefuelCompleteText));
                    }

                    break;
                case GroundUpcallCore.UpcallKind.CateringComplete:
                    Run("ground.upcall.catering", options.CateringCompleteText);
                    break;
                case GroundUpcallCore.UpcallKind.RefuelStarted:
                    Run("ground.upcall.refuelStarted", FillPlannedFuel(options.RefuelStartedText));
                    break;
                case null when _boardingCompletedPending:
                    // Before the doors close (rc.20, CC): the fuel on board against the crew's
                    // figure or the OFP, once per cycle. The EFB planned fuel alone does not
                    // count (it can be the previous leg's, #118).
                    _boardingCompletedPending = false;
                    var figure = EffectiveBlockFuel.Resolve(_initOverrides?.Snapshot(), _ofp?.Current, 0);
                    (_state, var warn) = GroundUpcallCore.OnBoardingCompleted(
                        _state, fuelTotal.Value, figure.Kg, StageOf(board, GsxServiceIds.Refueling));
                    if (warn is not null && options.CallOnRefuelComplete && _flight.CurrentPhase.IsAtGate())
                    {
                        _eventLog.Record("fuel.short-warning", new
                        {
                            fobKg = Math.Round(warn.FobKg),
                            figureKg = Math.Round(warn.FigureKg),
                            shortKg = Math.Round(warn.ShortKg),
                            figureSource = figure.Source.ToString(),
                        });
                        Run("ground.upcall.fuelShort", FillShort(options.FuelShortWarningText, warn));
                    }

                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Ground upcall tick failed");
        }
    }

    /// <summary>GSX de-icing completed (owner request 2026-11-07, plan V3): "de-icing complete,
    /// Type four — holdover time starts now", once per treatment (since 2026-12-12; once per cycle before). Not a tick edge — the signal's
    /// fluid type rides along; the holdover card arms on the same edge.</summary>
    private void OnDeiceCompleted(int fluidType)
    {
        try
        {
            var options = _options.CurrentValue;
            if (!options.Enabled || !GroundVoicesOn || !options.CallOnDeiceComplete || !_flight.IsLive)
            {
                return;
            }

            bool speak;
            (_state, speak) = GroundUpcallCore.OnDeiceCompleted(_state);
            if (speak)
            {
                Run("ground.upcall.deice", SpokenTemplate.FillOrDrop(options.DeiceCompleteText, "{fluid}", GroundUpcallCore.FluidSpoken(fluidType)));
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "De-ice complete upcall failed");
        }
    }

    private void Run(string tag, string text)
    {
        _busy = true;
        _ = RunUpcallAsync(tag, text);
    }

    private async Task RunUpcallAsync(string tag, string text)
    {
        try
        {
            _eventLog.Record("ground.calling", new { call = tag });

            // The MECH call press flashes the ACP lamp — the flight deck's "ground wants to
            // talk" cue (ProSim's native pipeline handles lamp + audio) — then latch-or-grace
            // on the INT channel (campaign #85): a call is never lost to an unmonitored panel.
            var options = _options.CurrentValue;
            await InterphoneRing.RingAsync(_dataRefs, _acp, options.MechCall, options.RequireIntChannel, options.IntChannelGraceSeconds, _logger, "ground call", _shutdown.Token)
                .ConfigureAwait(false);

            await _arbiter.EnqueueAsync(new SpeechRequest(
                text, SpeechPriority.Normal, Ttl: TimeSpan.FromMinutes(2), Tag: tag,
                Role: SpeechRole.GroundCrew)).ConfigureAwait(false);
            _eventLog.Record("ground.upcall", new { call = tag, text });
        }
        catch (OperationCanceledException)
        {
            // shutdown — fine
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Ground upcall {Tag} failed", tag);
        }
        finally
        {
            _busy = false;
        }
    }

    private static bool? ReadNullableBool(IDataRefSubscription<bool> read)
        => read.RawValue is null ? null : read.Value;

    private static GsxServiceStage? StageOf(IReadOnlyList<GsxServiceBoardRow> board, string serviceId)
    {
        foreach (var row in board)
        {
            if (string.Equals(row.ServiceId, serviceId, StringComparison.OrdinalIgnoreCase))
            {
                return row.Stage;
            }
        }

        return null;
    }

    /// <summary>The plan the truck was sent for: INIT override, else the OFP block fuel
    /// (<see cref="EffectiveBlockFuel"/>); no plan → the clause drops.</summary>
    private string FillPlannedFuel(string template)
    {
        var kg = EffectiveBlockFuel.PlanKg(_initOverrides?.Snapshot(), _ofp?.Current);
        var tonnes = kg > 0 ? (kg / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) : null;
        return SpokenTemplate.FillOrDrop(template, "{fuel}", tonnes);
    }

    private static string FillShort(string template, RefuelShortfall shortfall)
        => template
            .Replace("{fuel}", RefuelShortfallRule.Tonnes(shortfall.FobKg), StringComparison.Ordinal)
            .Replace("{short}", RefuelShortfallRule.Tonnes(shortfall.ShortKg), StringComparison.Ordinal);

    private string FillFuel(string template)
    {
        var kg = _fuelTotal?.Value ?? 0.0;
        var tonnes = (kg / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
        return template.Replace("{fuel}", tonnes, StringComparison.Ordinal);
    }
}
