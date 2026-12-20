using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Gsx.Sync;

/// <summary>"Is the cabin empty with passengers booked?" for the lifecycle tracker (rc.21, DH).</summary>
public interface IBoardingPaxCheck
{
    /// <summary>The shortfall, or null: passengers are on board, nobody is booked, a count is
    /// not known, or the app does not load the passengers.</summary>
    BoardingShortfall? Empty();
}

/// <summary>
/// Reads the two seat strings of ProSim: the occupied seats and the booked seats. These are
/// the values the boarding sync writes and the final loadsheet reads (through ProSim's zone
/// loads). Read only; two cached subscriptions. The check answers only while the app loads
/// the passengers (<c>gsx.automationEnabled</c> and <c>gsx.boardingSyncEnabled</c>): with the
/// sync off another program owns the cabin and an empty seat map proves nothing.
/// </summary>
public sealed class BoardingPaxCheck : IBoardingPaxCheck, IDisposable
{
    private readonly IOptionsMonitor<GsxOptions> _options;
    private readonly IDataRefSubscription<string?> _occupied;
    private readonly IDataRefSubscription<string?> _booked;

    public BoardingPaxCheck(IProsimDataRefs prosim, IOptionsMonitor<GsxOptions> options)
    {
        ArgumentNullException.ThrowIfNull(prosim);
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _occupied = prosim.Subscribe(ProsimDataRefNames.PaxSeatOccupationString);
        _booked = prosim.Subscribe(ProsimDataRefNames.PaxBookedString);
    }

    public BoardingShortfall? Empty()
    {
        var options = _options.CurrentValue;
        return options.AutomationEnabled && options.BoardingSyncEnabled
            ? BoardingPaxRule.Check(Count(_occupied), Count(_booked))
            : null;
    }

    public void Dispose()
    {
        _occupied.Dispose();
        _booked.Dispose();
    }

    /// <summary>The seats that are true in a seat string; null when ProSim has not sent it.</summary>
    private static int? Count(IDataRefSubscription<string?> seats)
        => seats is { IsStale: false, RawValue: not null } && seats.Value is { Length: > 0 } text
            ? SeatMap.Parse(text).Count(seat => seat)
            : null;
}
