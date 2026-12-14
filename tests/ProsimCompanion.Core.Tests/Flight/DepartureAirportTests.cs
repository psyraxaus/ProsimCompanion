using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Airports;
using ProsimCompanion.Core.Airports.Taxi;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Airports;
using ProsimCompanion.Core.Tests.Diagnostics.Ecam;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Core.Weather;
using ProsimCompanion.Gsx.Automation;
using ProsimCompanion.Gsx.Services;
using Xunit;

namespace ProsimCompanion.Core.Tests.Flight;

/// <summary>
/// Commit BC (rc.19, 2026-12-15). After the day ended at Rovaniemi the turnaround (Shutdown →
/// Preflight) put the departure side back on the plan just flown: the de-icing decision and
/// the taxi network read Helsinki, the airport the aircraft had left.
/// </summary>
public sealed class DepartureAirportTests
{
    private static readonly AirportLocation Efhk = new("EFHK", new GeoPoint(60.3172, 24.9633), 179, "test");
    private static readonly AirportLocation Efro = new("EFRO", new GeoPoint(66.5648, 25.8304), 642, "test");
    private static readonly AirportLocation Efou = new("EFOU", new GeoPoint(64.9301, 25.3546), 47, "test");

    // A stand at Rovaniemi, about 1 km from the reference point.
    private static readonly GeoPoint AtRovaniemi = new(66.5590, 25.8250);
    private static readonly GeoPoint AtHelsinki = new(60.3200, 24.9500);
    private static readonly GeoPoint AtOulu = new(64.9320, 25.3600);

    private static FlightProgressSnapshot Progress(GeoPoint? position, AirportLocation? origin = null, AirportLocation? destination = null, AirportLocation? alternate = null)
        => new() { Position = position, Origin = origin ?? Efhk, Destination = destination ?? Efro, Alternate = alternate };

    // ---- the rule ----

    [Fact]
    public void AtThePlansOrigin_ThePlanDecides()
    {
        var choice = DepartureAirportRule.Choose("EFHK", FlightPhase.Preflight, Progress(AtHelsinki));

        Assert.Equal("EFHK", choice.Icao);
        Assert.False(choice.ByPosition);
    }

    [Theory]
    [InlineData(FlightPhase.Preflight)]          // the turnaround after the arrival or the day end
    [InlineData(FlightPhase.Shutdown)]
    [InlineData(FlightPhase.PushbackAndStart)]
    [InlineData(FlightPhase.TaxiOut)]
    public void AtTheDestinationOfThePlanJustFlown_ThePositionDecides(FlightPhase phase)
    {
        var choice = DepartureAirportRule.Choose("EFHK", phase, Progress(AtRovaniemi));

        Assert.Equal("EFRO", choice.Icao);
        Assert.Equal("EFHK", choice.PlannedIcao);
        Assert.True(choice.ByPosition);
        Assert.True(choice.PlannedDistanceKm > 600);
        Assert.True(choice.DistanceKm < DepartureAirportRule.RadiusKm);
    }

    [Fact]
    public void AfterADiversion_TheAlternateIsTheAirport()
    {
        var choice = DepartureAirportRule.Choose("EFHK", FlightPhase.Preflight, Progress(AtOulu, alternate: Efou));

        Assert.Equal("EFOU", choice.Icao);
        Assert.True(choice.ByPosition);
    }

    [Fact]
    public void ANewPlanFromThisAirport_EndsTheRule()
    {
        // The next OFP: EFRO → EFHK, the aircraft still at Rovaniemi.
        var choice = DepartureAirportRule.Choose("EFRO", FlightPhase.Preflight, Progress(AtRovaniemi, origin: Efro, destination: Efhk));

        Assert.Equal("EFRO", choice.Icao);
        Assert.False(choice.ByPosition);
    }

    [Fact]
    public void NoPlanAirportNear_ThePlanDecides_AsBefore()
    {
        // Somewhere else (a sim reposition): the position names no airport of the plan.
        var choice = DepartureAirportRule.Choose("EFHK", FlightPhase.Preflight, Progress(new GeoPoint(51.4700, -0.4543)));

        Assert.Equal("EFHK", choice.Icao);
        Assert.False(choice.ByPosition);
    }

    [Fact]
    public void JustOutsideTheRadiusOfTheDestination_IsNotAtIt()
    {
        // About 12 km north of the EFRO reference point.
        var choice = DepartureAirportRule.Choose("EFHK", FlightPhase.Preflight, Progress(new GeoPoint(66.6730, 25.8304)));

        Assert.Equal("EFHK", choice.Icao);
        Assert.False(choice.ByPosition);
    }

    [Theory]
    [InlineData(FlightPhase.InitialClimb)]
    [InlineData(FlightPhase.Cruise)]
    [InlineData(FlightPhase.Approach)]           // on final to EFRO: inside its radius, still not departing from it
    public void InTheAir_ThePlanDecides(FlightPhase phase)
        => Assert.Equal("EFHK", DepartureAirportRule.Choose("EFHK", phase, Progress(AtRovaniemi)).Icao);

    [Fact]
    public void WithoutAPosition_OrWithoutCoordinates_ThePlanDecides()
    {
        Assert.Equal("EFHK", DepartureAirportRule.Choose("EFHK", FlightPhase.Preflight, Progress(null)).Icao);
        Assert.Equal("EFHK", DepartureAirportRule.Choose("EFHK", FlightPhase.Preflight, FlightProgressSnapshot.Empty with { Position = AtRovaniemi }).Icao);
    }

    [Fact]
    public void CoordinatesOfAnotherPlan_AreNotUsed()
    {
        // The progress snapshot still holds the previous plan's airports.
        var stale = Progress(AtRovaniemi, origin: new AirportLocation("EGLL", new GeoPoint(51.47, -0.45), 83, "test"));

        var choice = DepartureAirportRule.Choose("EFHK", FlightPhase.Preflight, stale);

        Assert.Equal("EFHK", choice.Icao);
        Assert.False(choice.ByPosition);
    }

    [Fact]
    public void NoPlan_NoAirport()
    {
        Assert.Null(DepartureAirportRule.Choose(null, FlightPhase.Preflight, Progress(AtRovaniemi)).Icao);
        Assert.Null(DepartureAirportRule.Choose("  ", FlightPhase.Preflight, Progress(AtRovaniemi)).Icao);
    }

    [Fact]
    public void ThePlansOrigin_IsUpperCased()
        => Assert.Equal("EFHK", DepartureAirportRule.Choose("efhk", FlightPhase.Preflight, Progress(AtHelsinki)).Icao);

    // ---- the source ----

    private sealed class Rig
    {
        public Rig()
        {
            Ofp.Set(new OfpData { OriginIcao = "EFHK", DestinationIcao = "EFRO" });
            Flight.SetPhase(FlightPhase.Preflight);
            Source = new DepartureAirportSource(Ofp, Flight, ProgressStore, SpeechTestSupport.TempEventLog(), NullLogger<DepartureAirportSource>.Instance);
        }

        public OfpStore Ofp { get; } = new();

        public FakePhaseSource Flight { get; } = new();

        public FlightProgressStore ProgressStore { get; } = new();

        public DepartureAirportSource Source { get; }

        public void At(GeoPoint position, AirportLocation? origin = null, AirportLocation? destination = null)
            => ProgressStore.Update(_ => Progress(position, origin, destination));
    }

    [Fact]
    public void Source_FollowsThePlanThePhaseAndThePosition()
    {
        var rig = new Rig();
        rig.At(AtHelsinki);
        Assert.Equal("EFHK", rig.Source.CurrentIcao);

        // Flown to Rovaniemi; the plan is still EFHK → EFRO.
        rig.At(AtRovaniemi);
        Assert.Equal("EFRO", rig.Source.CurrentIcao);
        Assert.Equal("EFRO", rig.Source.CurrentIcao); // read again: the same answer

        // The next plan is loaded.
        rig.Ofp.Set(new OfpData { OriginIcao = "EFRO", DestinationIcao = "EFHK" });
        rig.At(AtRovaniemi, origin: Efro, destination: Efhk);
        Assert.Equal("EFRO", rig.Source.CurrentIcao);
    }

    // ---- the taxi network ----

    private sealed class Need : ITaxiNetworkNeed
    {
        public bool IsNeeded => true;
    }

    private sealed class CountingSource : ITaxiNetworkSource
    {
        public List<string> Asked { get; } = [];

        public Task<TaxiNetworkLoad?> LoadAsync(string icao, CancellationToken cancellationToken = default)
        {
            Asked.Add(icao);
            return Task.FromResult<TaxiNetworkLoad?>(new TaxiNetworkLoad(TaxiFixtures.Network(icao), []));
        }
    }

    [Fact]
    public async Task TaxiNetwork_AfterTheTurnaround_IsTheAirportTheAircraftIsAt()
    {
        var rig = new Rig();
        rig.At(AtRovaniemi);
        var source = new CountingSource();
        var catalog = new TaxiNetworkCatalog([source], SpeechTestSupport.TempEventLog(), NullLogger<TaxiNetworkCatalog>.Instance);
        using var loader = new TaxiNetworkLoader(
            rig.Ofp, rig.Flight, new GroundOpsSignals(), catalog, [new Need()], NullLogger<TaxiNetworkLoader>.Instance, rig.Source);

        await loader.EvaluateAsync(topOfDescent: false);

        Assert.Equal(["EFRO"], source.Asked);
    }

    [Fact]
    public async Task TaxiNetwork_WithoutTheSource_ReadsThePlan_AsBefore()
    {
        var rig = new Rig();
        rig.At(AtRovaniemi);
        var source = new CountingSource();
        var catalog = new TaxiNetworkCatalog([source], SpeechTestSupport.TempEventLog(), NullLogger<TaxiNetworkCatalog>.Instance);
        using var loader = new TaxiNetworkLoader(
            rig.Ofp, rig.Flight, new GroundOpsSignals(), catalog, [new Need()], NullLogger<TaxiNetworkLoader>.Instance);

        await loader.EvaluateAsync(topOfDescent: false);

        Assert.Equal(["EFHK"], source.Asked);
    }

    // ---- the de-icing decision ----

    private sealed class ReadyForPush : IDeicePushReadinessSource
    {
        public DeicePushReadiness Read() => new([], DoorsKnown: true, BridgeGone: true, FinalLoadsheetSent: true);
    }

    private sealed class FixedDeparture(string icao) : IDepartureAirportSource
    {
        public string? CurrentIcao => icao;
    }

    [Theory]
    [InlineData(true, "EFRO")]
    [InlineData(false, "EFHK")]   // without the source: the plan's origin, as before
    public void DeiceDecision_IsForTheAirportTheAircraftIsAt(bool withSource, string expected)
    {
        var signals = new GroundOpsSignals();
        using var store = new DeiceRequestStore(signals);
        var ofp = new OfpStore();
        ofp.Set(new OfpData { OriginIcao = "EFHK", DestinationIcao = "EFRO" });
        var phase = new FakePhaseSource();
        phase.SetPhase(FlightPhase.Preflight);
        var options = new GsxOptions();
        options.Deice.AutoRequest = GsxDeiceOptions.AutoRequestAsk;
        options.Deice.AskWhen = GsxDeiceOptions.AskWhenReadyForPushback;
        options.Deice.RequirePrecipitation = false; // a cold OAT alone decides
        var monitor = new Mock<IOptionsMonitor<GsxOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(options);
        var dataRefs = new TableDataRefs();
        var cycle = new DepartureCycleState();
        using var service = new GsxDeiceRequestService(
            store, cycle, ofp, new HeroWeatherStore(), phase,
            new GsxServiceLifecycleTracker(NullLogger<GsxServiceLifecycleTracker>.Instance),
            Mock.Of<IGsxServiceControl>(), dataRefs, monitor.Object, new GsxDiagnosticsStore(), signals,
            SpeechTestSupport.TempEventLog(), NullLogger<GsxDeiceRequestService>.Instance,
            new ReadyForPush(), withSource ? new FixedDeparture("EFRO") : null);
        cycle.MarkStarted();
        cycle.MarkComplete();
        service.Start();
        dataRefs.Push(ProsimDataRefNames.TemperatureOat.Name, -12.0);
        service.ReadyTick();

        var snapshot = store.Snapshot();
        Assert.Equal(DeicePolicyVerdict.Ask, snapshot.Verdict);
        Assert.Equal(expected, snapshot.Icao);
    }
}
