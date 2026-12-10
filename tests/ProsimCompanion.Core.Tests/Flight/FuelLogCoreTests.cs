using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Flight;
using Xunit;

namespace ProsimCompanion.Core.Tests.Flight;

/// <summary>Issue #154: the fuel log stamps each navlog fix as it is passed — never before
/// takeoff, the origin row at the takeoff time — restarts on a new OFP, and reads a trend.
/// Issue #167: a fix the aircraft is no longer at (passed during a restart, a gap, or a
/// several-fix jump) is marked not recorded instead of being stamped with the wrong moment.</summary>
public sealed class FuelLogCoreTests
{
    // A straight east-west route at 50 N: 0 E → 1 E → 2 E → 3 E, planned fuel 9000 → 6000,
    // ten planned minutes per leg.
    private static OfpData Ofp(string requestId = "r1") => new()
    {
        RequestId = requestId,
        OriginIcao = "AAAA",
        DestinationIcao = "DDDD",
        FuelPlanLandingKg = 5000,
        Navlog =
        [
            new OfpFix("AAAA", new GeoPoint(50, 0), 9000, TimeSpan.Zero, 0, false),
            new OfpFix("BBB", new GeoPoint(50, 1), 8000, TimeSpan.FromMinutes(10), 30000, false),
            new OfpFix("CCC", new GeoPoint(50, 2), 7000, TimeSpan.FromMinutes(20), 30000, false),
            new OfpFix("DDDD", new GeoPoint(50, 3), 6000, TimeSpan.FromMinutes(30), 0, false),
        ],
    };

    private static readonly DateTimeOffset Takeoff = new(2026, 10, 4, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FromOfp_OneRowPerFix_NothingPassed()
    {
        var log = FuelLogCore.FromOfp(Ofp());

        Assert.True(log.HasPlan);
        Assert.Equal(4, log.Rows.Count);
        Assert.Equal(0, log.PassedCount);
        Assert.Equal(5000, log.PlannedLandingKg);
        Assert.Equal("BBB", log.Rows[1].Ident);
        Assert.Equal(8000, log.Rows[1].PlannedFobKg);
    }

    [Fact]
    public void BeforeTakeoff_NothingIsStamped_EvenAtTheFirstFix()
    {
        var (log, stamped, skipped) = FuelLogCore.Advance(FuelLogSnapshot.Empty, Ofp(), new GeoPoint(50, 0), 9600, takeoffUtc: null, Takeoff);

        Assert.True(log.HasPlan);
        Assert.Empty(stamped);
        Assert.Empty(skipped);
        Assert.Equal(0, log.PassedCount);
    }

    [Fact]
    public void AfterTakeoff_TheOriginRowCarriesTheTakeoffTime_AndFixesStampAsPassed()
    {
        var ofp = Ofp();
        var (log, first, _) = FuelLogCore.Advance(FuelLogSnapshot.Empty, ofp, new GeoPoint(50, 0.1), 9400, Takeoff, Takeoff.AddMinutes(1));

        var origin = Assert.Single(first);
        Assert.Equal("AAAA", origin.Ident);
        Assert.Equal(Takeoff, origin.ActualTimeUtc);          // the takeoff time, not "now"
        Assert.Equal(9400, origin.ActualFobKg);
        Assert.Equal(400, origin.DeltaKg);

        // Just past BBB (20% of the next leg = 2 planned minutes: still "at" the fix).
        var (later, second, _) = FuelLogCore.Advance(log, ofp, new GeoPoint(50, 1.2), 7700, Takeoff, Takeoff.AddMinutes(14));
        var bbb = Assert.Single(second);
        Assert.Equal("BBB", bbb.Ident);
        Assert.Equal(Takeoff.AddMinutes(14), bbb.ActualTimeUtc);
        Assert.Equal(-300, bbb.DeltaKg);
        Assert.Equal(4, bbb.DeltaMinutes(Takeoff));
        Assert.Equal(2, later.PassedCount);

        // Same leg again: nothing new.
        var (same, none, _) = FuelLogCore.Advance(later, ofp, new GeoPoint(50, 1.5), 7650, Takeoff, Takeoff.AddMinutes(15));
        Assert.Empty(none);
        Assert.Equal(2, same.PassedCount);
    }

    /// <summary>Issue #167 (2026-10-10 restart in the climb): five fixes passed during the
    /// outage were all stamped 20:58:10Z with the restart's fuel. Only the fix the aircraft
    /// is still at may take "now"; the ones behind are not recorded.</summary>
    [Fact]
    public void SeveralFixesPassedInOneTick_OnlyTheOneStillAtHandStamps_TheRestAreNotRecorded()
    {
        var ofp = Ofp();
        var (log, _, _) = FuelLogCore.Advance(FuelLogSnapshot.Empty, ofp, new GeoPoint(50, 0.1), 9400, Takeoff, Takeoff.AddMinutes(1));
        var (next, stamped, skipped) = FuelLogCore.Advance(log, ofp, new GeoPoint(50, 2.1), 6600, Takeoff, Takeoff.AddMinutes(26));

        Assert.Equal("CCC", Assert.Single(stamped).Ident);
        Assert.Equal("BBB", Assert.Single(skipped).Ident);
        Assert.True(next.Rows[1].NotRecorded);
        Assert.Null(next.Rows[1].ActualFobKg);
        Assert.Equal(6600, next.Rows[2].ActualFobKg);
        Assert.Equal(2, next.PassedCount);
        Assert.Equal(2, next.LastHandled!.Index);
    }

    [Fact]
    public void AFixFarBehind_IsNotStampedWithNow()
    {
        var ofp = Ofp();
        // Halfway along the BBB → CCC leg: five planned minutes past BBB, beyond the 3-minute lag.
        var (log, stamped, skipped) = FuelLogCore.Advance(FuelLogSnapshot.Empty, ofp, new GeoPoint(50, 1.5), 7400, Takeoff, Takeoff.AddMinutes(15));

        Assert.Equal("AAAA", Assert.Single(stamped).Ident);
        Assert.Equal("BBB", Assert.Single(skipped).Ident);
        Assert.Equal(1, log.PassedCount);
        // The next fix still stamps normally.
        var (next, later, _) = FuelLogCore.Advance(log, ofp, new GeoPoint(50, 2.05), 6700, Takeoff, Takeoff.AddMinutes(25));
        Assert.Equal("CCC", Assert.Single(later).Ident);
        Assert.Equal(2, next.PassedCount);
    }

    [Fact]
    public void ReachingTheDestination_StampsTheLastRow()
    {
        var ofp = Ofp();
        var (log, _, _) = FuelLogCore.Advance(FuelLogSnapshot.Empty, ofp, new GeoPoint(50, 2.1), 6600, Takeoff, Takeoff.AddMinutes(26));
        var (next, stamped, _) = FuelLogCore.Advance(log, ofp, new GeoPoint(50, 3.0), 6100, Takeoff, Takeoff.AddMinutes(31));

        Assert.Equal("DDDD", Assert.Single(stamped).Ident);
        Assert.Equal(6100, next.Rows[3].ActualFobKg);
        Assert.Equal(3, next.PassedCount); // AAAA, CCC, DDDD; BBB not recorded
    }

    /// <summary>Issue #167: started in flight with nothing restored — the leg runs without a
    /// takeoff time, the origin and the fixes already behind are not recorded, and the
    /// planned clock times stay empty rather than being re-based on the restart.</summary>
    [Fact]
    public void TakeoffUnknown_RunsTheLog_WithoutAnyPlannedTimes()
    {
        var ofp = Ofp();
        var (log, stamped, skipped) = FuelLogCore.Advance(FuelLogSnapshot.Empty, ofp, new GeoPoint(50, 1.5), 7400, takeoffUtc: null, Takeoff.AddMinutes(15), takeoffUnknown: true);

        Assert.True(log.TakeoffUnknown);
        Assert.Null(log.TakeoffUtc);
        Assert.Empty(stamped);
        Assert.Equal(["AAAA", "BBB"], skipped.Select(r => r.Ident));
        Assert.All(log.Rows.Take(2), r => Assert.True(r.NotRecorded));

        var (next, later, _) = FuelLogCore.Advance(log, ofp, new GeoPoint(50, 2.05), 6700, takeoffUtc: null, Takeoff.AddMinutes(25), takeoffUnknown: true);
        var ccc = Assert.Single(later);
        Assert.Equal("CCC", ccc.Ident);
        Assert.Equal(Takeoff.AddMinutes(25), ccc.ActualTimeUtc);
        Assert.Equal(-300, ccc.DeltaKg);
        Assert.Null(ccc.DeltaMinutes(next.TakeoffUtc));
        Assert.Null(ccc.PlannedTimeUtc(next.TakeoffUtc));
    }

    /// <summary>A log restored from the snapshot keeps its stamps; only what was passed in
    /// the meantime is handled, and never re-stamped.</summary>
    [Fact]
    public void RestoredLog_KeepsItsStamps_AndNeverRestampsThem()
    {
        var ofp = Ofp();
        var (log, _, _) = FuelLogCore.Advance(FuelLogSnapshot.Empty, ofp, new GeoPoint(50, 0.1), 9400, Takeoff, Takeoff.AddMinutes(1));
        (log, _, _) = FuelLogCore.Advance(log, ofp, new GeoPoint(50, 1.1), 7900, Takeoff, Takeoff.AddMinutes(11));

        // "Restart" 15 minutes later, halfway to DDDD: BBB's stamp is untouched, CCC was passed in the outage.
        var (after, stamped, skipped) = FuelLogCore.Advance(log, ofp, new GeoPoint(50, 2.5), 6500, Takeoff, Takeoff.AddMinutes(26));

        Assert.Empty(stamped);
        Assert.Equal("CCC", Assert.Single(skipped).Ident);
        Assert.Equal(Takeoff.AddMinutes(11), after.Rows[1].ActualTimeUtc);
        Assert.Equal(7900, after.Rows[1].ActualFobKg);
        Assert.Equal(2, after.PassedCount);
    }

    [Fact]
    public void ANewOfp_StartsAFreshLog()
    {
        var (log, _, _) = FuelLogCore.Advance(FuelLogSnapshot.Empty, Ofp("r1"), new GeoPoint(50, 1.2), 7700, Takeoff, Takeoff.AddMinutes(14));
        Assert.Equal(2, log.PassedCount);

        var (fresh, stamped, _) = FuelLogCore.Advance(log, Ofp("r2"), null, null, Takeoff, Takeoff.AddMinutes(15));

        Assert.Empty(stamped);
        Assert.Equal(0, fresh.PassedCount);
        Assert.NotEqual(log.PlanKey, fresh.PlanKey);
    }

    [Fact]
    public void TakeoffTimeCleared_ResetsTheStamps()
    {
        var ofp = Ofp();
        var (log, _, _) = FuelLogCore.Advance(FuelLogSnapshot.Empty, ofp, new GeoPoint(50, 1.2), 7700, Takeoff, Takeoff.AddMinutes(14));
        var (reset, _, _) = FuelLogCore.Advance(log, ofp, new GeoPoint(50, 0), 9600, takeoffUtc: null, Takeoff.AddHours(3));

        Assert.Equal(0, reset.PassedCount);
        Assert.Null(reset.LastHandled);
        Assert.Null(reset.TakeoffUtc);
    }

    [Fact]
    public void NoOfp_IsEmpty()
    {
        var (log, stamped, _) = FuelLogCore.Advance(FuelLogSnapshot.Empty, null, new GeoPoint(50, 1), 8000, Takeoff, Takeoff);

        Assert.False(log.HasPlan);
        Assert.Empty(stamped);
    }

    [Theory]
    [InlineData(new double[] { -100, -150, -200 }, "losing")]
    [InlineData(new double[] { -200, -150, -100 }, "gaining")]
    [InlineData(new double[] { -100, -110, -105 }, "holding")]
    [InlineData(new double[] { -100 }, null)]
    public void Trend_ReadsTheLastThreeDeltas(double[] deltas, string? expected)
    {
        var rows = deltas.Select((d, i) => new FuelLogRow(i, $"F{i}", null, 8000, Takeoff, 8000 + d)).ToList();
        var log = new FuelLogSnapshot("k", "A", "B", rows, 5000, Takeoff);

        Assert.Equal(expected, FuelLogCore.Trend(log));
    }

    // ---- a fix is passed when the aircraft has flown that far (EGLL→EFHK, 2026-12-10) ----------

    private const double NmOfLonAt50 = 1 / (60 * 0.6427876); // one nautical mile of longitude at 50 N

    private static readonly GeoPoint Field = new(50, 0);

    // The runway end at the field, SID fixes 2.5, 4 and 6 nm along the departure, then en route.
    private static OfpData SidOfp() => new()
    {
        RequestId = "sid",
        OriginIcao = "AAAA",
        DestinationIcao = "DDDD",
        FuelPlanLandingKg = 5000,
        Navlog =
        [
            new OfpFix("D1", new GeoPoint(50, 2.5 * NmOfLonAt50), 9300, TimeSpan.FromMinutes(1.5), 2000, true),
            new OfpFix("D2", new GeoPoint(50, 4 * NmOfLonAt50), 9250, TimeSpan.FromMinutes(2), 3000, true),
            new OfpFix("D3", new GeoPoint(50, 6 * NmOfLonAt50), 9170, TimeSpan.FromMinutes(3), 4000, true),
            new OfpFix("ENR", new GeoPoint(50, 1.5), 8000, TimeSpan.FromMinutes(12), 30000, false),
            new OfpFix("DDDD", new GeoPoint(50, 3), 6000, TimeSpan.FromMinutes(30), 0, false),
        ],
    };

    [Fact]
    public void AtLiftOff_WithSidFixesAFewMilesAhead_NothingIsStamped_AndNothingIsSkipped()
    {
        var (log, stamped, skipped) = FuelLogCore.Advance(
            FuelLogSnapshot.Empty, SidOfp(), new GeoPoint(50, 0.2 * NmOfLonAt50), 9472, Takeoff, Takeoff.AddSeconds(2), origin: Field);

        Assert.Empty(stamped);
        Assert.Empty(skipped);
        Assert.Equal(0, log.PassedCount);
        Assert.Null(log.LastHandled);
    }

    [Fact]
    public void AtLiftOff_TheRealHeathrowGeometry_NothingIsStamped_WhereTheGeometryAloneStampedTwoRows()
    {
        // 00:54:33Z: 99 ft at the end of 27R; fuel.log.fix D257C and D304H, fuel.log.skipped D278F.
        var ofp = new OfpData
        {
            RequestId = "egll",
            OriginIcao = "EGLL",
            DestinationIcao = "EFHK",
            FuelPlanLandingKg = 3317,
            Navlog =
            [
                new OfpFix("D257C", new GeoPoint(51.4759, -0.5448), 9293, TimeSpan.FromSeconds(103), 1500, true),
                new OfpFix("D278F", new GeoPoint(51.5010, -0.6256), 9230, TimeSpan.FromSeconds(140), 3000, true),
                new OfpFix("D304H", new GeoPoint(51.5616, -0.6441), 9170, TimeSpan.FromSeconds(171), 4500, true),
                new OfpFix("D325H", new GeoPoint(51.5963, -0.5894), 9120, TimeSpan.FromSeconds(210), 6000, true),
                new OfpFix("BPK", new GeoPoint(51.7497, -0.1067), 8800, TimeSpan.FromMinutes(8), 6000, true),
                new OfpFix("EFHK", new GeoPoint(60.3172, 24.9633), 3317, TimeSpan.FromMinutes(150), 0, false),
            ],
        };
        var runwayEnd = new GeoPoint(51.4776, -0.4675);
        var heathrow = new GeoPoint(51.4775, -0.4614);

        var (_, before, _) = FuelLogCore.Advance(FuelLogSnapshot.Empty, ofp, runwayEnd, 9472, Takeoff, Takeoff.AddSeconds(2));
        Assert.NotEmpty(before); // without the origin: the geometry alone, as on the flight

        var (log, stamped, skipped) = FuelLogCore.Advance(
            FuelLogSnapshot.Empty, ofp, runwayEnd, 9472, Takeoff, Takeoff.AddSeconds(2), origin: heathrow);
        Assert.Empty(stamped);
        Assert.Empty(skipped);
        Assert.Equal(0, log.PassedCount);
    }

    [Fact]
    public void FourPointTwoMilesFlown_TheFirstTwoFixesStamp_InOrder_TheThirdWaits()
    {
        var ofp = SidOfp();
        var (log, none, _) = FuelLogCore.Advance(
            FuelLogSnapshot.Empty, ofp, new GeoPoint(50, 0.2 * NmOfLonAt50), 9472, Takeoff, Takeoff.AddSeconds(2), origin: Field);
        Assert.Empty(none);

        var (next, stamped, skipped) = FuelLogCore.Advance(
            log, ofp, new GeoPoint(50, 4.2 * NmOfLonAt50), 9300, Takeoff, Takeoff.AddMinutes(2), origin: Field);

        Assert.Equal(["D1", "D2"], stamped.Select(r => r.Ident));
        Assert.Equal([0, 1], stamped.Select(r => r.Index));
        Assert.Empty(skipped);
        Assert.Equal(Takeoff.AddMinutes(2), next.Rows[1].ActualTimeUtc);
        Assert.False(next.Rows[2].Handled);

        var (last, third, _) = FuelLogCore.Advance(
            next, ofp, new GeoPoint(50, 6.1 * NmOfLonAt50), 9200, Takeoff, Takeoff.AddMinutes(3), origin: Field);
        Assert.Equal("D3", Assert.Single(third).Ident);
        Assert.Equal(3, last.PassedCount);
    }

    [Fact]
    public void WithTheOrigin_TheEnRouteFixesStampAsBefore()
    {
        var ofp = Ofp();
        var origin = new GeoPoint(50, 0);
        var (log, first, _) = FuelLogCore.Advance(FuelLogSnapshot.Empty, ofp, new GeoPoint(50, 0.1), 9400, Takeoff, Takeoff.AddMinutes(1), origin: origin);
        Assert.Equal("AAAA", Assert.Single(first).Ident);

        var (later, second, _) = FuelLogCore.Advance(log, ofp, new GeoPoint(50, 1.2), 7700, Takeoff, Takeoff.AddMinutes(14), origin: origin);
        Assert.Equal("BBB", Assert.Single(second).Ident);

        var (end, last, _) = FuelLogCore.Advance(later, ofp, new GeoPoint(50, 3.0), 6100, Takeoff, Takeoff.AddMinutes(31), origin: origin);
        Assert.Equal("DDDD", last[^1].Ident);
        Assert.True(end.Rows[3].Passed);
    }

    [Fact]
    public void ACornerTheAircraftCuts_StillStampsTheFix_WhenItComesWithinAMile()
    {
        // The route goes out to TURN and comes back towards the field: the aircraft never
        // gets as far from the origin as TURN is, but it passes 0.6 nm from it.
        var ofp = new OfpData
        {
            RequestId = "turn",
            OriginIcao = "AAAA",
            DestinationIcao = "DDDD",
            FuelPlanLandingKg = 5000,
            Navlog =
            [
                new OfpFix("AAAA", new GeoPoint(50, 0), 9000, TimeSpan.Zero, 0, false),
                new OfpFix("TURN", new GeoPoint(50, 1), 8500, TimeSpan.FromMinutes(8), 20000, false),
                new OfpFix("BACK", new GeoPoint(50.5, 0.5), 8000, TimeSpan.FromMinutes(16), 30000, false),
                new OfpFix("DDDD", new GeoPoint(52, 0.5), 6000, TimeSpan.FromMinutes(40), 0, false),
            ],
        };
        var origin = new GeoPoint(50, 0);
        var (log, _, _) = FuelLogCore.Advance(FuelLogSnapshot.Empty, ofp, new GeoPoint(50, 0.1), 9400, Takeoff, Takeoff.AddMinutes(1), origin: origin);

        var (next, stamped, skipped) = FuelLogCore.Advance(
            log, ofp, new GeoPoint(50.008, 0.99), 8450, Takeoff, Takeoff.AddMinutes(8), origin: origin);

        Assert.Equal("TURN", Assert.Single(stamped).Ident);
        Assert.Empty(skipped);
        Assert.Equal(2, next.PassedCount);
    }
}
