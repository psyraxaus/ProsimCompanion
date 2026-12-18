using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Airports.Parking;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.Gate;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Speech;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gate;

/// <summary>
/// ESSA 2026-12-18 (rc.19 report, section 17): the pilot set "38". It resolved Ambiguous to a
/// "Gate 38" that only the GSX profile named, alternative "Gate F38" of the scenery.
/// SayIntentions assigned "TERMINAL 5 GATE F38" and the rule "the pilot's gate wins" ignored
/// it. A scenery stand now goes before a profile-only stand, and a gate from ATC that is one
/// of the other stands of the pilot's gate decides (or is put to the pilot).
/// </summary>
public sealed class ArrivalGateAtcTieBreakTests : IDisposable
{
    private const string AtcText = "TERMINAL 5 GATE F38";

    private static AirportParking Stand(ParkingName name, int number, ParkingDataSources sources, string? gateName = null)
        => AirportParking.Bare(new ParkingIdentity(name, number, ""), sources) with { GsxGateName = gateName };

    /// <summary>The flight's sources: the profile names "Gate 38", the scenery lists F38.</summary>
    private static readonly AirportParkings EssaAsFlown = new(
        "ESSA",
        [
            Stand(ParkingName.Gate, 38, ParkingDataSources.GsxIni, "Gate 38"),
            Stand(ParkingName.GateF, 38, ParkingDataSources.Facility),
            Stand(ParkingName.Gate, 12, ParkingDataSources.Facility),
        ],
        ParkingDataSources.GsxIni | ParkingDataSources.Facility,
        [],
        DateTimeOffset.UnixEpoch);

    /// <summary>Two scenery stands with the number: the source rank cannot decide.</summary>
    private static readonly AirportParkings TwoSceneryStands = new(
        "ESSA",
        [
            Stand(ParkingName.Gate, 38, ParkingDataSources.Facility),
            Stand(ParkingName.GateF, 38, ParkingDataSources.Facility),
            Stand(ParkingName.Gate, 12, ParkingDataSources.Facility),
        ],
        ParkingDataSources.Facility,
        [],
        DateTimeOffset.UnixEpoch);

    private readonly Mock<IFlightPhaseSource> _phase = new();
    private readonly Mock<IGsxGateControl> _gsx = new();
    private readonly Mock<IAirportParkingCatalog> _catalogue = new();
    private readonly OfpStore _ofp = new();
    private readonly GroundOpsSignals _signals = new();
    private readonly GateChoiceStore _choice;
    private readonly ProsimCompanion.Core.EventLog.JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private bool _ask = true;

    public ArrivalGateAtcTieBreakTests()
    {
        _choice = new GateChoiceStore(_signals);
        _phase.SetupGet(p => p.CurrentPhase).Returns(FlightPhase.Descent);
        _ofp.Set(new OfpData { DestinationIcao = "ESSA", FetchedAtUtc = DateTimeOffset.UtcNow });
        UseCatalogue(TwoSceneryStands);
    }

    public void Dispose() => _choice.Dispose();

    private void UseCatalogue(AirportParkings catalogue)
        => _catalogue.Setup(c => c.GetAsync("ESSA", It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(catalogue);

    private ArrivalGateCoordinator Create()
        => new(
            _phase.Object, _ofp, _gsx.Object, null, NullLogger<ArrivalGateCoordinator>.Instance,
            store: null, parkings: _catalogue.Object, eventLog: _eventLog, gateChoice: _choice, askPilotOnAmbiguousGate: () => _ask);

    private async Task<List<string>> OutcomesAsync()
    {
        await _eventLog.DisposeAsync();
        return [.. File.ReadAllLines(_eventLog.Path)
            .Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "arrival-gate-atc-match")
            .Select(e => e.GetProperty("payload").GetProperty("outcome").GetString()!)];
    }

    // ---- the resolver: a scenery stand goes before a profile-only stand ----

    [Fact]
    public void Resolver_PilotsBare38_TakesTheSceneryStandF38_NotTheProfileOnlyGate38()
    {
        var match = ParkingTokenResolver.Resolve(EssaAsFlown, "38")!;

        Assert.Equal(new ParkingIdentity(ParkingName.GateF, 38, ""), match.Parking.Identity);
        Assert.Equal(ParkingMatchConfidence.Ambiguous, match.Confidence);
        Assert.Equal(new ParkingIdentity(ParkingName.Gate, 38, ""), Assert.Single(match.Alternatives).Identity);
        Assert.Null(match.Caveat);
    }

    [Fact]
    public void Resolver_WithOneSourceTier_KeepsThePlainGateFirst()
    {
        var match = ParkingTokenResolver.Resolve(TwoSceneryStands, "38")!;

        Assert.Equal(new ParkingIdentity(ParkingName.Gate, 38, ""), match.Parking.Identity);
        Assert.Equal(ParkingMatchConfidence.Ambiguous, match.Confidence);
    }

    [Fact]
    public void Resolver_AtcText_IsExactlyF38()
    {
        var match = ParkingTokenResolver.Resolve(EssaAsFlown, AtcText)!;

        Assert.Equal(new ParkingIdentity(ParkingName.GateF, 38, ""), match.Parking.Identity);
        Assert.Equal(ParkingMatchConfidence.Exact, match.Confidence);
    }

    // ---- the pure tie-break ----

    [Fact]
    public void Decide_AtcNamesTheOtherStand_OfAnAmbiguousPilotGate()
    {
        var pilot = ParkingTokenResolver.Resolve(TwoSceneryStands, "38");
        Assert.Equal(AtcGateTie.AtcNamesTheAlternative, AtcGateTieBreak.Decide(pilot, ParkingTokenResolver.Resolve(TwoSceneryStands, AtcText)));
        Assert.Equal(AtcGateTie.SameStand, AtcGateTieBreak.Decide(pilot, ParkingTokenResolver.Resolve(TwoSceneryStands, "GATE 38")));
        // Another stand altogether: the pilot's gate wins as before.
        Assert.Equal(AtcGateTie.None, AtcGateTieBreak.Decide(pilot, ParkingTokenResolver.Resolve(TwoSceneryStands, "12")));
        // A pilot's gate that is not in doubt is never overruled.
        Assert.Equal(AtcGateTie.None, AtcGateTieBreak.Decide(ParkingTokenResolver.Resolve(TwoSceneryStands, "12"), ParkingTokenResolver.Resolve(TwoSceneryStands, AtcText)));
        Assert.Equal(AtcGateTie.None, AtcGateTieBreak.Decide(pilot, null));
        Assert.Equal(AtcGateTie.None, AtcGateTieBreak.Decide(null, pilot));
    }

    // ---- the coordinator ----

    [Fact]
    public async Task AsFlown_ThePilots38_IsAlreadyTheAtcStand_NothingChanges()
    {
        UseCatalogue(EssaAsFlown);
        using var coordinator = Create();
        coordinator.Confirm("38");

        Assert.Equal("same-stand", await coordinator.ConsiderAtcGateAsync(AtcText));

        Assert.Equal("38", coordinator.Snapshot().PendingGate);
        Assert.Null(_choice.Asking.Question);
    }

    [Fact]
    public async Task OptionOn_AsksThePilotOnce_WithBothGates_AtcFirst()
    {
        using var coordinator = Create();
        coordinator.Confirm("38");

        Assert.Equal("asked", await coordinator.ConsiderAtcGateAsync(AtcText));
        // The same reading again (SayIntentions repeats it): no second question, no new event.
        Assert.Equal("none", await coordinator.ConsiderAtcGateAsync(AtcText));

        var question = _choice.Asking.Question!;
        Assert.Equal("38", question.Subject);
        Assert.Equal(["F38", "38"], question.Choices.Select(c => c.Label));
        Assert.Contains("ATC assigned gate F38", question.Prompt, StringComparison.Ordinal);
        Assert.Equal("38", coordinator.Snapshot().PendingGate);
        Assert.Equal(["asked"], await OutcomesAsync());
    }

    [Fact]
    public async Task OptionOn_ThePilotPicksTheAtcGate_ItBecomesTheArrivalGate()
    {
        using var coordinator = Create();
        coordinator.Confirm("38");
        await coordinator.ConsiderAtcGateAsync(AtcText);

        Assert.True(_choice.Choose("F38", "web"));

        Assert.Equal(AtcText, coordinator.Snapshot().PendingGate);
        Assert.Equal(["asked", "answered-atc"], await OutcomesAsync());
    }

    [Fact]
    public async Task OptionOn_ThePilotKeepsTheOwnGate_NothingChanges()
    {
        using var coordinator = Create();
        coordinator.Confirm("38");
        await coordinator.ConsiderAtcGateAsync(AtcText);

        Assert.True(_choice.Choose("38", "voice"));

        Assert.Equal("38", coordinator.Snapshot().PendingGate);
        Assert.Equal(["asked", "answered-pilot"], await OutcomesAsync());
    }

    [Fact]
    public async Task OptionOn_NoAnswer_TakesTheAtcGateAtTaxiIn()
    {
        using var coordinator = Create();
        coordinator.Confirm("38");
        await coordinator.ConsiderAtcGateAsync(AtcText);

        _phase.SetupGet(p => p.CurrentPhase).Returns(FlightPhase.TaxiIn);
        _phase.Raise(p => p.PhaseChanged += null, _phase.Object, new FlightPhaseChangedEventArgs(FlightPhase.LandingRollout, FlightPhase.TaxiIn));

        Assert.Equal(AtcText, coordinator.Snapshot().PendingGate);
        Assert.Equal(["asked", "answered-atc"], await OutcomesAsync());
    }

    [Fact]
    public async Task OptionOff_TakesTheAtcGateAtOnce()
    {
        _ask = false;
        using var coordinator = Create();
        coordinator.Confirm("38");

        Assert.Equal("atc-preferred", await coordinator.ConsiderAtcGateAsync(AtcText));

        Assert.Equal(AtcText, coordinator.Snapshot().PendingGate);
        Assert.Null(_choice.Asking.Question);
        Assert.Equal(["atc-preferred"], await OutcomesAsync());
    }

    [Fact]
    public async Task AfterLanding_ThereIsNoTimeToAsk_TheAtcGateIsTaken()
    {
        _phase.SetupGet(p => p.CurrentPhase).Returns(FlightPhase.TaxiIn);
        using var coordinator = Create();
        coordinator.Confirm("38");

        Assert.Equal("atc-preferred", await coordinator.ConsiderAtcGateAsync(AtcText));
        Assert.Equal(AtcText, coordinator.Snapshot().PendingGate);
    }

    [Fact]
    public async Task APilotGateThatIsNotInDoubt_StillWins()
    {
        using var coordinator = Create();
        coordinator.Confirm("12");

        Assert.Equal("none", await coordinator.ConsiderAtcGateAsync(AtcText));

        Assert.Equal("12", coordinator.Snapshot().PendingGate);
        Assert.Empty(await OutcomesAsync());
    }
}
