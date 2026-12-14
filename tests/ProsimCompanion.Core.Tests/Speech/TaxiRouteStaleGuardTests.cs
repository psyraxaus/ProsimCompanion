using ProsimCompanion.Core.Flight;
using ProsimCompanion.Speech.SayIntentions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// A taxi reading left over from an earlier flight is not used (EFHK 2026-12-13, session
/// 040554). 04:05:56Z, phase Unknown, at Gate 24: route "WM, WL, W, G, PG, RWY22L, ZG, VG, AC"
/// to "Terminal 2 Gate 26" (the EFHK arrival of an earlier flight) and a hold point at
/// 40.50986 N, 22.97557 E (LGTS). 04:06:12Z: "AC, VG, Z, ZT, RWY04R" with the hold point of
/// runway 04R. The figures below are the two events' own.
/// </summary>
public sealed class TaxiRouteStaleGuardTests
{
    private static readonly GeoPoint EfhkGate24 = new(60.3142, 24.9689);
    private static readonly GeoPoint EfroApron = new(66.5648, 25.8304);

    private static readonly TaxiRouteReading Stale = new(
        "WM, WL, W, G, PG, RWY22L, ZG, VG, AC",
        [new TaxiPoint(60.32269, 24.93117), new TaxiPoint(60.32100, 24.95000), new TaxiPoint(60.31937, 24.96694)],
        new TaxiHoldPoint(40.50986, 22.97557, 214));

    private const string StaleGate = "Terminal 2 Gate 26";

    private static readonly TaxiRouteReading Right = new(
        "AC, VG, Z, ZT, RWY04R",
        [new TaxiPoint(60.32032, 24.96853), new TaxiPoint(60.31500, 24.95000), new TaxiPoint(60.30988, 24.93324)],
        new TaxiHoldPoint(60.30838, 24.93396, 339));

    // ---- the two readings of the flight, in order ----

    [Fact]
    public void TheFlightsTwoReadings_TheFirstIsIgnored_TheSecondIsRecordedAsBefore()
    {
        var intake = new TaxiRouteIntake();

        var first = intake.Observe(Stale, StaleGate, departureRunway: null, FlightPhase.Unknown, EfhkGate24);

        Assert.Null(first.Route);
        Assert.Null(first.HoldPoint);                       // no hold-point event at LGTS
        var ignored = first.Ignored!;
        Assert.Equal(TaxiRouteStaleGuard.ReasonHoldPointFar, ignored.Reason);
        Assert.InRange(ignored.DistanceKm!.Value, 2100, 2300); // EFHK to LGTS
        Assert.Equal(Stale.Route, ignored.Route);
        Assert.Equal(StaleGate, ignored.Gate);
        Assert.Equal("Unknown", ignored.Phase);

        // The 1 Hz poll reads the same file again: said once.
        Assert.Same(TaxiRouteIntakeResult.Nothing, intake.Observe(Stale, StaleGate, null, FlightPhase.Unknown, EfhkGate24));
        Assert.Same(TaxiRouteIntakeResult.Nothing, intake.Observe(Stale, StaleGate, null, FlightPhase.Preflight, EfhkGate24));

        var second = intake.Observe(Right, gate: null, "04R", FlightPhase.Preflight, EfhkGate24);

        Assert.Null(second.Ignored);
        Assert.Equal("AC, VG, Z, ZT, RWY04R", second.Route!.Route);
        Assert.Equal(3, second.Route.Points);
        Assert.Equal("04R", second.Route.Runway);
        Assert.Null(second.Route.Gate);
        Assert.Equal(new TaxiHoldPoint(60.30838, 24.93396, 339), second.HoldPoint);

        // And nothing more while it stays the same.
        Assert.Same(TaxiRouteIntakeResult.Nothing, intake.Observe(Right, null, "04R", FlightPhase.Preflight, EfhkGate24));
    }

    [Fact]
    public void WithoutAnAircraftPosition_TheStaleReadingIsStillIgnored_ByTheGateRule()
    {
        var verdict = TaxiRouteStaleGuard.Judge(Stale, StaleGate, FlightPhase.Unknown, aircraft: null);

        Assert.Equal(TaxiRouteStaleGuard.ReasonArrivalRouteBeforeTaxi, verdict.Reason);
        Assert.Null(verdict.DistanceKm);
    }

    [Fact]
    public void AnIgnoredRoute_IsNotTheLastRoute_TheSameRouteLaterForRealIsAChange()
    {
        var intake = new TaxiRouteIntake();
        var arrival = Stale with { HoldPoint = null };

        Assert.NotNull(intake.Observe(arrival, StaleGate, null, FlightPhase.Preflight, EfhkGate24).Ignored);

        // The same text and point count after a landing at this airport.
        var later = intake.Observe(arrival, StaleGate, null, FlightPhase.TaxiIn, EfhkGate24);
        Assert.Null(later.Ignored);
        Assert.Equal(arrival.Route, later.Route!.Route);
        Assert.Equal(StaleGate, later.Route.Gate);
    }

    // ---- a normal arrival ----

    [Fact]
    public void ANormalArrivalRoute_AfterLanding_IsStored_AndTheOriginsHoldPointIsNoEvent()
    {
        // At EFRO, taxiing in: the hold point in flight.json is still the ORIGIN's (EFHK 04R).
        var arrival = new TaxiRouteReading(
            "RWY21, D, A",
            [new TaxiPoint(66.5610, 25.8250), new TaxiPoint(66.5648, 25.8300)],
            Right.HoldPoint);
        var intake = new TaxiRouteIntake();

        var result = intake.Observe(arrival, "Gate 8", null, FlightPhase.TaxiIn, EfroApron);

        Assert.Null(result.Ignored);
        Assert.Equal("RWY21, D, A", result.Route!.Route);
        Assert.Equal("Gate 8", result.Route.Gate);
        Assert.Null(result.HoldPoint); // about 700 km away: the probe's rule
    }

    [Theory]
    [InlineData(FlightPhase.LandingRollout)]
    [InlineData(FlightPhase.TaxiIn)]
    [InlineData(FlightPhase.Shutdown)]
    public void AfterTheFlight_ARouteToAGate_IsNoArrivalRouteBeforeTaxi(FlightPhase phase)
        => Assert.Null(TaxiRouteStaleGuard.Judge(Stale with { HoldPoint = null }, StaleGate, phase, EfhkGate24).Reason);

    // ---- the single rules ----

    [Theory]
    [InlineData(FlightPhase.Unknown)]
    [InlineData(FlightPhase.ColdAndDark)]
    [InlineData(FlightPhase.Preflight)]
    [InlineData(FlightPhase.Departure)]
    [InlineData(FlightPhase.PushbackAndStart)]
    public void BeforeTaxiOut_ARouteWithAGateThatDoesNotEndOnARunway_IsIgnored(FlightPhase phase)
        => Assert.Equal(
            TaxiRouteStaleGuard.ReasonArrivalRouteBeforeTaxi,
            TaxiRouteStaleGuard.Judge(Stale with { HoldPoint = null }, StaleGate, phase, EfhkGate24).Reason);

    [Fact]
    public void BeforeTaxiOut_ADepartureRoute_IsUsed_WithOrWithoutAGate()
    {
        // SayIntentions also names the departure stand in assigned_gate.
        Assert.Null(TaxiRouteStaleGuard.Judge(Right, "Terminal 2 Gate 24", FlightPhase.Preflight, EfhkGate24).Reason);
        Assert.Null(TaxiRouteStaleGuard.Judge(Right, null, FlightPhase.Unknown, EfhkGate24).Reason);
        // A route to nowhere named, with no gate: nothing speaks against it.
        Assert.Null(TaxiRouteStaleGuard.Judge(Stale with { HoldPoint = null }, null, FlightPhase.Preflight, EfhkGate24).Reason);
        // No route at all.
        Assert.Null(TaxiRouteStaleGuard.Judge(TaxiRouteReading.None, StaleGate, FlightPhase.Preflight, EfhkGate24).Reason);
    }

    [Theory]
    [InlineData(FlightPhase.Unknown, true)]
    [InlineData(FlightPhase.Preflight, true)]
    [InlineData(FlightPhase.TaxiOut, true)]
    [InlineData(FlightPhase.Climb, false)]      // the origin's hold point is rightly behind
    [InlineData(FlightPhase.TaxiIn, false)]
    public void AFarHoldPoint_SpeaksAgainstAReading_OnlyWhileTheAircraftHasStillToDepart(FlightPhase phase, bool ignored)
    {
        var reading = Right with { HoldPoint = Stale.HoldPoint };

        var verdict = TaxiRouteStaleGuard.Judge(reading, null, phase, EfhkGate24);

        Assert.Equal(ignored ? TaxiRouteStaleGuard.ReasonHoldPointFar : null, verdict.Reason);
    }

    [Fact]
    public void ARouteWithBothEndsFarFromTheAircraft_IsIgnored_InAnyPhase()
    {
        var lgts = new TaxiRouteReading(
            "A, RWY28, A4, D",
            [new TaxiPoint(40.5167, 22.9737), new TaxiPoint(40.5222, 22.9769)],
            null);

        var verdict = TaxiRouteStaleGuard.Judge(lgts, "Terminal 2 Gate 10B", FlightPhase.TaxiIn, EfhkGate24);

        Assert.Equal(TaxiRouteStaleGuard.ReasonRouteFar, verdict.Reason);
        Assert.InRange(verdict.DistanceKm!.Value, 2100, 2300);

        // One end near is enough: a long route from the runway to the stand is this airport's.
        var oneEndNear = lgts with { Path = [new TaxiPoint(40.5167, 22.9737), new TaxiPoint(60.3150, 24.9690)] };
        Assert.Null(TaxiRouteStaleGuard.Judge(oneEndNear, "Gate 24", FlightPhase.TaxiIn, EfhkGate24).Reason);
    }

    [Fact]
    public void AHoldPoint_IsRecordedOnlyNearTheAircraft_OrWithNoPositionToMeasureFrom()
    {
        Assert.True(TaxiRouteStaleGuard.HoldPointIsHere(Right.HoldPoint, EfhkGate24));
        Assert.False(TaxiRouteStaleGuard.HoldPointIsHere(Stale.HoldPoint, EfhkGate24));
        Assert.True(TaxiRouteStaleGuard.HoldPointIsHere(Stale.HoldPoint, aircraft: null));
        Assert.False(TaxiRouteStaleGuard.HoldPointIsHere(null, EfhkGate24));
    }
}

/// <summary>
/// Commit BD (rc.19, 2026-12-15): a route that SayIntentions cleared clears the stored one.
/// Before, a cleared reading at the stand with a gate set (the text left, no points), or one
/// that still carried a hold point of another airport, was "ignored" - and the store kept
/// the old route.
/// </summary>
public sealed class TaxiRouteClearedTests
{
    private static readonly GeoPoint EfhkGate24 = new(60.3142, 24.9689);
    private const string Gate = "Terminal 2 Gate 24";

    private static readonly TaxiRouteReading Route = new(
        "AC, VG, Z, ZT, RWY04R",
        [new TaxiPoint(60.32032, 24.96853), new TaxiPoint(60.31500, 24.95000), new TaxiPoint(60.30988, 24.93324)],
        new TaxiHoldPoint(60.30838, 24.93396, 339));

    // The three shapes of "no route".
    private static readonly TaxiRouteReading NoRoute = TaxiRouteReading.None;
    private static readonly TaxiRouteReading TextLeft = new("WM, WL, W, G", [], null);
    private static readonly TaxiRouteReading FarHoldPointLeft = new(null, [], new TaxiHoldPoint(40.50986, 22.97557, 214));

    public static TheoryData<string> Shapes => new() { "none", "text-left", "far-hold-point-left" };

    private static TaxiRouteReading Shape(string name) => name switch
    {
        "none" => NoRoute,
        "text-left" => TextLeft,
        _ => FarHoldPointLeft,
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public void AnEmptyReading_AtTheStandWithAGateSet_IsNeverIgnored(string shape)
    {
        foreach (var phase in new[] { FlightPhase.Unknown, FlightPhase.Preflight, FlightPhase.Departure, FlightPhase.PushbackAndStart, FlightPhase.TaxiOut })
        {
            Assert.Null(TaxiRouteStaleGuard.Judge(Shape(shape), Gate, phase, EfhkGate24).Reason);
        }
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void AfterARouteWasHeld_AnEmptyReading_IsAClear(string shape)
    {
        var intake = new TaxiRouteIntake();
        Assert.NotNull(intake.Observe(Route, Gate, "04R", FlightPhase.Preflight, EfhkGate24).Route);

        var result = intake.Observe(Shape(shape), Gate, "04R", FlightPhase.Preflight, EfhkGate24);

        Assert.Null(result.Ignored);
        Assert.NotNull(result.Route);                 // the taxi-route event with no points, as before
        Assert.Equal(0, result.Route!.Points);
        Assert.Null(result.HoldPoint);                // no hold-point event for another airport
        var cleared = result.Cleared!;
        Assert.Equal("AC, VG, Z, ZT, RWY04R", cleared.PreviousRoute);
        Assert.Equal(3, cleared.PreviousPoints);
        Assert.Equal(Gate, cleared.Gate);
        Assert.Equal("Preflight", cleared.Phase);

        // The 1 Hz poll reads the same file again: said once.
        Assert.Same(TaxiRouteIntakeResult.Nothing, intake.Observe(Shape(shape), Gate, "04R", FlightPhase.Preflight, EfhkGate24));
    }

    [Fact]
    public void TheStore_HoldsNoRoute_AfterTheClear()
    {
        // What SayIntentionsService does with the two changes.
        var store = new ProsimCompanion.Core.Airports.Taxi.TaxiRouteStore();
        store.Set(Snapshot(Route));
        Assert.NotNull(store.Current.Route);

        store.Set(Snapshot(TextLeft));

        Assert.Null(store.Current.Route);
        Assert.Empty(store.Current.Path);
    }

    private static ProsimCompanion.Core.Airports.Taxi.TaxiRouteSnapshot Snapshot(TaxiRouteReading reading)
        => new(
            ProsimCompanion.Core.Airports.Taxi.TaxiRouteParser.Parse(reading.Route),
            [.. reading.Path.Select(p => new GeoPoint(p.Lat, p.Lon))], 0, Gate, FlightPhase.Preflight, DateTimeOffset.UtcNow);

    [Fact]
    public void AnEmptyFirstReading_IsNoClear_NothingWasHeld()
    {
        var intake = new TaxiRouteIntake();

        var result = intake.Observe(NoRoute, Gate, null, FlightPhase.Preflight, EfhkGate24);

        Assert.Null(result.Cleared);
        Assert.Null(result.Ignored);
    }

    [Fact]
    public void ARouteChange_IsNoClear()
    {
        var intake = new TaxiRouteIntake();
        intake.Observe(Route, Gate, "04R", FlightPhase.Preflight, EfhkGate24);

        var other = Route with { Route = "AC, VG, Z, ZS, RWY04R" };
        var result = intake.Observe(other, Gate, "04R", FlightPhase.Preflight, EfhkGate24);

        Assert.NotNull(result.Route);
        Assert.Null(result.Cleared);
    }

    [Fact]
    public void AfterAClear_TheSameRouteAgain_IsAChange_AndALaterClearIsReportedAgain()
    {
        var intake = new TaxiRouteIntake();
        intake.Observe(Route, Gate, "04R", FlightPhase.Preflight, EfhkGate24);
        Assert.NotNull(intake.Observe(NoRoute, Gate, "04R", FlightPhase.Preflight, EfhkGate24).Cleared);

        Assert.NotNull(intake.Observe(Route, Gate, "04R", FlightPhase.Preflight, EfhkGate24).Route);
        Assert.NotNull(intake.Observe(NoRoute, Gate, "04R", FlightPhase.TaxiOut, EfhkGate24).Cleared);
    }

    [Fact]
    public void AnIgnoredStaleRoute_DoesNotClearTheHeldRoute()
    {
        // A route of another flight (with points, far away) is still ignored: the held route stays.
        var intake = new TaxiRouteIntake();
        intake.Observe(Route, Gate, "04R", FlightPhase.Preflight, EfhkGate24);
        var stale = new TaxiRouteReading(
            "A, B, RWY34", [new TaxiPoint(40.52, 22.97), new TaxiPoint(40.51, 22.98)], new TaxiHoldPoint(40.50986, 22.97557, 214));

        var result = intake.Observe(stale, Gate, "04R", FlightPhase.Preflight, EfhkGate24);

        Assert.NotNull(result.Ignored);
        Assert.Null(result.Cleared);
        Assert.Null(result.Route);
    }
}
