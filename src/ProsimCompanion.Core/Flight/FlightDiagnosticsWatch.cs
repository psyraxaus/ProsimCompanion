using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Core.Flight;

/// <summary>One edge of the frozen-sim suspicion.</summary>
/// <param name="Raised">True on the raise, false on the cleared edge.</param>
/// <param name="Reason"><see cref="SimFrozenCore.FuelStatic"/> or <see cref="SimFrozenCore.StateStatic"/>.</param>
/// <param name="Seconds">How long the condition had held (raise) or the episode lasted (clear).</param>
public sealed record SimFrozenEdge(bool Raised, string Reason, double Seconds);

/// <summary>
/// Pure core of the <c>sim.frozen-suspect</c> telemetry (2026-12-14, EFRO: the fuel on board
/// stood at 5,100 kg for forty minutes with the APU running, and five view presses did nothing —
/// the sim had stopped and nothing in the session said so). Two independent suspicions, each
/// with its own raise and cleared edge:
/// <list type="bullet">
/// <item><c>fuel-static</c>: the APU or an engine has run for five minutes and the fuel on
/// board has not moved at all.</item>
/// <item><c>state-static</c>: powered, and the whole flight-data sample (position, track and
/// every other value) has been bit-identical for two minutes. A quiet stand with a steady
/// feed can raise this one; it is a suspicion to read beside the pause flag, not a verdict.</item>
/// </list>
/// Telemetry only: nothing acts on it.
/// </summary>
public sealed class SimFrozenCore
{
    public const string FuelStatic = "fuel-static";
    public const string StateStatic = "state-static";

    public static readonly TimeSpan FuelWindow = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan StateWindow = TimeSpan.FromMinutes(2);

    private double? _fuel;
    private DateTimeOffset? _fuelSince;
    private DateTimeOffset? _fuelRaisedAt;

    private FlightDataSnapshot? _state;
    private DateTimeOffset? _stateSince;
    private DateTimeOffset? _stateRaisedAt;

    /// <summary>One tick. <paramref name="data"/> null (not live, no sample) ends every
    /// episode: there is nothing to judge.</summary>
    public IReadOnlyList<SimFrozenEdge> Tick(FlightDataSnapshot? data, DateTimeOffset now)
    {
        List<SimFrozenEdge>? edges = null;

        // ---- fuel-static ----
        var burning = data is not null && (data.ApuRunning || data.AnyEngineRunning) && data.FuelOnBoardKg is not null;
        if (!burning || data!.FuelOnBoardKg != _fuel)
        {
            if (_fuelRaisedAt is { } raisedAt)
            {
                (edges ??= []).Add(new SimFrozenEdge(false, FuelStatic, (now - raisedAt).TotalSeconds));
                _fuelRaisedAt = null;
            }

            _fuel = burning ? data!.FuelOnBoardKg : null;
            _fuelSince = burning ? now : null;
        }
        else if (_fuelRaisedAt is null && _fuelSince is { } since && now - since >= FuelWindow)
        {
            _fuelRaisedAt = now;
            (edges ??= []).Add(new SimFrozenEdge(true, FuelStatic, (now - since).TotalSeconds));
        }

        // ---- state-static ----
        var powered = data is not null && data.IsValid && data.AircraftPowered;
        if (!powered || data != _state)
        {
            if (_stateRaisedAt is { } raisedAt)
            {
                (edges ??= []).Add(new SimFrozenEdge(false, StateStatic, (now - raisedAt).TotalSeconds));
                _stateRaisedAt = null;
            }

            _state = powered ? data : null;
            _stateSince = powered ? now : null;
        }
        else if (_stateRaisedAt is null && _stateSince is { } since && now - since >= StateWindow)
        {
            _stateRaisedAt = now;
            (edges ??= []).Add(new SimFrozenEdge(true, StateStatic, (now - since).TotalSeconds));
        }

        return edges ?? (IReadOnlyList<SimFrozenEdge>)[];
    }
}

/// <summary>
/// Diagnostics telemetry that needs a clock and no behaviour (rc.19, 2026-12-15): the
/// <c>door.changed</c> event for every door change ProSim reports, with who made it, and the
/// <c>sim.frozen-suspect</c> edges of <see cref="SimFrozenCore"/>. One second cadence; never
/// writes to the aircraft, never speaks.
/// </summary>
public sealed class FlightDiagnosticsWatch : IHostedService, IDisposable
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(1);

    private readonly IFlightPhaseSource _flight;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<FlightDiagnosticsWatch> _logger;
    private readonly DoorStateReader? _doors;
    private readonly DoorWriteLedger? _doorWrites;
    private readonly SimSessionStore? _session;
    private readonly ISimVars? _simVars;
    private readonly DoorChangeTracker _doorChanges = new();
    private readonly SimFrozenCore _frozen = new();
    private readonly Timer _timer;
    private IDataRefSubscription<double>? _simRate;
    private int _ticking;

    public FlightDiagnosticsWatch(
        IFlightPhaseSource flight,
        JsonlEventLog eventLog,
        ILogger<FlightDiagnosticsWatch> logger,
        DoorStateReader? doors = null,
        DoorWriteLedger? doorWrites = null,
        SimSessionStore? session = null,
        ISimVars? simVars = null)
    {
        ArgumentNullException.ThrowIfNull(flight);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _flight = flight;
        _eventLog = eventLog;
        _logger = logger;
        _doors = doors;
        _doorWrites = doorWrites;
        _session = session;
        _simVars = simVars;
        _timer = new Timer(_ => Tick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _timer.Change(Period, Period);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _timer.Dispose();
        _simRate?.Dispose();
    }

    private void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
        {
            return;
        }

        try
        {
            var now = DateTimeOffset.UtcNow;
            var view = _flight.Snapshot();
            if (_doors is not null)
            {
                foreach (var change in _doorChanges.Changes(_doors.Read()))
                {
                    var source = _doorWrites?.SourceOf(change.Door, change.Open, now) ?? "external";
                    _logger.LogInformation(
                        "Door {Door} {DoorState} ({DoorSource})", change.Door, change.Open ? "opened" : "closed", source);
                    _eventLog.Record("door.changed", new { door = change.Door, open = change.Open, source });
                }
            }

            foreach (var edge in _frozen.Tick(view.IsLive ? view.Data : null, now))
            {
                var data = view.Data;
                _logger.LogInformation(
                    "Sim frozen suspicion {FrozenReason} {FrozenEdge} after {Seconds:F0} s",
                    edge.Reason, edge.Raised ? "raised" : "cleared", edge.Seconds);
                _eventLog.Record("sim.frozen-suspect", new
                {
                    state = edge.Raised ? "raised" : "cleared",
                    reason = edge.Reason,
                    seconds = Math.Round(edge.Seconds),
                    phase = view.Phase.ToString(),
                    fobKg = data?.FuelOnBoardKg,
                    apuRunning = data?.ApuRunning,
                    enginesRunning = data?.AnyEngineRunning,
                    paused = _session?.Snapshot().Paused,
                    simRate = SimRate(),
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Flight diagnostics watch tick failed");
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
        }
    }

    /// <summary>MSFS simulation rate (1 = normal), null without the Sim pillar or before the
    /// first value. Subscribed on the first tick, never in the constructor (DI guard 2026-10-19).</summary>
    private double? SimRate()
    {
        if (_simVars is null)
        {
            return null;
        }

        _simRate ??= _simVars.Subscribe(ProsimDataRefNames.SimVars.SimulationRate);
        return _simRate.LastUpdatedUtc is null ? null : _simRate.Value;
    }
}
