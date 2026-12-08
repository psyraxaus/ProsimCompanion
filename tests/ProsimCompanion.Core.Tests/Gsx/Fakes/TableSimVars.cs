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

    public IDataRefSubscription SubscribeDynamic(string simVarName, string unit, DataRefTier tier) => _table.Subscribe(simVarName, tier);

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
