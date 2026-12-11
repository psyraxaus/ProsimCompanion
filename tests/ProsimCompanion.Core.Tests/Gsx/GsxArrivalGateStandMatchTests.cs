using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Airports.Parking;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Gsx;
using ProsimCompanion.Gsx.Gate;
using ProsimCompanion.Gsx.Menu;
using ProsimCompanion.Gsx.Protocol;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>
/// LGTS 2026-12-11 (rc.15, FIN1897): SayIntentions assigned "TERMINAL 2 GATE 10B". The
/// catalogue of profile and scenery knew 55 stands and no 10B (the scenery names PARKING 10,
/// 10L, 10M), the text as typed was refused, and the refusal listed GSX's own "Gate 10",
/// "Gate 10A", "Gate 10B" as nearest. The pilot picked Gate 10B in GSX; the app sent its
/// request three more times after landing. No recording file exists: the sequences are built
/// from the session notes.
/// </summary>
public sealed class GsxArrivalGateStandMatchTests : IDisposable
{
    private const string SayIntentionsGate = "TERMINAL 2 GATE 10B";

    private readonly FakeGsxRemoteApi _api = new();
    private readonly FakePhaseSource _phases = new();
    private readonly FakeDataRefs _refs = new();
    private readonly StubSimVars _simVars = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly SceneryCatalogue _catalogue = new();
    private readonly GsxOptions _options = new() { MenuOpenTimeoutMs = 300, IntentVerifyTimeoutMs = 300 };

    public void Dispose() => _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private GsxGateSelectionService Service()
    {
        var options = new FakeOptionsMonitor(_options);
        var executor = new GsxMenuIntentExecutor(
            _api,
            new GsxMenuOpener(_api, Moq.Mock.Of<ISimVars>(), NullLogger<GsxMenuOpener>.Instance),
            options,
            NullLogger<GsxMenuIntentExecutor>.Instance);
        _refs.Values[ProsimDataRefNames.FmsDestination.Name] = "LGTS";
        return new GsxGateSelectionService(_api, executor, _phases, _refs, _simVars, _eventLog,
            NullLogger<GsxGateSelectionService>.Instance, options, _catalogue);
    }

    private static JsonObject Parking(string facility, string gate, int number)
        => new() { ["uiName"] = $"{facility} | {gate}", ["uiGateName"] = gate, ["bglName"] = gate, ["number"] = number };

    /// <summary>GSX's own list at LGTS, as the refusal of 06:08:33Z showed it.</summary>
    private void GsxListsLgts(params JsonObject[] extra)
    {
        var parkings = new JsonArray(
            Parking("Terminal/Main Apron", "Gate 10", 10),
            Parking("Terminal/Main Apron", "Gate 10A", 10),
            Parking("Terminal/Main Apron", "Gate 10B", 10),
            Parking("Terminal/Main Apron", "Gate 12A", 12));
        foreach (var parking in extra)
        {
            parkings.Add(parking);
        }

        _api.Mirror.ApplyState("handlerData", new JsonObject { ["airport"] = new JsonObject { ["icao"] = "LGTS", ["parkings"] = parkings } });
    }

    /// <summary>GSX accepts its own gate names and refuses every other text.</summary>
    private void GsxAcceptsItsOwnNames()
        => _api.OnCommand = (verb, args) =>
        {
            if (verb != "gate.select")
            {
                return new GsxCommandResult(true, "ok", null, null);
            }

            var gate = args?["gate"]?.ToString();
            return gate is "Gate 10" or "Gate 10A" or "Gate 10B"
                ? new GsxCommandResult(true, "ok", new JsonObject { ["gate"] = new JsonObject { ["uiName"] = gate, ["gate"] = gate, ["number"] = 10, ["bglName"] = gate } }, null)
                : new GsxCommandResult(false, "not_found", null, new JsonObject { ["code"] = "not_found" });
        };

    private void GsxRefusesEverything()
        => _api.OnCommand = (verb, _) => verb == "gate.select"
            ? new GsxCommandResult(false, "not_found", null, new JsonObject { ["code"] = "not_found" })
            : new GsxCommandResult(true, "ok", null, null);

    /// <summary>Arms the request while GSX is not Ready, then the descent with LGTS loaded.</summary>
    private async Task ArmAndDispatchAsync(GsxGateSelectionService service, string gate)
    {
        _api.Readiness = GsxReadiness.ConnectedGsxNotRunning;
        service.RequestGate(gate);
        _phases.Data = new FlightDataSnapshot { IsValid = true, OnGround = false, GroundSpeedKt = 300, AnyEngineRunning = true };
        _phases.SetPhase(FlightPhase.Descent);
        GsxListsLgts();
        _api.Mirror.ApplyState("airport", new JsonObject { ["icao"] = "LGTS" });
        _api.Readiness = GsxReadiness.Ready;
        await service.TryDispatchAsync();
    }

    private List<string?> GateSelectTokens()
    {
        lock (_api.Commands)
        {
            return [.. _api.Commands.Where(c => c.Verb == "gate.select").Select(c => c.Args?["gate"]?.ToString())];
        }
    }

    [Fact]
    public async Task Terminal2Gate10B_FindsGsxsGate10B()
    {
        GsxAcceptsItsOwnNames();
        using var service = Service();

        await ArmAndDispatchAsync(service, SayIntentionsGate);

        Assert.Equal(["Gate 10B"], GateSelectTokens());
        Assert.Equal(GsxGateRequestStatus.Assigned, service.Status);
        Assert.Equal("Gate 10B", service.AssignedGate?.GsxName);
    }

    [Fact]
    public async Task Terminal2Gate10_FindsGate10_NotASuffixStand()
    {
        GsxAcceptsItsOwnNames();
        using var service = Service();

        await ArmAndDispatchAsync(service, "TERMINAL 2 GATE 10");

        // The scenery's PARKING 10 goes first (number, default name); GSX's own name ends it.
        Assert.Equal("Gate 10", GateSelectTokens()[^1]);
        Assert.DoesNotContain("Gate 10A", GateSelectTokens());
        Assert.DoesNotContain("Gate 10B", GateSelectTokens());
        Assert.Equal("Gate 10", service.AssignedGate?.GsxName);
    }

    [Fact]
    public async Task TwoStands10B_AtDifferentFacilities_NoneIsGuessed()
    {
        GsxRefusesEverything();
        using var service = Service();
        _api.Readiness = GsxReadiness.ConnectedGsxNotRunning;
        service.RequestGate(SayIntentionsGate);
        _phases.Data = new FlightDataSnapshot { IsValid = true, OnGround = false, GroundSpeedKt = 300, AnyEngineRunning = true };
        _phases.SetPhase(FlightPhase.Descent);
        GsxListsLgts(Parking("Cargo Apron", "Gate 10B", 110));
        _api.Mirror.ApplyState("airport", new JsonObject { ["icao"] = "LGTS" });
        _api.Readiness = GsxReadiness.Ready;

        await service.TryDispatchAsync();

        Assert.Equal([SayIntentionsGate], GateSelectTokens()); // the text as typed only
        Assert.Equal(GsxGateRequestStatus.Failed, service.Status);
    }

    [Fact]
    public async Task APlainToken_GoesOutAsBefore()
    {
        GsxRefusesEverything();
        using var service = Service();

        await ArmAndDispatchAsync(service, "10B");

        Assert.Equal("10B", GateSelectTokens()[0]);
        Assert.DoesNotContain("Gate 10B", GateSelectTokens());
    }

    [Fact]
    public async Task GsxNamesOurStand_UnderAnotherFacilityName_TheRequestIsFulfilled_NoMoreSends()
    {
        // 06:15:35Z "GSX identified the parking Terminal/Main Apron|Gate 10B".
        GsxRefusesEverything();
        using var service = Service();
        await ArmAndDispatchAsync(service, SayIntentionsGate);
        Assert.Equal(GsxGateRequestStatus.Failed, service.Status);
        var sends = GateSelectTokens().Count;

        _api.Mirror.ApplyState("parking", JsonValue.Create("Terminal/Main Apron|Gate 10B"));

        Assert.Equal(GsxGateRequestStatus.Assigned, service.Status);
        Assert.Equal("Gate 10B", service.AssignedGate?.GsxName);
        await service.TryDispatchAsync();
        Assert.Equal(sends, GateSelectTokens().Count);
    }

    [Fact]
    public async Task ThePilotPicksAnotherStandInGsx_OurRequestIsCancelled_AndNeverSentAgain()
    {
        GsxRefusesEverything();
        using var service = Service();
        await ArmAndDispatchAsync(service, "TERMINAL 2 GATE 14");
        var sends = GateSelectTokens().Count;

        Assert.True(service.TryYieldTo("Terminal/Main Apron Gate 10B")); // 'Change Facility [...]' of 05:43:36Z

        Assert.Null(service.RequestedGate);
        Assert.Equal(GsxGateRequestStatus.Idle, service.Status);
        _phases.SetPhase(FlightPhase.TaxiIn);
        await service.TryDispatchAsync();
        await Task.Delay(100);
        Assert.Equal(sends, GateSelectTokens().Count);
    }

    [Fact]
    public async Task AnotherStand_WithoutTheDestinationLoaded_IsNotTakenAsThePilotsPick()
    {
        using var service = Service();
        _api.Readiness = GsxReadiness.ConnectedGsxNotRunning;
        service.RequestGate("TERMINAL 2 GATE 14");
        _phases.SetPhase(FlightPhase.Cruise);
        await Task.Yield();

        Assert.False(service.TryYieldTo("Apron 1W Gate 36B")); // may be the stand of the departure

        Assert.Equal("TERMINAL 2 GATE 14", service.RequestedGate);
    }

    [Fact]
    public void BeforeDeparture_GsxsStandSaysNothingAboutTheArrivalGate()
    {
        using var service = Service();
        _api.Readiness = GsxReadiness.ConnectedGsxNotRunning;
        service.RequestGate(SayIntentionsGate);
        _phases.SetPhase(FlightPhase.Preflight);

        Assert.False(service.TryYieldTo("Terminal/Main Apron|Gate 10B"));

        Assert.Equal(GsxGateRequestStatus.Armed, service.Status);
    }

    [Fact]
    public async Task CouatlRestart_TheCatalogueIsReadAgain_AndAFailedRequestRunsAgain()
    {
        // 05:40:03-20Z the owner added an LGTS profile and restarted Couatl; 05:40:27Z the
        // log still said "matches none of the 55 stands".
        GsxRefusesEverything();
        using var service = Service();
        _api.Mirror.ApplyState("startup", new JsonObject { ["sid"] = 1657762767 });
        await ArmAndDispatchAsync(service, SayIntentionsGate);
        Assert.Equal(GsxGateRequestStatus.Failed, service.Status);
        Assert.DoesNotContain(true, _catalogue.Refreshes);
        var sends = GateSelectTokens().Count;

        GsxAcceptsItsOwnNames();
        _api.Mirror.ApplyState("startup", new JsonObject { ["sid"] = 1671276741 });

        await WaitUntilAsync(() => service.Status == GsxGateRequestStatus.Assigned);
        Assert.Contains(true, _catalogue.Refreshes);
        Assert.True(GateSelectTokens().Count > sends);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && !condition())
        {
            await Task.Delay(25);
        }

        Assert.True(condition());
    }

    /// <summary>LGTS as the MSFS scenery lists it: PARKING 10, 10L, 10M - no 10B.</summary>
    private sealed class SceneryCatalogue : IAirportParkingCatalog
    {
        public List<bool> Refreshes { get; } = [];

        public Task<AirportParkings?> GetAsync(string icao, bool refresh = false, CancellationToken cancellationToken = default)
        {
            lock (Refreshes)
            {
                Refreshes.Add(refresh);
            }

            var parkings = new List<AirportParking>
            {
                AirportParking.Bare(new ParkingIdentity(ParkingName.Parking, 10, ""), ParkingDataSources.Facility),
                AirportParking.Bare(new ParkingIdentity(ParkingName.Parking, 10, "L"), ParkingDataSources.Facility),
                AirportParking.Bare(new ParkingIdentity(ParkingName.Parking, 10, "M"), ParkingDataSources.Facility),
            };
            return Task.FromResult<AirportParkings?>(new AirportParkings("LGTS", parkings, ParkingDataSources.Facility, [], DateTimeOffset.UnixEpoch));
        }
    }

    private sealed class FakeOptionsMonitor(GsxOptions value) : IOptionsMonitor<GsxOptions>
    {
        public GsxOptions CurrentValue { get; } = value;
        public GsxOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<GsxOptions, string?> listener) => null;
    }

    private sealed class StubSimVars : ISimVars
    {
        public IDataRefSubscription SubscribeDynamic(string simVarName, string unit, DataRefTier tier) => new StubSubscription { Name = simVarName };

        public Task WriteAsync(string simVarName, double value, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubSubscription : IDataRefSubscription
    {
        public required string Name { get; init; }
        public object? RawValue => null;
        public bool IsStale => false;
        public DateTimeOffset? LastUpdatedUtc => null;
        public event EventHandler? ValueChanged { add { } remove { } }
        public T GetValue<T>(T fallback) => fallback;
        public void Dispose() { }
    }
}
