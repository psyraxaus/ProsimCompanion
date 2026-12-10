namespace ProsimCompanion.Core.Boarding;

/// <summary>
/// Waits for GSX's boarded counter to stop before the "closed after boarding" edge is written
/// to the session log (EGLL, 2026-12-10 00:08:09Z: the edge was recorded with 124 of 127 on
/// board, the counter went on to 127 and the cabin reported 127). The gate state itself is
/// not delayed — only the count in the record. Pure: the service feeds it one read a tick.
/// </summary>
public sealed class GateClosePaxSettle
{
    /// <summary>The counter is settled when it did not move for this long.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(10);

    /// <summary>The record is never held longer than this.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromSeconds(60);

    private DateTimeOffset _lastMoveUtc;

    public GateClosePaxSettle(int paxAtClose, DateTimeOffset closedAtUtc)
    {
        PaxAtClose = paxAtClose;
        PaxNow = paxAtClose;
        ClosedAtUtc = closedAtUtc;
        _lastMoveUtc = closedAtUtc;
    }

    /// <summary>The count when the gate state changed.</summary>
    public int PaxAtClose { get; }

    /// <summary>The newest count read.</summary>
    public int PaxNow { get; private set; }

    public DateTimeOffset ClosedAtUtc { get; }

    /// <summary>True when the edge has to wait: a count below the target at the close.</summary>
    public static bool Needed(int? paxBoarded, int? paxTarget)
        => paxBoarded is { } boarded && paxTarget is > 0 and var target && boarded < target;

    /// <summary>One read of the counter. True when the count is final: everybody counted, the
    /// counter quiet for <see cref="Quiet"/>, or <see cref="Longest"/> over. A missing or a
    /// lower count (GSX cleared its counter) does not move <see cref="PaxNow"/>.</summary>
    public bool Poll(int? paxBoarded, int? paxTarget, DateTimeOffset nowUtc)
    {
        if (paxBoarded is { } boarded && boarded > PaxNow)
        {
            PaxNow = boarded;
            _lastMoveUtc = nowUtc;
        }

        return (paxTarget is > 0 and var target && PaxNow >= target)
            || nowUtc - _lastMoveUtc >= Quiet
            || nowUtc - ClosedAtUtc >= Longest;
    }
}
