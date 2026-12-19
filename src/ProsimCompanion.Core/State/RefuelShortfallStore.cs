using System.Globalization;

namespace ProsimCompanion.Core.State;

/// <summary>A refuelling that ended with less fuel on board than the block fuel figure.</summary>
/// <param name="FobKg">Fuel on board when GSX reported the refuelling complete (after the
/// refuel sync's own snap to its target, when there was one).</param>
/// <param name="FigureKg">The block fuel figure at that moment (INIT override, else the OFP,
/// else the EFB planned fuel).</param>
public sealed record RefuelShortfall(double FobKg, double FigureKg)
{
    /// <summary>How much is missing, kg.</summary>
    public double ShortKg => FigureKg - FobKg;
}

/// <summary>
/// The fuel check behind a "refuelling complete" (rc.20, CC; ESSA 2026-12-18: the ground crew
/// said "refueling complete, 4.2 tonnes on board" with 4,176 kg against a block of 5,200 kg,
/// and boarding started). Pure.
/// </summary>
public static class RefuelShortfallRule
{
    /// <summary>Fuel on board may be this far below the figure and the refuelling still counts
    /// as complete (gauge rounding, the APU's burn while the truck packs up).</summary>
    public const double ToleranceKg = 100;

    /// <summary>The shortfall, or null when the fuel on board meets the figure within
    /// <see cref="ToleranceKg"/> or no figure is known.</summary>
    public static RefuelShortfall? Check(double fobKg, double figureKg)
        => figureKg > 0 && fobKg < figureKg - ToleranceKg ? new RefuelShortfall(fobKg, figureKg) : null;

    /// <summary>Kilograms as the crew says tonnes: "4.2".</summary>
    public static string Tonnes(double kg)
        => (kg / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
}

/// <summary>
/// The shortfall of the last completed refuelling of this departure, or nothing. Written by
/// the refuel sync on the GSX Completed edge (latched there: the APU burns fuel afterwards,
/// and a live comparison would call a good refuelling short an hour later); cleared when the
/// refuelling is requested or runs again and on the flight-cycle reset. Read by the departure
/// sequencer (refuelling stays open), the ground crew's call and the boarding-complete warning.
/// </summary>
public sealed class RefuelShortfallStore : SnapshotStore<RefuelShortfall?>, IDisposable
{
    private readonly GroundOpsSignals _signals;

    public RefuelShortfallStore(GroundOpsSignals signals)
        : base(null)
    {
        ArgumentNullException.ThrowIfNull(signals);
        _signals = signals;
        _signals.FlightCycleReset += OnFlightCycleReset;
    }

    /// <summary>The latched shortfall, or null.</summary>
    public RefuelShortfall? Current => Snapshot();

    public void Set(RefuelShortfall? shortfall) => Update(_ => shortfall);

    public void Clear() => Update(_ => null);

    public void Dispose() => _signals.FlightCycleReset -= OnFlightCycleReset;

    private void OnFlightCycleReset(FlightCycleResetKind _) => Clear();
}
