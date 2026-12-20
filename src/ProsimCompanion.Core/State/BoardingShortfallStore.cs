namespace ProsimCompanion.Core.State;

/// <summary>A boarding that GSX reported complete with nobody on board.</summary>
/// <param name="Booked">The booked seats (ProSim's <c>efb.passengers.booked.string</c>).</param>
/// <param name="OnBoard">The occupied seats (ProSim's <c>aircraft.passengers.seatOccupation.string</c>).</param>
public sealed record BoardingShortfall(int Booked, int OnBoard);

/// <summary>
/// The passenger check behind a "boarding complete" (rc.21, DH; flight of 2026-12-19: boarding
/// stayed requested for 15 minutes, the pilot used "Complete now" in GSX, GSX reported the
/// boarding complete with no active phase, the app closed the cargo doors, called the
/// departure complete and the cabin said "boarding complete" - with no passenger in ProSim).
/// The same shape as the fuel check of rc.20 (<see cref="RefuelShortfallRule"/>). Pure.
/// </summary>
public static class BoardingPaxRule
{
    /// <summary>How the board detail of a boarding with nobody on board starts (the departure
    /// sequencer's hold reason). Probed by <c>boarding-no-passengers-rc21</c>.</summary>
    public const string DetailStart = "no passengers on board";

    /// <summary>What the First Officer says, once.</summary>
    public const string SpokenLine = "Boarding shows complete but no passengers are on board.";

    /// <summary>The shortfall, or null: passengers are booked and not one seat is taken. A
    /// count that is not known (null) is no proof, and a flight with nobody booked (a ferry
    /// flight) has nothing to wait for.</summary>
    public static BoardingShortfall? Check(int? onBoard, int? booked)
        => onBoard == 0 && booked > 0 ? new BoardingShortfall(booked.Value, 0) : null;
}

/// <summary>
/// The boarding GSX reported complete with nobody on board, or nothing. Written by the GSX
/// service lifecycle tracker (which then does not count the boarding as done); cleared when
/// boarding is requested or runs again, when passengers are on board, and on the flight-cycle
/// reset. Read by the First Officer's advisory.
/// </summary>
public sealed class BoardingShortfallStore : SnapshotStore<BoardingShortfall?>, IDisposable
{
    private readonly GroundOpsSignals _signals;

    public BoardingShortfallStore(GroundOpsSignals signals)
        : base(null)
    {
        ArgumentNullException.ThrowIfNull(signals);
        _signals = signals;
        _signals.FlightCycleReset += OnFlightCycleReset;
    }

    /// <summary>The latched shortfall, or null.</summary>
    public BoardingShortfall? Current => Snapshot();

    public void Set(BoardingShortfall? shortfall) => Update(_ => shortfall);

    public void Clear() => Update(_ => null);

    public void Dispose() => _signals.FlightCycleReset -= OnFlightCycleReset;

    private void OnFlightCycleReset(FlightCycleResetKind _) => Clear();
}
