using ProsimCompanion.Core.Aircraft;

namespace ProsimCompanion.Core.Tests.Gsx.Fakes;

/// <summary>
/// An in-memory SimVar / LVAR feed over the real subscription table, so a pushed value raises
/// <c>ValueChanged</c> exactly as the SimConnect layer does, and every write is kept. The
/// shared version (2026-12-08) of the private copies older GSX tests carry.
/// </summary>
internal sealed class TableSimVars : ISimVars
{
    private readonly DataRefSubscriptionTable _table = new();

    /// <summary>Every LVAR write, in order.</summary>
    public List<(string Name, double Value)> Writes { get; } = [];

    /// <summary>Every write that named its unit (rc.22, EA), as sent: the number and the unit.</summary>
    public List<(string Name, string Unit, double Value)> UnitWrites { get; } = [];

    private readonly Dictionary<string, string> _units = new(StringComparer.OrdinalIgnoreCase);

    public IDataRefSubscription SubscribeDynamic(string simVarName, string unit, DataRefTier tier)
    {
        lock (_units)
        {
            _units.TryAdd(simVarName, unit);
        }

        return _table.Subscribe(simVarName, tier);
    }

    /// <summary>A write in a unit. <see cref="Writes"/> gets the value in the unit the SimVar
    /// is read in (degrees and radians are converted, to 12 decimals), so a test reads what
    /// an MSFS that obeys the unit would send back.</summary>
    public Task WriteAsync(string simVarName, string unit, double value, CancellationToken cancellationToken = default)
    {
        string? readUnit;
        lock (_units)
        {
            _units.TryGetValue(simVarName, out readUnit);
        }

        var degrees = unit.StartsWith("degree", StringComparison.OrdinalIgnoreCase);
        var readInRadians = readUnit?.StartsWith("radian", StringComparison.OrdinalIgnoreCase) ?? false;
        var readInDegrees = readUnit?.StartsWith("degree", StringComparison.OrdinalIgnoreCase) ?? false;
        var asRead = degrees && readInRadians ? Math.Round(value * Math.PI / 180.0, 12)
            : !degrees && unit.StartsWith("radian", StringComparison.OrdinalIgnoreCase) && readInDegrees ? Math.Round(value * 180.0 / Math.PI, 12)
            : value;
        // 180 degrees is pi itself for a test that compares with Math.PI.
        asRead = Math.Abs(asRead - Math.PI) < 1e-9 ? Math.PI : asRead;
        lock (Writes)
        {
            UnitWrites.Add((simVarName, unit, value));
            Writes.Add((simVarName, asRead));
        }

        return Task.CompletedTask;
    }

    public Task WriteAsync(string simVarName, double value, CancellationToken cancellationToken = default)
    {
        lock (Writes)
        {
            Writes.Add((simVarName, value));
        }

        return Task.CompletedTask;
    }

    /// <summary>The sim delivering a value.</summary>
    public void Push(string name, double value) => _table.UpdateValue(name, value, DateTimeOffset.UtcNow);
}
