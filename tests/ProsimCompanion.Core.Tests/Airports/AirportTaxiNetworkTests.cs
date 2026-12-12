using ProsimCompanion.Core.Airports.Taxi;
using ProsimCompanion.Core.Flight;
using Xunit;

namespace ProsimCompanion.Core.Tests.Airports;

/// <summary>The taxi network built from the simulator's facility rows (2026-12-13), against
/// the three airports of the 2026-12-12 data spike. The counts are the spike report's.</summary>
public sealed class AirportTaxiNetworkTests
{
    private static readonly string[] LgtsDepartureNames = ["D", "C", "A4", "A", "A6"];
    private static readonly string[] EfhkArrivalNamesInTheScenery = ["WM", "WL", "W", "G", "ZG", "VG", "AC"];

    [Theory]
    [InlineData("EFHK", 3, 69, 36)]
    [InlineData("LGTS", 2, 18, 17)]
    [InlineData("EGLL", 2, 91, 44)]
    public void TheSpikesCounts_PerAirport(string icao, int runways, int taxiwayNames, int holdShorts)
    {
        var network = TaxiFixtures.Network(icao);

        Assert.Equal(icao, network.Icao);
        Assert.Equal(runways, network.Runways.Count);
        Assert.Equal(taxiwayNames, network.TaxiwayNames.Count);
        Assert.Equal(holdShorts, network.HoldShortCount);
    }

    [Theory]
    [InlineData("EFHK", 2395, 43)] // path 2394 + taxi 1
    [InlineData("LGTS", 581, 36)]
    [InlineData("EGLL", 5470, 44)] // path 5453 + taxi 17; the 36 closed paths are left out
    public void TaxiwayAndRunwayEdges_ParkingVehicleAndClosedPathsLeftOut(string icao, int taxiways, int runwayEdges)
    {
        var network = TaxiFixtures.Network(icao);

        Assert.Equal(taxiways, network.Edges.Count(e => e.Kind == TaxiEdgeKind.Taxiway));
        Assert.Equal(runwayEdges, network.Edges.Count(e => e.Kind == TaxiEdgeKind.Runway));
    }

    [Fact]
    public void Lgts_StoresItsTaxiwaysAsType1Only()
    {
        var paths = TaxiFixtures.Rows("LGTS").Paths!;

        Assert.Equal(581, paths.Count(p => p.Type == AirportTaxiNetwork.PathTypeTaxi));
        Assert.DoesNotContain(paths, p => p.Type == AirportTaxiNetwork.PathTypePath);
    }

    [Fact]
    public void Efhk_StoresNearlyEveryTaxiwayAsType4_AndBothTypesAreTaxiways()
    {
        var paths = TaxiFixtures.Rows("EFHK").Paths!;

        Assert.Equal(2394, paths.Count(p => p.Type == AirportTaxiNetwork.PathTypePath));
        Assert.Equal(1, paths.Count(p => p.Type == AirportTaxiNetwork.PathTypeTaxi));
        // A reader that took type 1 only would see one taxiway at Helsinki.
        Assert.Equal(2395, TaxiFixtures.Network("EFHK").Edges.Count(e => e.Kind == TaxiEdgeKind.Taxiway));
    }

    [Fact]
    public void ClosedPaths_AreSkipped()
    {
        var rows = TaxiFixtures.Rows("EGLL");
        Assert.Equal(36, rows.Paths!.Count(p => p.Type == AirportTaxiNetwork.PathTypeClosed));

        var closedOnly = rows with { Paths = [.. rows.Paths!.Where(p => p.Type == AirportTaxiNetwork.PathTypeClosed)] };

        Assert.Empty(AirportTaxiNetwork.Build("EGLL", closedOnly).Edges);
    }

    [Fact]
    public void RunwayNumberAndDesignator_AreReadOnType2Only()
    {
        // EFHK PATH rows carry runway "16" and "34", an EGLL CLOSED row carries 959447040:
        // rubbish on every type but RUNWAY.
        Assert.Contains(TaxiFixtures.Rows("EFHK").Paths!, p => p.Type == AirportTaxiNetwork.PathTypePath && p.RunwayNumber != 0);

        foreach (var icao in new[] { "EFHK", "LGTS", "EGLL" })
        {
            var network = TaxiFixtures.Network(icao);
            Assert.All(network.Edges.Where(e => e.Kind == TaxiEdgeKind.Taxiway), e => Assert.Null(e.Runway));
            Assert.All(network.Edges.Where(e => e.Kind == TaxiEdgeKind.Runway), e => Assert.NotNull(network.RunwayOf(e.Runway)));
        }
    }

    [Fact]
    public void Indexes_AreZeroBased()
    {
        // Point 0 of LGTS is BIAS_X 258.1 east, BIAS_Z -1056.9 (south): 40.510228 N 22.9739667 E
        // in the dump. Path 0 starts at point 137.
        var rows = TaxiFixtures.Rows("LGTS");
        var network = TaxiFixtures.Network("LGTS");

        Assert.Equal(rows.Points!.Count, network.Nodes.Count);
        Assert.Equal(0, network.Nodes[0].Index);
        Assert.Equal(40.510228, network.Nodes[0].Position.LatitudeDeg, 5);
        Assert.Equal(22.9739667, network.Nodes[0].Position.LongitudeDeg, 5);
        Assert.Equal(137, rows.Paths![0].Start);
        // Name index 0 is the empty name.
        Assert.Equal("", rows.Names![0]);
        Assert.DoesNotContain("", network.TaxiwayNames);
    }

    [Fact]
    public void BiasX_IsEast_BiasZ_IsNorth()
    {
        var reference = new GeoPoint(40.0, 23.0);
        var rows = new TaxiNetworkRows(reference, [], [new TaxiPointRow(1, 1000, 0), new TaxiPointRow(1, 0, 1000)], [], []);

        var network = AirportTaxiNetwork.Build("TEST", rows);

        Assert.True(network.Nodes[0].Position.LongitudeDeg > reference.LongitudeDeg);
        Assert.Equal(reference.LatitudeDeg, network.Nodes[0].Position.LatitudeDeg, 9);
        Assert.True(network.Nodes[1].Position.LatitudeDeg > reference.LatitudeDeg);
        Assert.Equal(reference.LongitudeDeg, network.Nodes[1].Position.LongitudeDeg, 9);
        // The offset rule (111,320 m per degree) and the distance rule (earth radius 6,371 km)
        // differ by 0.1 %: 1 m in a kilometre, nothing inside an airport.
        Assert.InRange(TaxiGeo.DistanceM(reference, network.Nodes[0].Position), 998, 1002);
        Assert.InRange(TaxiGeo.DistanceM(reference, network.Nodes[1].Position), 998, 1002);
    }

    [Fact]
    public void HoldShort_IsPointType5()
    {
        var rows = new TaxiNetworkRows(
            new GeoPoint(40.0, 23.0),
            [],
            [new TaxiPointRow(1, 0, 0), new TaxiPointRow(5, 10, 0), new TaxiPointRow(2, 20, 0), new TaxiPointRow(4, 30, 0), new TaxiPointRow(6, 40, 0)],
            [],
            []);

        var network = AirportTaxiNetwork.Build("TEST", rows);

        Assert.Equal([false, true, false, false, false], network.Nodes.Select(n => n.IsHoldShort));
    }

    [Fact]
    public void ThePrimaryEnd_IsHalfALengthBehindTheCentre_AlongTheHeading()
    {
        // LGTS 10/28: heading 103.92 true, 3438.55 m. The dump's ends (the probe's figures,
        // checked on the rig against all seven runways): 10 at 40.5241249 N 22.9475540 E,
        // 28 at 40.5166915 N 22.9869938 E.
        var runway = TaxiFixtures.Network("LGTS").RunwayOf("10")!;

        Assert.Equal("10", runway.Primary.Designator);
        Assert.Equal("28", runway.Secondary.Designator);
        Assert.True(TaxiGeo.DistanceM(runway.Primary.Position, new GeoPoint(40.5241249, 22.947554)) < 1);
        Assert.True(TaxiGeo.DistanceM(runway.Secondary.Position, new GeoPoint(40.5166915, 22.9869938)) < 1);
        // 10 is the west end: the heading (east-south-east) leaves from it.
        Assert.True(runway.Primary.Position.LongitudeDeg < runway.Secondary.Position.LongitudeDeg);
        Assert.InRange(TaxiGeo.DistanceM(runway.Primary.Position, runway.Secondary.Position), runway.LengthM * 0.998, runway.LengthM * 1.002);
    }

    [Fact]
    public void BothEnds_NameTheSameRunway()
    {
        var network = TaxiFixtures.Network("EFHK");

        var runway = network.RunwayOf("22L");

        Assert.NotNull(runway);
        Assert.Same(runway, network.RunwayOf("04R"));
        Assert.Same(runway, network.RunwayOf("RW4R"));
        Assert.Equal("04R", runway!.Primary.Designator);
        Assert.Equal("22L", runway.Secondary.Designator);
        Assert.Null(network.RunwayOf("09"));
        Assert.Null(network.RunwayOf(null));
    }

    [Fact]
    public void DisplacedThresholds_AreOnTheirRunwayEnd()
    {
        var efhk = TaxiFixtures.Network("EFHK");
        var egll = TaxiFixtures.Network("EGLL");

        Assert.Equal(309, efhk.RunwayOf("04R")!.Primary.DisplacedThresholdM, 0);
        Assert.Equal(0, efhk.RunwayOf("04R")!.Secondary.DisplacedThresholdM, 0);
        Assert.Equal(60, efhk.RunwayOf("22R")!.Secondary.DisplacedThresholdM, 0);
        Assert.Equal(308, egll.RunwayOf("09R")!.Primary.DisplacedThresholdM, 0);
        Assert.All(TaxiFixtures.Network("LGTS").Runways, r => Assert.Equal(0, r.Primary.DisplacedThresholdM + r.Secondary.DisplacedThresholdM));
    }

    [Fact]
    public void TheNamesOfTheFlightOf20261212()
    {
        // LGTS departure "C, A4, A, RWY28, A6, RWY34": every taxiway is in the scenery.
        var lgts = TaxiFixtures.Network("LGTS").TaxiwayNames;
        Assert.All(LgtsDepartureNames, name => Assert.Contains(name, lgts));
        // EFHK arrival "WM, WL, W, G, PG, RWY22L, ZG, VG, AC": the scenery has no "PG".
        var efhk = TaxiFixtures.Network("EFHK").TaxiwayNames;
        Assert.All(EfhkArrivalNamesInTheScenery, name => Assert.Contains(name, efhk));
        Assert.DoesNotContain("PG", efhk);
    }

    [Theory]
    [InlineData("runways")]
    [InlineData("points")]
    [InlineData("paths")]
    [InlineData("names")]
    public void ARefusedList_LeavesTheRestLoaded(string refused)
    {
        var all = TaxiFixtures.Rows("LGTS");
        var rows = refused switch
        {
            "runways" => all with { Runways = null },
            "points" => all with { Points = null },
            "paths" => all with { Paths = null },
            _ => all with { Names = null },
        };

        var network = AirportTaxiNetwork.Build("LGTS", rows);

        Assert.Equal(refused == "runways" ? 0 : 2, network.Runways.Count);
        Assert.Equal(refused == "points" ? 0 : 562, network.Nodes.Count);
        // Paths need the points; without the names the taxiways are there, unnamed.
        Assert.Equal(refused is "points" or "paths" ? 0 : 581, network.Edges.Count(e => e.Kind == TaxiEdgeKind.Taxiway));
        Assert.Equal(refused is "points" or "paths" or "names" ? 0 : 18, network.TaxiwayNames.Count);
    }

    [Fact]
    public void APathWithAnIndexOutsideThePointList_IsSkipped()
    {
        var rows = new TaxiNetworkRows(
            new GeoPoint(40.0, 23.0),
            [],
            [new TaxiPointRow(1, 0, 0), new TaxiPointRow(1, 100, 0)],
            [new TaxiPathRow(1, 0, 0, 0, 1, 1), new TaxiPathRow(1, 0, 0, 0, 2, 1), new TaxiPathRow(1, 0, 0, -1, 1, 1), new TaxiPathRow(1, 0, 0, 1, 1, 1), new TaxiPathRow(1, 0, 0, 1, 0, 9)],
            ["", " a "]);

        var network = AirportTaxiNetwork.Build("test", rows);

        Assert.Equal("TEST", network.Icao);
        Assert.Equal(2, network.Edges.Count);
        Assert.Equal("A", network.Edges[0].Name);
        Assert.Equal(100, network.Edges[0].LengthM, 0);
        Assert.Equal("", network.Edges[1].Name); // name index outside the list
        Assert.Equal(2, network.EdgesAt(0).Count);
        Assert.Empty(network.EdgesAt(7));
    }

    [Theory]
    [InlineData(4, 1, "04L")]
    [InlineData(22, 2, "22R")]
    [InlineData(9, 3, "09C")]
    [InlineData(34, 0, "34")]
    [InlineData(37, 0, "N")]
    [InlineData(0, 0, "")]
    [InlineData(959447040, 76, "")]
    public void RunwayDesignators(int number, int designator, string expected)
        => Assert.Equal(expected, AirportTaxiNetwork.RunwayDesignator(number, designator));
}
