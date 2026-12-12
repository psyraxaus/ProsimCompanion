using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Airports.Taxi;
using ProsimCompanion.Sim.Facilities;
using Xunit;

namespace ProsimCompanion.Core.Tests.Sim;

/// <summary>The taxi lists over facility data (2026-12-13): the definitions, rows → Core rows,
/// and the request plumbing without a simulator - one request per list, a refused list
/// leaves the rest loaded.</summary>
public sealed class TaxiFacilityServiceTests
{
    private static readonly FacilityAirportRow Airport = new() { Latitude = 40.5197, Longitude = 22.9709, AltitudeM = 2 };

    [Fact]
    public void OneDefinitionPerList_EachWithTheAirportHeaderOfTheParkingDefinition()
    {
        Assert.Equal(["runways", "runwaysPlain", "taxiPoints", "taxiPaths", "taxiNames"], TaxiFacilityDefinitions.Lists.Select(l => l.Name));
        // FacilityAirportRow is the one AIRPORT struct of the session: every definition must
        // open with exactly the header fields the parking definition has.
        var header = FacilityDefinition.Fields.Skip(1).TakeWhile(f => !f.StartsWith("OPEN ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(["LATITUDE", "LONGITUDE", "ALTITUDE", "N_TAXI_PARKINGS", "N_JETWAYS"], header);
        Assert.All(TaxiFacilityDefinitions.Lists, list =>
        {
            Assert.Equal("OPEN AIRPORT", list.Fields[0]);
            Assert.Equal(header, list.Fields.Skip(1).Take(header.Length));
            Assert.StartsWith("OPEN ", list.Fields[header.Length + 1], StringComparison.Ordinal);
            Assert.Equal("CLOSE AIRPORT", list.Fields[^1]);
            Assert.Equal(list.Fields.Count(f => f.StartsWith("OPEN ", StringComparison.Ordinal)), list.Fields.Count(f => f.StartsWith("CLOSE ", StringComparison.Ordinal)));
        });
    }

    [Fact]
    public void OnlyTheFieldsTheProbeUsed()
    {
        string[] Body(int list) => [.. TaxiFacilityDefinitions.Lists[list].Fields.Skip(6).SkipLast(1)];

        Assert.Equal(
            ["OPEN TAXI_PATH", "TYPE", "WIDTH", "WEIGHT", "RUNWAY_NUMBER", "RUNWAY_DESIGNATOR", "START", "END", "NAME_INDEX", "CLOSE TAXI_PATH"],
            Body(TaxiFacilityDefinitions.TaxiPaths));
        Assert.Equal(["OPEN TAXI_POINT", "TYPE", "ORIENTATION", "BIAS_X", "BIAS_Z", "CLOSE TAXI_POINT"], Body(TaxiFacilityDefinitions.TaxiPoints));
        Assert.Equal(["OPEN TAXI_NAME", "NAME", "CLOSE TAXI_NAME"], Body(TaxiFacilityDefinitions.TaxiNames));
        Assert.Equal(
            ["OPEN RUNWAY", "LATITUDE", "LONGITUDE", "ALTITUDE", "HEADING", "LENGTH", "WIDTH", "SURFACE", "PRIMARY_NUMBER", "PRIMARY_DESIGNATOR", "SECONDARY_NUMBER", "SECONDARY_DESIGNATOR", "CLOSE RUNWAY"],
            Body(TaxiFacilityDefinitions.RunwaysPlain));
        Assert.Equal(
            ["OPEN PRIMARY_THRESHOLD", "LENGTH", "WIDTH", "ENABLE", "CLOSE PRIMARY_THRESHOLD", "OPEN SECONDARY_THRESHOLD", "LENGTH", "WIDTH", "ENABLE", "CLOSE SECONDARY_THRESHOLD", "CLOSE RUNWAY"],
            Body(TaxiFacilityDefinitions.Runways).Skip(12));
    }

    [Fact]
    public void ToRows_PutsEachThresholdOnTheRunwayBeforeIt_PrimaryFirst()
    {
        object[] runwayRows =
        [
            Airport,
            new FacilityRunwayRow { Latitude = 60.32, Longitude = 24.95, HeadingDeg = 48f, LengthM = 3507f, WidthM = 60f, PrimaryNumber = 4, PrimaryDesignator = 2, SecondaryNumber = 22, SecondaryDesignator = 1 },
            new FacilityPavementRow { LengthM = 309f },
            new FacilityPavementRow { LengthM = 0f },
            new FacilityRunwayRow { Latitude = 60.32, Longitude = 24.92, HeadingDeg = 47.5f, LengthM = 3052f, WidthM = 60f, PrimaryNumber = 4, PrimaryDesignator = 1, SecondaryNumber = 22, SecondaryDesignator = 2 },
            new FacilityPavementRow { LengthM = 0f },
            new FacilityPavementRow { LengthM = 60f },
        ];

        var rows = TaxiFacilityService.ToRows(
            Airport,
            runwayRows,
            [new FacilityTaxiPointRow { Type = 5, BiasX = 10f, BiasZ = -20f }],
            [new FacilityTaxiPathRow { Type = 4, Start = 0, End = 1, NameIndex = 3, RunwayNumber = 16 }],
            [new FacilityTaxiNameRow { Name = "" }, new FacilityTaxiNameRow { Name = " A4 " }]);

        Assert.Equal(40.5197, rows.Reference!.Value.LatitudeDeg);
        Assert.Equal(2, rows.Runways!.Count);
        Assert.Equal((309d, 0d), (rows.Runways[0].PrimaryDisplacedM, rows.Runways[0].SecondaryDisplacedM));
        Assert.Equal((0d, 60d), (rows.Runways[1].PrimaryDisplacedM, rows.Runways[1].SecondaryDisplacedM));
        Assert.Equal(new TaxiPointRow(5, 10, -20), rows.Points!.Single());
        Assert.Equal(new TaxiPathRow(4, 16, 0, 0, 1, 3), rows.Paths!.Single());
        Assert.Equal(["", "A4"], rows.Names);
    }

    [Fact]
    public void ToRows_AListThatDidNotArrive_StaysNull()
    {
        var rows = TaxiFacilityService.ToRows(null, null, null, null, null);

        Assert.Null(rows.Reference);
        Assert.Null(rows.Runways);
        Assert.Null(rows.Points);
        Assert.Null(rows.Paths);
        Assert.Null(rows.Names);
    }

    [Fact]
    public async Task NotConnected_AnswersNull_AndSendsNothing()
    {
        using var service = new TaxiFacilityService(NullLogger<TaxiFacilityService>.Instance);

        Assert.Null(await service.LoadAsync("LGTS"));
        Assert.Null(await service.LoadAsync(" "));
    }

    [Fact]
    public async Task EveryListIsItsOwnRequest_AndThePlainRunwayListIsNotAskedWhenTheNestedOneAnswered()
    {
        using var service = new TaxiFacilityService(NullLogger<TaxiFacilityService>.Instance);
        var sim = new FakeSim(service);
        service.Attach(sim.Request);

        var load = await service.LoadAsync("lgts");

        Assert.Equal(
            [(TaxiFacilityDefinitions.Runways, "LGTS"), (TaxiFacilityDefinitions.TaxiPoints, "LGTS"), (TaxiFacilityDefinitions.TaxiPaths, "LGTS"), (TaxiFacilityDefinitions.TaxiNames, "LGTS")],
            sim.Requests);
        Assert.NotNull(load);
        Assert.Empty(load!.RefusedLists);
        Assert.Equal("LGTS", load.Network.Icao);
        Assert.Single(load.Network.Runways);
        Assert.Equal(309, load.Network.Runways[0].Primary.DisplacedThresholdM, 0);
        Assert.Equal(2, load.Network.Nodes.Count);
        Assert.Equal("A", Assert.Single(load.Network.Edges).Name);
    }

    [Fact]
    public async Task ARefusedNestedRunwayList_FallsBackToThePlainOne()
    {
        using var service = new TaxiFacilityService(NullLogger<TaxiFacilityService>.Instance);
        var sim = new FakeSim(service) { RefuseDefinitionOf = TaxiFacilityDefinitions.Runways };
        service.Attach(sim.Request);

        var load = await service.LoadAsync("LGTS");

        Assert.Equal(["runways"], load!.RefusedLists);
        Assert.Contains((TaxiFacilityDefinitions.RunwaysPlain, "LGTS"), sim.Requests);
        Assert.Single(load.Network.Runways);
        Assert.Equal(0, load.Network.Runways[0].Primary.DisplacedThresholdM);

        // Refused for the session: the next airport does not ask for that list again.
        sim.Requests.Clear();
        await service.LoadAsync("EFHK");
        Assert.DoesNotContain(sim.Requests, r => r.List == TaxiFacilityDefinitions.Runways);
    }

    [Theory]
    [InlineData(TaxiFacilityDefinitions.TaxiNames, "taxiNames")]
    [InlineData(TaxiFacilityDefinitions.TaxiPaths, "taxiPaths")]
    [InlineData(TaxiFacilityDefinitions.TaxiPoints, "taxiPoints")]
    public async Task ARefusedList_LeavesTheRestLoaded(int list, string name)
    {
        using var service = new TaxiFacilityService(NullLogger<TaxiFacilityService>.Instance);
        var sim = new FakeSim(service) { RefuseDefinitionOf = list };
        service.Attach(sim.Request);

        var load = await service.LoadAsync("LGTS");

        Assert.Equal([name], load!.RefusedLists);
        Assert.Single(load.Network.Runways);
        Assert.Equal(list == TaxiFacilityDefinitions.TaxiPoints ? 0 : 2, load.Network.Nodes.Count);
        if (list == TaxiFacilityDefinitions.TaxiNames)
        {
            Assert.Equal("", Assert.Single(load.Network.Edges).Name);
        }
    }

    [Fact]
    public async Task ARequestTheSimulatorRejects_FailsThatListOnly_AndIsAskedAgainNextTime()
    {
        using var service = new TaxiFacilityService(NullLogger<TaxiFacilityService>.Instance);
        var sim = new FakeSim(service) { FailRequestOf = TaxiFacilityDefinitions.TaxiPaths };
        service.Attach(sim.Request);

        var load = await service.LoadAsync("LGTS");
        Assert.Equal(["taxiPaths"], load!.RefusedLists);
        Assert.Empty(load.Network.Edges);

        sim.FailRequestOf = -1;
        sim.Requests.Clear();
        load = await service.LoadAsync("LGTS");
        Assert.Empty(load!.RefusedLists);
        Assert.Contains((TaxiFacilityDefinitions.TaxiPaths, "LGTS"), sim.Requests);
    }

    [Fact]
    public async Task AListThatNeverEnds_TimesOut_AndTheRestLoads()
    {
        using var service = new TaxiFacilityService(NullLogger<TaxiFacilityService>.Instance) { Timeout = TimeSpan.FromMilliseconds(50) };
        var sim = new FakeSim(service) { SilentOn = TaxiFacilityDefinitions.TaxiNames };
        service.Attach(sim.Request);

        var load = await service.LoadAsync("LGTS");

        Assert.Equal(["taxiNames"], load!.RefusedLists);
        Assert.Equal(2, load.Network.Nodes.Count);
    }

    [Fact]
    public async Task ADisconnect_FailsThePendingRequest_AndNothingLoads()
    {
        using var service = new TaxiFacilityService(NullLogger<TaxiFacilityService>.Instance);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Attach((_, _, _) =>
        {
            asked.TrySetResult();
            return true;
        });

        var loading = service.LoadAsync("LGTS");
        await asked.Task;
        service.Detach();

        Assert.Null(await loading);
    }

    /// <summary>Answers each list as the simulator does: the AIRPORT row, the list's rows, the end.</summary>
    private sealed class FakeSim(TaxiFacilityService service)
    {
        public List<(int List, string Icao)> Requests { get; } = [];

        public int RefuseDefinitionOf { get; init; } = -1;

        public int FailRequestOf { get; set; } = -1;

        public int SilentOn { get; init; } = -1;

        public bool Request(int list, string icao, uint requestId)
        {
            Requests.Add((list, icao));
            Assert.True(requestId >= TaxiFacilityService.RequestIdBase);
            if (list == SilentOn)
            {
                return true;
            }

            if (list == RefuseDefinitionOf)
            {
                service.MarkListRefused(list, "NAME_UNRECOGNIZED");
                return true;
            }

            if (list == FailRequestOf)
            {
                service.OnFailed(requestId, "ERROR");
                return true;
            }

            service.OnRow(requestId, Airport);
            switch (list)
            {
                case TaxiFacilityDefinitions.Runways:
                    service.OnRow(requestId, Runway());
                    service.OnRow(requestId, new FacilityPavementRow { LengthM = 309f });
                    service.OnRow(requestId, new FacilityPavementRow());
                    break;
                case TaxiFacilityDefinitions.RunwaysPlain:
                    service.OnRow(requestId, Runway());
                    break;
                case TaxiFacilityDefinitions.TaxiPoints:
                    service.OnRow(requestId, new FacilityTaxiPointRow { Type = 1 });
                    service.OnRow(requestId, new FacilityTaxiPointRow { Type = 5, BiasX = 100f });
                    break;
                case TaxiFacilityDefinitions.TaxiPaths:
                    service.OnRow(requestId, new FacilityTaxiPathRow { Type = 1, Start = 0, End = 1, NameIndex = 1 });
                    break;
                case TaxiFacilityDefinitions.TaxiNames:
                    service.OnRow(requestId, new FacilityTaxiNameRow { Name = "" });
                    service.OnRow(requestId, new FacilityTaxiNameRow { Name = "A" });
                    break;
            }

            service.OnEnd(requestId);
            return true;
        }

        private static FacilityRunwayRow Runway()
            => new() { Latitude = 40.52, Longitude = 22.97, HeadingDeg = 166f, LengthM = 2423f, WidthM = 45f, PrimaryNumber = 16, SecondaryNumber = 34 };
    }
}
