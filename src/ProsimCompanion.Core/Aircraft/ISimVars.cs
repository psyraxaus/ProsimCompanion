namespace ProsimCompanion.Core.Aircraft;

/// <summary>
/// The seam for MSFS SimConnect simulation variables, mirroring the <see cref="IProsimDataRefs"/>
/// read model: subscribe once, read the cached value. Implemented by ProsimCompanion.Sim.
/// LVAR access is a separate transport decided at the start of Phase 2 (see ADR-0003 and
/// docs/integrations/gsx.md §5).
/// </summary>
public interface ISimVars
{
    /// <summary>
    /// Subscribes to a SimVar or LVAR by raw name — the registration primitive behind the
    /// typed <see cref="TypedSubscriptionExtensions.Subscribe{T}(ISimVars, SimVarRef{T})"/>
    /// path, which is what feature code must call (a guard test enforces it; there are no
    /// runtime-named SimVars today). The first subscription for a name fixes its unit; the
    /// cadence tier maps to a SimConnect request period. Dispose the handle to release the
    /// registration. Note: the sim silently auto-creates unknown LVAR names as 0 — the
    /// typed catalog is the only defence against a misspelled name reading as a real 0.
    /// </summary>
    IDataRefSubscription SubscribeDynamic(string simVarName, string unit, DataRefTier tier);

    /// <summary>
    /// Writes a value to an allow-listed SimVar/LVAR (FLOAT64). The unit of the write is the
    /// unit the SimVar was declared with (rc.22, EA): an LVAR (<c>L:</c>) is "number"; any
    /// other SimVar has the unit of its subscription (<see cref="SimVarRef{T}"/>). After a write
    /// the sim echoes the value back on the next frame through the normal subscription stream —
    /// the echo is authoritative. Completes when the write has been handed to SimConnect.
    /// </summary>
    /// <exception cref="InvalidOperationException">The name is not on the sim write allow-list,
    /// MSFS is not connected, or the SimVar is no LVAR and no unit was ever declared for it
    /// (a write with a guessed unit is a wrong value in the aircraft).</exception>
    Task WriteAsync(string simVarName, double value, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a value in the unit given (rc.22, EA). The unit can be another one than the unit
    /// the SimVar is read in: the write then has its own SimConnect definition. The default
    /// (test fakes) is the write with no unit.
    /// </summary>
    /// <exception cref="InvalidOperationException">As <see cref="WriteAsync(string, double, CancellationToken)"/>.</exception>
    Task WriteAsync(string simVarName, string unit, double value, CancellationToken cancellationToken = default)
        => WriteAsync(simVarName, value, cancellationToken);
}
