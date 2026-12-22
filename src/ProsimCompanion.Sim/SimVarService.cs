using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Aircraft;

namespace ProsimCompanion.Sim;

/// <summary>
/// The application-wide <see cref="ISimVars"/> implementation. Owns the subscription table;
/// the live SimConnect session (managed by <see cref="SimConnectService"/>) attaches as the
/// backend on connect. Mirrors the ProSim dataref service's degrade behaviour: without a
/// backend, cached values remain readable (stale-flagged).
/// </summary>
public sealed class SimVarService : ISimVars, IDataRefSubscriptionStats
{
    private readonly DataRefSubscriptionTable _table;
    private readonly ILogger<SimVarService> _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _units = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The unit each SimVar was last declared with. Kept after the last subscriber
    /// has gone: it is the unit of a write with no unit given (rc.22, EA).</summary>
    private readonly Dictionary<string, string> _declaredUnits = new(StringComparer.OrdinalIgnoreCase);
    private ISimVarBackend? _backend;

    /// <summary>The unit of an LVAR, for a read and for a write.</summary>
    public const string LvarUnit = "number";

    /// <param name="rates">The diagnostics rate registry; when supplied, every dispatched
    /// update counts one hit on the simvar feed (the SIM page's RATE readout).</param>
    public SimVarService(ILogger<SimVarService> logger, Core.Diagnostics.Metrics.RateRegistry? rates = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _table = new DataRefSubscriptionTable(
            (name, ex) => _logger.LogError(ex, "SimVar subscriber handler for {SimVar} threw", name));
        if (rates is not null)
        {
            var counter = rates[Core.Diagnostics.Metrics.RateNames.Simvars];
            _table.ValueUpdated += counter.Hit;
        }

        _table.RegistrationNeeded += (name, interval) =>
        {
            string? unit;
            ISimVarBackend? backend;
            lock (_gate)
            {
                _units.TryGetValue(name, out unit);
                backend = _backend;
            }
            if (unit is not null)
            {
                backend?.EnsureRegistered(name, unit, interval);
            }
        };
        _table.RegistrationReleased += name =>
        {
            // In the gate with the subscribe (rc.22, EA): a subscriber that came for the same
            // name after the last one went must not lose its registration and its unit to
            // this late release. The table raises the event outside its own lock.
            lock (_gate)
            {
                if (_table.ActiveRegistrations().Any(active => string.Equals(active.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    return;
                }

                _units.Remove(name);
                _backend?.Unregister(name);
            }
        };
    }

    /// <summary>The unit of a write with no unit given: "number" for an LVAR, else the unit
    /// the SimVar was declared with, else null (the write is refused). Pure.</summary>
    public static string? WriteUnitOf(string simVarName, string? declaredUnit)
    {
        ArgumentNullException.ThrowIfNull(simVarName);
        return simVarName.TrimStart().StartsWith("L:", StringComparison.OrdinalIgnoreCase) ? LvarUnit
            : string.IsNullOrWhiteSpace(declaredUnit) ? null
            : declaredUnit;
    }

    /// <inheritdoc />
    public IDataRefSubscription SubscribeDynamic(string simVarName, string unit, DataRefTier tier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(simVarName);
        ArgumentException.ThrowIfNullOrWhiteSpace(unit);

        lock (_gate)
        {
            // The first subscription for a name fixes its unit (documented on ISimVars). The
            // subscribers of one name share one registration: a second one with another unit
            // reads in the unit of the first.
            if (!_units.TryAdd(simVarName, unit) && !string.Equals(_units[simVarName], unit, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "SimVar {SimVar} is subscribed in {Unit} and is already registered in {Registered}: the values come in {Registered}",
                    simVarName, unit, _units[simVarName], _units[simVarName]);
            }
            else
            {
                _declaredUnits[simVarName] = unit;
            }

            // The table's registration event runs on this thread, inside this gate.
            return _table.Subscribe(simVarName, tier);
        }
    }

    /// <inheritdoc />
    public Task WriteAsync(string simVarName, double value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(simVarName);
        string? declared;
        lock (_gate)
        {
            _declaredUnits.TryGetValue(simVarName, out declared);
        }

        if (WriteUnitOf(simVarName, declared) is not { } unit)
        {
            SimWriteGate.EnsureAllowed(simVarName);
            throw new InvalidOperationException(
                $"SimVar '{simVarName}' has no known unit: it is no LVAR and it was never subscribed. " +
                "Write it through its SimVarRef, or give the unit - a write with a guessed unit is a wrong value in the aircraft.");
        }

        return WriteAsync(simVarName, unit, value, cancellationToken);
    }

    /// <inheritdoc />
    public async Task WriteAsync(string simVarName, string unit, double value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(unit);
        SimWriteGate.EnsureAllowed(simVarName);

        ISimVarBackend? backend;
        lock (_gate)
        {
            backend = _backend;
        }

        if (backend is null)
        {
            throw new InvalidOperationException(
                "MSFS is not connected — the SimVar write cannot be delivered. Callers should " +
                "treat this as transient and retry once SimConnect reports Connected.");
        }

        await backend.WriteValueAsync(simVarName, unit, value, cancellationToken).ConfigureAwait(false);
    }

    internal void AttachBackend(ISimVarBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);

        List<(string Name, string Unit, int IntervalMs)> registrations = [];
        lock (_gate)
        {
            _backend = backend;
            foreach (var (name, intervalMs) in _table.ActiveRegistrations())
            {
                if (_units.TryGetValue(name, out var unit))
                {
                    registrations.Add((name, unit, intervalMs));
                }
            }
        }

        foreach (var (name, unit, intervalMs) in registrations)
        {
            backend.EnsureRegistered(name, unit, intervalMs);
        }
    }

    internal void DetachBackend()
    {
        lock (_gate)
        {
            _backend = null;
        }
        _table.MarkAllStale();
    }

    internal void UpdateFromSim(string name, double value)
        => _table.UpdateValue(name, value, DateTimeOffset.UtcNow);

    /// <inheritdoc />
    public int Count => _table.Stats().Count;

    /// <inheritdoc />
    public int Stale => _table.Stats().Stale;
}

/// <summary>Transport a connected SimConnect session provides to <see cref="SimVarService"/>.</summary>
internal interface ISimVarBackend
{
    void EnsureRegistered(string simVarName, string unit, int intervalMs);
    void Unregister(string simVarName);

    /// <summary>Writes a FLOAT64 value in the unit given. Called only after the write gate has passed.</summary>
    Task WriteValueAsync(string simVarName, string unit, double value, CancellationToken cancellationToken);
}
