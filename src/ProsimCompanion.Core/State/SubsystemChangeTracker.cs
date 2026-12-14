namespace ProsimCompanion.Core.State;

/// <summary>One subsystem that moved between two snapshots of the status store.</summary>
/// <param name="Name">Subsystem name (ProSim, SimConnect, Skalarki, GSX, …).</param>
/// <param name="From">The state before, null for a subsystem seen for the first time.</param>
/// <param name="To">The state now.</param>
/// <param name="Reconnects">How many times this subsystem has come back to Connected after
/// its first connection, this app run.</param>
public sealed record SubsystemChange(string Name, string? From, string To, int Reconnects);

/// <summary>
/// Pure core of the <c>subsystem-change</c> telemetry (rc.19, 2026-12-15): which entry of the
/// status store moved, and how often each subsystem has reconnected. The
/// <c>subsystem-status</c> event keeps the whole map; this one names the edge, so a ProSim or
/// Skalarki link that drops and returns in flight is one countable line each way.
/// Not thread-safe: the caller serialises.
/// </summary>
public sealed class SubsystemChangeTracker
{
    private readonly Dictionary<string, ConnectionState> _last = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _connects = new(StringComparer.Ordinal);

    /// <summary>The entries that differ from the last call, in the snapshot's order.</summary>
    public IReadOnlyList<SubsystemChange> Changes(IReadOnlyList<KeyValuePair<string, ConnectionState>> snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        List<SubsystemChange>? changes = null;
        foreach (var (name, state) in snapshot)
        {
            var known = _last.TryGetValue(name, out var previous);
            if (known && previous == state)
            {
                continue;
            }

            if (state == ConnectionState.Connected)
            {
                _connects[name] = _connects.GetValueOrDefault(name) + 1;
            }

            _last[name] = state;
            (changes ??= []).Add(new SubsystemChange(
                name,
                known ? previous.ToString() : null,
                state.ToString(),
                Math.Max(0, _connects.GetValueOrDefault(name) - 1)));
        }

        return changes ?? (IReadOnlyList<SubsystemChange>)[];
    }

    /// <summary>Reconnect count of one subsystem so far.</summary>
    public int ReconnectsOf(string name) => Math.Max(0, _connects.GetValueOrDefault(name) - 1);
}
