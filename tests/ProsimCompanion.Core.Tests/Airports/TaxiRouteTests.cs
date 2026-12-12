using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Airports.Taxi;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Tests.Speech;
using Xunit;

namespace ProsimCompanion.Core.Tests.Airports;

/// <summary>SayIntentions' taxi route in parts and on the scenery's network (2026-12-13),
/// with every real route of the flight of 2026-12-12 and the arrival of the day before.</summary>
public sealed class TaxiRouteTests
{
    // ---- the parser ----

    [Fact]
    public void TheDepartureRoute_InParts()
    {
        var route = TaxiRouteParser.Parse(" C, A4, A, RWY28, A6, RWY34 ")!;

        Assert.Equal("C, A4, A, RWY28, A6, RWY34", route.Text);
        Assert.Equal(
            [(TaxiRouteTokenKind.Taxiway, "C"), (TaxiRouteTokenKind.Taxiway, "A4"), (TaxiRouteTokenKind.Taxiway, "A"), (TaxiRouteTokenKind.Runway, "28"), (TaxiRouteTokenKind.Taxiway, "A6"), (TaxiRouteTokenKind.Runway, "34")],
            route.Tokens.Select(t => (t.Kind, t.Text)));
        Assert.Equal(["C", "A4", "A", "A6"], route.Taxiways);
        Assert.Null(route.LeadingRunway);
        Assert.Equal("34", route.TrailingRunway);
    }

    [Fact]
    public void TheRolloutRoute_StartsOnTheRunwayBeingVacated()
    {
        var route = TaxiRouteParser.Parse("RWY04L, WM, WL, W, G, PG, RWY22L, ZG, VG, AC")!;

        Assert.Equal("04L", route.LeadingRunway);
        Assert.Null(route.TrailingRunway);
        Assert.Equal(["WM", "WL", "W", "G", "PG", "ZG", "VG", "AC"], route.Taxiways);
        Assert.Equal("22L", route.Tokens[6].Text);
    }

    [Theory]
    [InlineData("rwy4r", TaxiRouteTokenKind.Runway, "04R")]
    [InlineData("RWY 16", TaxiRouteTokenKind.Runway, "16")]
    [InlineData("RWY09C", TaxiRouteTokenKind.Runway, "09C")]
    [InlineData("RWY", TaxiRouteTokenKind.Taxiway, "RWY")]
    [InlineData("R", TaxiRouteTokenKind.Taxiway, "R")]
    [InlineData("RWY123", TaxiRouteTokenKind.Taxiway, "RWY123")]
    [InlineData("link  42", TaxiRouteTokenKind.Taxiway, "LINK 42")]
    public void OnePart(string text, TaxiRouteTokenKind kind, string expected)
    {
        var token = Assert.Single(TaxiRouteParser.Parse(text)!.Tokens);

        Assert.Equal((kind, expected), (token.Kind, token.Text));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(" , ,")]
    public void NoText_NoRoute(string? text) => Assert.Null(TaxiRouteParser.Parse(text));

    [Fact]
    public void ALoneRunwayPart_IsNotARunwayBeingVacated()
    {
        var route = TaxiRouteParser.Parse("RWY34")!;

        Assert.Null(route.LeadingRunway);
        Assert.Equal("34", route.TrailingRunway);
    }

    // ---- runway names ----

    [Theory]
    [InlineData("04R", "22L")]
    [InlineData("22L", "04R")]
    [InlineData("10", "28")]
    [InlineData("34", "16")]
    [InlineData("36", "18")]
    [InlineData("18", "36")]
    [InlineData("09C", "27C")]
    [InlineData("4L", "22R")]
    [InlineData("RW28", "10")]
    public void TheOtherEnd(string designator, string expected) => Assert.Equal(expected, TaxiRunwayNames.Reciprocal(designator));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("37")]
    [InlineData("00")]
    [InlineData("A4")]
    [InlineData("04X")]
    public void NoRunway_NoOtherEnd(string? designator) => Assert.Null(TaxiRunwayNames.Reciprocal(designator));

    [Fact]
    public void ReciprocalEnds_AreTheSameRunway_WithAndWithoutTheNetwork()
    {
        var efhk = TaxiFixtures.Network("EFHK");

        Assert.True(TaxiRunwayNames.SameRunway("22L", "04R"));
        Assert.True(TaxiRunwayNames.SameRunway("22L", "04R", efhk));
        Assert.True(TaxiRunwayNames.SameRunway("4R", "RW04R", efhk));
        Assert.False(TaxiRunwayNames.SameRunway("22L", "04L"));
        Assert.False(TaxiRunwayNames.SameRunway("22L", "04L", efhk));
        Assert.False(TaxiRunwayNames.SameRunway("22L", "15", efhk));
        Assert.False(TaxiRunwayNames.SameRunway("22L", null));
    }

    [Theory]
    [InlineData(TaxiFlight20261212.LgtsTaxiClearance, "34,28")]
    [InlineData(TaxiFlight20261212.LgtsCrossClearance, "28")]
    [InlineData(TaxiFlight20261212.EfhkTaxiClearance, "04R")]
    [InlineData(TaxiFlight20261212.EfhkCrossClearance, "04R")]
    [InlineData("Roger, hold-short runway 34", "34")]
    [InlineData("hold-short-of runway 34, landing traffic, an ATR 1 mile final", "34")]
    [InlineData("Line up and wait runway two two left.", "22L")]
    [InlineData("cleared to land runway 4 centre", "04C")]
    [InlineData("Runway niner right, cleared for takeoff", "09R")]
    [InlineData("contact Tower on 118.6", "")]
    [InlineData("runway four four, cleared", "")]
    [InlineData("", "")]
    public void TheRunwaysAnAtcLineNames(string atc, string expected)
        => Assert.Equal(expected, string.Join(',', TaxiRunwayNames.InAtcLine(atc)));

    [Fact]
    public void TheSpokenDesignator_IsAtcs_WhenAtcNamesAnEndOfTheSameRunway()
    {
        // 2026-12-12: SayIntentions wrote RWY22L; Helsinki Ground said "hold-short-of runway 04R".
        Assert.Equal("04R", TaxiRunwayNames.SpokenDesignator("22L", TaxiFlight20261212.EfhkTaxiClearance));
        Assert.Equal("04R", TaxiRunwayNames.SpokenDesignator("22L", TaxiFlight20261212.EfhkCrossClearance, TaxiFixtures.Network("EFHK")));
        // ATC names the same end, another runway, or nothing: the route's designator.
        Assert.Equal("28", TaxiRunwayNames.SpokenDesignator("28", TaxiFlight20261212.LgtsTaxiClearance));
        Assert.Equal("22L", TaxiRunwayNames.SpokenDesignator("22L", "hold short of runway 15"));
        Assert.Equal("22L", TaxiRunwayNames.SpokenDesignator("22L", null));
    }

    // ---- the tracer, on the real routes ----

    [Fact]
    public void LgtsDeparture_AfterThePush_AllNamesFound_Runway28IsACrossing_Runway34IsTheTarget()
    {
        var snapshot = TaxiFlight20261212.LgtsAfterPush;

        var trace = TaxiRouteChecker.Trace(snapshot, TaxiFixtures.Network("LGTS"), TaxiFlight20261212.LgtsTaxiClearance);

        Assert.True(trace.OnNetwork);
        Assert.Equal(["C", "A4", "A", "A6"], trace.Found);
        Assert.Empty(trace.Missing);
        Assert.Empty(trace.Borrowed);
        var use = Assert.Single(trace.RunwayUses);
        Assert.Equal(("28", "28", TaxiRunwayUseKind.Crossing, true), (use.Designator, use.RouteDesignator, use.Kind, use.OnPath));
        Assert.InRange(use.OnRunwayM, 0, 149);
        Assert.Contains("under 150 m", use.Why, StringComparison.Ordinal);
        Assert.Equal(new TaxiTarget(TaxiTargetKind.HoldingPoint, "34"), trace.Target);
        Assert.Null(trace.VacatedRunway);
        WithinFifteenPercent(snapshot.LengthM, trace.LengthM);
        Assert.NotEmpty(trace.HoldShortPoints);
        Assert.Equal(["C", "A4", "A", "A6"], trace.Legs.Select(l => l.Label).Where(l => l != "(unnamed)").Distinct());
    }

    [Fact]
    public void LgtsDeparture_AtTheGate_TheSameRouteWithD_BorrowsAShortPieceOfC()
    {
        var snapshot = TaxiFlight20261212.LgtsAtTheGate;

        var trace = TaxiRouteChecker.Trace(snapshot, TaxiFixtures.Network("LGTS"));

        Assert.Equal(["D", "A4", "A", "A6"], trace.Found);
        Assert.Empty(trace.Missing);
        // The scenery joins D to A4 over 59 m of C (the spike saw the same on the arrival).
        var borrowed = Assert.Single(trace.Borrowed);
        Assert.Equal("C", borrowed.Name);
        Assert.InRange(borrowed.LengthM, 1, 149);
        Assert.Equal(TaxiRunwayUseKind.Crossing, Assert.Single(trace.RunwayUses).Kind);
        Assert.Equal(new TaxiTarget(TaxiTargetKind.HoldingPoint, "34"), trace.Target);
        WithinFifteenPercent(snapshot.LengthM, trace.LengthM);
    }

    [Fact]
    public void EfhkArrival_PgIsNotInTheScenery_Rwy22LIsACrossingOf04R22L_SaidAsAtcSaidIt()
    {
        var snapshot = TaxiFlight20261212.EfhkTaxiIn;
        var efhk = TaxiFixtures.Network("EFHK");

        var trace = TaxiRouteChecker.Trace(snapshot, efhk, TaxiFlight20261212.EfhkTaxiClearance);

        Assert.Equal(["WM", "WL", "W", "G", "ZG", "VG", "AC"], trace.Found);
        Assert.Equal(["PG"], trace.Missing);
        var use = Assert.Single(trace.RunwayUses);
        Assert.Equal(("04R", "22L", TaxiRunwayUseKind.Crossing, true), (use.Designator, use.RouteDesignator, use.Kind, use.OnPath));
        Assert.Contains("04R/22L", use.Why, StringComparison.Ordinal);
        Assert.Equal(new TaxiTarget(TaxiTargetKind.Gate, "Terminal 2 Gate 26"), trace.Target);
        Assert.Null(trace.VacatedRunway);
        WithinFifteenPercent(snapshot.LengthM, trace.LengthM);

        // Without an ATC line the route's own designator stands.
        Assert.Equal("22L", Assert.Single(TaxiRouteChecker.Trace(snapshot, efhk).RunwayUses).Designator);
    }

    [Fact]
    public void EfhkArrival_InTheRollout_StartsOnRunway04L_WhichIsVacated_NotCrossed()
    {
        var snapshot = TaxiFlight20261212.EfhkInTheRollout;

        var trace = TaxiRouteChecker.Trace(snapshot, TaxiFixtures.Network("EFHK"));

        Assert.Equal("04L", trace.VacatedRunway);
        Assert.Equal("22L", Assert.Single(trace.RunwayUses).RouteDesignator);
        Assert.Equal("RWY 04L/22R", trace.Legs[0].Label);
        Assert.Equal(["PG"], trace.Missing);
        Assert.Equal(new TaxiTarget(TaxiTargetKind.Gate, "Terminal 2 Gate 26"), trace.Target);
        WithinFifteenPercent(snapshot.LengthM, trace.LengthM);
    }

    [Fact]
    public void LgtsArrival_OfTheDayBefore_CrossesRunway28_ToTheGate()
    {
        var snapshot = TaxiFlight20261212.LgtsArrival20261211;

        var trace = TaxiRouteChecker.Trace(snapshot, TaxiFixtures.Network("LGTS"), "Taxi to stand 10B via A, cross runway 28, A4, D");

        Assert.Equal(["A", "A4", "D"], trace.Found);
        Assert.Empty(trace.Missing);
        Assert.Equal(("28", TaxiRunwayUseKind.Crossing), (trace.RunwayUses[0].Designator, trace.RunwayUses[0].Kind));
        Assert.Equal(new TaxiTarget(TaxiTargetKind.Gate, "Terminal 2 Gate 10B"), trace.Target);
        WithinFifteenPercent(snapshot.LengthM, trace.LengthM);
    }

    // ---- the tracer, built cases ----

    [Fact]
    public void ARunwayTheRouteTaxisAlong_IsABacktrack_WithTheMetresAsTheReason()
    {
        // A from the south to the west end of runway 09/27, 600 m along it, B off the east end.
        var trace = TaxiRouteTracer.Trace(RunwayBetweenTwoTaxiways(), TaxiRouteParser.Parse("A, RWY09, B")!, South(0), North(600), arrival: true, gate: "Stand 4");

        var use = Assert.Single(trace.RunwayUses);
        Assert.Equal(TaxiRunwayUseKind.Backtrack, use.Kind);
        Assert.InRange(use.OnRunwayM, 595, 605);
        Assert.Equal($"{use.OnRunwayM} m along runway 09/27, 150 m or more", use.Why);
        Assert.Single(trace.Backtracks);
        Assert.Empty(trace.Crossings);
        Assert.Equal(["A", "RWY 09/27", "B"], trace.Legs.Select(l => l.Label));
        Assert.Equal(new TaxiTarget(TaxiTargetKind.Gate, "Stand 4"), trace.Target);
    }

    [Fact]
    public void OnADeparture_ALeadingRunwayPart_IsInsideTheRoute_NotVacated()
    {
        var trace = TaxiRouteTracer.Trace(null, TaxiRouteParser.Parse("RWY28, A6, RWY34")!, null, null, arrival: false);

        Assert.Null(trace.VacatedRunway);
        Assert.Equal("28", Assert.Single(trace.RunwayUses).Designator);
        Assert.Equal(new TaxiTarget(TaxiTargetKind.HoldingPoint, "34"), trace.Target);
    }

    [Fact]
    public void WithoutANetwork_TheTextStillGivesTheCrossingsAndTheTarget()
    {
        var trace = TaxiRouteChecker.Trace(TaxiFlight20261212.EfhkTaxiIn, network: null, TaxiFlight20261212.EfhkCrossClearance);

        Assert.False(trace.OnNetwork);
        Assert.Empty(trace.Found);
        Assert.Empty(trace.Missing);
        Assert.Equal(0, trace.LengthM);
        var use = Assert.Single(trace.RunwayUses);
        Assert.Equal(("04R", "22L", TaxiRunwayUseKind.Crossing, false), (use.Designator, use.RouteDesignator, use.Kind, use.OnPath));
        Assert.Equal(new TaxiTarget(TaxiTargetKind.Gate, "Terminal 2 Gate 26"), trace.Target);
    }

    [Fact]
    public void ARouteOfNamesTheSceneryDoesNotHave_StillTraces_AndSaysSo()
    {
        var snapshot = TaxiFlight20261212.LgtsAfterPush with { Route = TaxiRouteParser.Parse("Q1, Q2, RWY34") };

        var trace = TaxiRouteChecker.Trace(snapshot, TaxiFixtures.Network("LGTS"));

        Assert.True(trace.OnNetwork);
        Assert.Empty(trace.Found);
        Assert.Equal(["Q1", "Q2"], trace.Missing);
        Assert.NotEmpty(trace.Borrowed);
        Assert.True(trace.LengthM > 1000);
    }

    [Fact]
    public void NoTarget_WhenTheRouteEndsOnATaxiwayAndThereIsNoGate()
        => Assert.Equal(TaxiTarget.None, TaxiRouteTracer.Trace(null, TaxiRouteParser.Parse("A, B")!, null, null, arrival: true).Target);

    // ---- the store and the check event ----

    [Fact]
    public void ARouteSayIntentionsCleared_ClearsTheStoredRoute()
    {
        var store = new TaxiRouteStore();
        var seen = new List<TaxiRouteSnapshot>();
        store.Changed += seen.Add;

        store.Set(TaxiFlight20261212.LgtsAfterPush);
        Assert.Equal("C, A4, A, RWY28, A6, RWY34", store.Current.Route!.Text);

        // 01:26:38Z: points 0. A text that came with no points is no route either.
        store.Set(TaxiFlight20261212.LgtsCleared with { Route = TaxiRouteParser.Parse("C, A4") });

        Assert.Null(store.Current.Route);
        Assert.Equal(0, store.Current.LengthM);
        Assert.Equal(2, seen.Count);
        Assert.Null(seen[1].Route);
    }

    [Theory]
    [InlineData(FlightPhase.Unknown, false)]
    [InlineData(FlightPhase.Departure, false)]
    [InlineData(FlightPhase.PushbackAndStart, false)]
    [InlineData(FlightPhase.TaxiOut, false)]
    [InlineData(FlightPhase.LandingRollout, true)]
    [InlineData(FlightPhase.TaxiIn, true)]
    [InlineData(FlightPhase.Shutdown, true)]
    public void WhichSideOfTheFlight(FlightPhase phase, bool arrival)
        => Assert.Equal(arrival, (TaxiFlight20261212.LgtsAfterPush with { Phase = phase }).IsArrival);

    [Fact]
    public void TheCheckEvent()
    {
        var trace = TaxiRouteChecker.Trace(TaxiFlight20261212.EfhkTaxiIn, TaxiFixtures.Network("EFHK"), TaxiFlight20261212.EfhkTaxiClearance);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(TaxiRouteChecker.CheckEvent(trace, "sayintentions")));
        var root = json.RootElement;

        Assert.Equal(
            ["route", "found", "missing", "borrowed", "lengthM", "crossings", "target", "vacated", "holdShortPoints", "source"],
            root.EnumerateObject().Select(p => p.Name));
        Assert.Equal("WM, WL, W, G, PG, RWY22L, ZG, VG, AC", root.GetProperty("route").GetString());
        Assert.Equal(7, root.GetProperty("found").GetArrayLength());
        Assert.Equal("PG", root.GetProperty("missing")[0].GetString());
        Assert.Equal(trace.LengthM, root.GetProperty("lengthM").GetInt32());
        var crossing = root.GetProperty("crossings")[0];
        Assert.Equal("04R", crossing.GetProperty("runway").GetString());
        Assert.Equal("22L", crossing.GetProperty("route").GetString());
        Assert.Equal("crossing", crossing.GetProperty("kind").GetString());
        Assert.Equal("Terminal 2 Gate 26", root.GetProperty("target").GetString());
        Assert.Equal("sayintentions", root.GetProperty("source").GetString());

        var departure = TaxiRouteChecker.Trace(TaxiFlight20261212.LgtsAfterPush, TaxiFixtures.Network("LGTS"));
        Assert.Contains("\"target\":\"holding point 34\"", JsonSerializer.Serialize(TaxiRouteChecker.CheckEvent(departure, "sayintentions")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheChecker_UsesTheNetworkOnlyWhenItIsAlreadyLoaded_AndNeverAsksForIt()
    {
        var source = new Source();
        var catalog = new TaxiNetworkCatalog([source], SpeechTestSupport.TempEventLog(), NullLogger<TaxiNetworkCatalog>.Instance);
        var routes = new TaxiRouteStore();
        var ofp = new OfpStore();
        ofp.Set(new OfpData { OriginIcao = "LGTS", DestinationIcao = "EFHK" });
        using var checker = new TaxiRouteChecker(routes, catalog, ofp, SpeechTestSupport.TempEventLog(), NullLogger<TaxiRouteChecker>.Instance);
        checker.Start();

        Assert.Null(checker.Trace());

        // No option loaded the network (the rc.17 state): the route arrives, nothing is asked,
        // and the trace is the text-only one.
        routes.Set(TaxiFlight20261212.LgtsAfterPush);
        Assert.Equal(0, source.Asked);
        Assert.False(checker.Trace()!.OnNetwork);

        // Once a feature has loaded it, the same route is on the network; the origin's before
        // the flight, the destination's after.
        await catalog.GetAsync("LGTS");
        await catalog.GetAsync("EFHK");
        Assert.Equal(2, source.Asked);
        Assert.True(checker.Trace()!.OnNetwork);
        Assert.Empty(checker.Trace()!.Missing);

        routes.Set(TaxiFlight20261212.EfhkTaxiIn);
        var arrival = checker.Trace(TaxiFlight20261212.EfhkTaxiClearance)!;
        Assert.Equal(["PG"], arrival.Missing);
        Assert.Equal("04R", arrival.RunwayUses[0].Designator);

        routes.Set(TaxiFlight20261212.LgtsCleared);
        Assert.Null(checker.Trace());
        Assert.Equal(2, source.Asked);
    }

    private static void WithinFifteenPercent(int sayIntentionsLengthM, int tracedLengthM)
        => Assert.InRange(tracedLengthM, sayIntentionsLengthM * 0.85, sayIntentionsLengthM * 1.15);

    private static readonly GeoPoint Reference = new(40.0, 23.0);

    private static GeoPoint South(double eastM) => TaxiGeo.Offset(Reference, eastM, -200);

    private static GeoPoint North(double eastM) => TaxiGeo.Offset(Reference, eastM, 200);

    private static AirportTaxiNetwork RunwayBetweenTwoTaxiways()
    {
        var centre = TaxiGeo.Offset(Reference, 300, 0);
        return AirportTaxiNetwork.Build("TEST", new TaxiNetworkRows(
            Reference,
            [new TaxiRunwayRow(centre.LatitudeDeg, centre.LongitudeDeg, 90, 600, 45, 9, 0, 27, 0, 0, 0)],
            [new TaxiPointRow(1, 0, -200), new TaxiPointRow(5, 0, -60), new TaxiPointRow(1, 0, 0), new TaxiPointRow(1, 600, 0), new TaxiPointRow(1, 600, 200)],
            [new TaxiPathRow(1, 0, 0, 0, 1, 1), new TaxiPathRow(1, 0, 0, 1, 2, 1), new TaxiPathRow(2, 9, 0, 2, 3, 0), new TaxiPathRow(1, 0, 0, 3, 4, 2)],
            ["", "A", "B"]));
    }

    private sealed class Source : ITaxiNetworkSource
    {
        public int Asked { get; private set; }

        public Task<TaxiNetworkLoad?> LoadAsync(string icao, CancellationToken cancellationToken = default)
        {
            Asked++;
            return Task.FromResult<TaxiNetworkLoad?>(new TaxiNetworkLoad(TaxiFixtures.Network(icao), []));
        }
    }
}
