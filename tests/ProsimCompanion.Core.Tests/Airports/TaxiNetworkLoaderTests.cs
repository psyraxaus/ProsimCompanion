using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Airports.Taxi;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Speech;
using Xunit;

namespace ProsimCompanion.Core.Tests.Airports;

/// <summary>When the taxi network is asked for (2026-12-13): only while a feature needs it,
/// the origin before departure and the destination from the top of descent; cached per ICAO.</summary>
public sealed class TaxiNetworkLoaderTests
{
    [Fact]
    public async Task WithNoFeatureThatNeedsIt_TheSimulatorIsNeverAsked()
    {
        // The state of this commit, and of every later one with its options off: no
        // ITaxiNetworkNeed is true, so no trigger - OFP, phase, top of descent - loads anything.
        var source = new CountingSource();
        var rig = new Rig(source, needs: []);
        rig.Loader.Start();

        rig.Ofp.Set(new OfpData { OriginIcao = "LGTS", DestinationIcao = "EFHK" });
        foreach (var phase in Enum.GetValues<FlightPhase>())
        {
            rig.Flight.SetPhase(phase);
        }

        rig.Signals.RaiseTodApproaching(new TodApproaching(10, 80, 200, 120, 38000, 179, 450, 10));
        await rig.Loader.EvaluateAsync(topOfDescent: false);
        await rig.Loader.EvaluateAsync(topOfDescent: true);

        Assert.Empty(source.Asked);

        var off = new Rig(source, needs: [new Need(false), new Need(false)]);
        off.Ofp.Set(new OfpData { OriginIcao = "LGTS", DestinationIcao = "EFHK" });
        off.Flight.SetPhase(FlightPhase.Preflight);
        await off.Loader.EvaluateAsync(topOfDescent: false);
        await off.Loader.EvaluateAsync(topOfDescent: true);

        Assert.Empty(source.Asked);
    }

    [Fact]
    public async Task WithANeed_TheOriginLoadsBeforeDeparture_AndTheDestinationFromTopOfDescent_OnceEach()
    {
        var source = new CountingSource();
        var rig = new Rig(source, needs: [new Need(false), new Need(true)]);
        rig.Ofp.Set(new OfpData { OriginIcao = "lgts", DestinationIcao = "EFHK" });

        rig.Flight.SetPhase(FlightPhase.Preflight);
        await rig.Loader.EvaluateAsync(topOfDescent: false);
        rig.Flight.SetPhase(FlightPhase.TaxiOut);
        await rig.Loader.EvaluateAsync(topOfDescent: false);
        Assert.Equal(["LGTS"], source.Asked);

        rig.Flight.SetPhase(FlightPhase.Cruise);
        await rig.Loader.EvaluateAsync(topOfDescent: false);
        Assert.Equal(["LGTS"], source.Asked);

        await rig.Loader.EvaluateAsync(topOfDescent: true);
        rig.Flight.SetPhase(FlightPhase.Descent);
        await rig.Loader.EvaluateAsync(topOfDescent: false);
        rig.Flight.SetPhase(FlightPhase.TaxiIn);
        await rig.Loader.EvaluateAsync(topOfDescent: false);
        Assert.Equal(["LGTS", "EFHK"], source.Asked);

        Assert.Same(TaxiFixtures.Network("LGTS"), rig.Catalog.Cached("LGTS"));
        Assert.Same(TaxiFixtures.Network("EFHK"), rig.Catalog.Cached("efhk"));
        Assert.Null(rig.Catalog.Cached("EGLL"));
    }

    [Theory]
    [InlineData(FlightPhase.ColdAndDark, false, "LGTS")]
    [InlineData(FlightPhase.Preflight, false, "LGTS")]
    [InlineData(FlightPhase.Departure, false, "LGTS")]
    [InlineData(FlightPhase.PushbackAndStart, false, "LGTS")]
    [InlineData(FlightPhase.TaxiOut, false, "LGTS")]
    [InlineData(FlightPhase.TakeoffRoll, false, null)]
    [InlineData(FlightPhase.Climb, false, null)]
    [InlineData(FlightPhase.Cruise, false, null)]
    [InlineData(FlightPhase.Cruise, true, "EFHK")]
    [InlineData(FlightPhase.Descent, false, "EFHK")]
    [InlineData(FlightPhase.Approach, false, "EFHK")]
    [InlineData(FlightPhase.LandingRollout, false, "EFHK")]
    [InlineData(FlightPhase.TaxiIn, false, "EFHK")]
    [InlineData(FlightPhase.Shutdown, false, null)]
    [InlineData(FlightPhase.Unknown, false, null)]
    public void WhichAirport(FlightPhase phase, bool topOfDescent, string? expected)
        => Assert.Equal(expected, TaxiNetworkLoader.AirportToLoad(phase, topOfDescent, " lgts ", "EFHK"));

    [Fact]
    public void WithoutAnOfp_NoAirport()
    {
        Assert.Null(TaxiNetworkLoader.AirportToLoad(FlightPhase.Preflight, false, "", "EFHK"));
        Assert.Null(TaxiNetworkLoader.AirportToLoad(FlightPhase.Descent, false, "LGTS", null));
    }

    [Fact]
    public async Task AMiss_IsNotKept_TheNextCallAsksAgain()
    {
        var source = new CountingSource { Connected = false };
        var rig = new Rig(source, needs: [new Need(true)]);

        Assert.Null(await rig.Catalog.GetAsync("LGTS"));
        Assert.Null(rig.Catalog.Cached("LGTS"));

        source.Connected = true;
        Assert.NotNull(await rig.Catalog.GetAsync("LGTS"));
        Assert.NotNull(await rig.Catalog.GetAsync("lgts "));

        Assert.Equal(["LGTS", "LGTS"], source.Asked);
    }

    [Fact]
    public void TheLoadEvent_HasTheCountsTheTimeAndTheRefusedLists()
    {
        var json = JsonSerializer.Serialize(TaxiNetworkCatalog.LoadedEvent(TaxiFixtures.Network("LGTS"), 412, ["taxiNames"]));

        Assert.Equal("""{"icao":"LGTS","runways":2,"points":562,"paths":667,"names":19,"ms":412,"refusedLists":["taxiNames"]}""", json);
    }

    private sealed class Need(bool needed) : ITaxiNetworkNeed
    {
        public bool IsNeeded { get; } = needed;
    }

    private sealed class CountingSource : ITaxiNetworkSource
    {
        public List<string> Asked { get; } = [];

        public bool Connected { get; set; } = true;

        public Task<TaxiNetworkLoad?> LoadAsync(string icao, CancellationToken cancellationToken = default)
        {
            Asked.Add(icao);
            return Task.FromResult(Connected ? new TaxiNetworkLoad(TaxiFixtures.Network(icao), []) : null);
        }
    }

    private sealed class Rig
    {
        public Rig(ITaxiNetworkSource source, IEnumerable<ITaxiNetworkNeed> needs)
        {
            Catalog = new TaxiNetworkCatalog([source], SpeechTestSupport.TempEventLog(), NullLogger<TaxiNetworkCatalog>.Instance);
            Loader = new TaxiNetworkLoader(Ofp, Flight, Signals, Catalog, needs, NullLogger<TaxiNetworkLoader>.Instance);
        }

        public OfpStore Ofp { get; } = new();

        public FakePhaseSource Flight { get; } = new();

        public GroundOpsSignals Signals { get; } = new();

        public TaxiNetworkCatalog Catalog { get; }

        public TaxiNetworkLoader Loader { get; }
    }
}
