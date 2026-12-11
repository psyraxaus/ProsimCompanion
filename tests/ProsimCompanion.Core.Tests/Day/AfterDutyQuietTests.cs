using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Day;
using Xunit;

namespace ProsimCompanion.Core.Tests.Day;

/// <summary>LGTS 2026-12-11 (rc.15): day.ended at 06:22:46Z; at 06:25:39Z the app went
/// Preflight on plan 196419102 - the plan just flown - and briefed, called and reloaded as for
/// a new flight. Quiet from the end of duty until another plan or a new duty day.</summary>
public sealed class AfterDutyQuietTests
{
    private static OfpData Plan(string requestId) => new() { RequestId = requestId, OriginIcao = "EFHK", DestinationIcao = "LGTS" };

    private static readonly DutyDayEnded Ended = new("day-20261211", "web", new DateTimeOffset(2026, 12, 11, 6, 22, 46, TimeSpan.Zero));

    [Fact]
    public void EndOfDuty_IsQuiet_UntilAPlanWithAnotherId()
    {
        var signals = new DutyDaySignals();
        var ofp = new OfpStore();
        ofp.Set(Plan("196419102"));
        using var quiet = new AfterDutyQuiet(signals, ofp);
        var changes = 0;
        quiet.Changed += () => changes++;
        Assert.False(quiet.IsQuiet);

        signals.RaiseDayEnded(Ended);
        Assert.True(quiet.IsQuiet);

        ofp.Set(Plan("196419102")); // the same plan again (a refresh): not a new flight plan
        Assert.True(quiet.IsQuiet);

        ofp.Set(Plan("196500000"));
        Assert.False(quiet.IsQuiet);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void EndOfDuty_IsQuiet_UntilANewDutyDay()
    {
        var signals = new DutyDaySignals();
        var ofp = new OfpStore();
        ofp.Set(Plan("196419102"));
        using var quiet = new AfterDutyQuiet(signals, ofp);
        signals.RaiseDayEnded(Ended);

        signals.RaiseDayStarted();

        Assert.False(quiet.IsQuiet);
    }

    [Fact]
    public void EndOfDuty_WithoutAPlan_AnyPlanEndsTheQuiet()
    {
        var signals = new DutyDaySignals();
        var ofp = new OfpStore();
        using var quiet = new AfterDutyQuiet(signals, ofp);
        signals.RaiseDayEnded(Ended);
        Assert.True(quiet.IsQuiet);

        ofp.Set(Plan("196500000"));

        Assert.False(quiet.IsQuiet);
    }
}
