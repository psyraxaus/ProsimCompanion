using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Airports;
using ProsimCompanion.Core.Airports.Parking;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Speech;
using Xunit;

namespace ProsimCompanion.Core.Tests.Airports;

/// <summary>
/// No pushback suggestion for an airport the aircraft is not at (EFHK-EFRO 2026-12-13,
/// 06:40:39Z: after the duty day ended at EFRO Gate 8 the OFP and the FMS still described the
/// leg just flown, GSX's "Terminal [1-9] | Gate 8" matched EFHK's "Gate 8" by name, and the
/// app suggested EFHK's "Nose Right - Facing NW on Taxi AD" for runway 04R, about 700 km from
/// EFHK). The real service over a fake catalogue, phase source and runway source.
/// </summary>
public sealed class PushbackSuggestionServiceTests : IAsyncLifetime
{
    private static readonly GeoPoint EfhkGate8 = new(60.31790, 24.96560);
    private static readonly GeoPoint EfhkGate24 = new(60.31420, 24.96890);
    private static readonly GeoPoint EfroGate8 = new(66.5648, 25.8304);
    private static readonly GeoPoint Rwy04RThreshold = new(60.2990, 24.9420);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pc-pushsug-" + Guid.NewGuid().ToString("N"));
    private readonly OfpStore _ofp = new();
    private readonly FakePhaseSource _phase = new();
    private readonly GsxDiagnosticsStore _gsx = new();
    private readonly Mock<IAirportParkingCatalog> _catalogue = new();
    private readonly Mock<IRunwayGeometrySource> _runways = new();
    private PushbackChoiceStore _store = null!;
    private JsonlEventLog _eventLog = null!;
    private PushbackSuggestionService _service = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _eventLog = new JsonlEventLog(_dir, NullLogger<JsonlEventLog>.Instance);
        _store = new PushbackChoiceStore(_ofp, new GroundOpsSignals());

        _catalogue
            .Setup(c => c.GetAsync("EFHK", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AirportParkings(
                "EFHK", [Stand(8, EfhkGate8), Stand(24, EfhkGate24)], ParkingDataSources.GsxIni, [], DateTimeOffset.UtcNow));
        _runways.SetupGet(r => r.Name).Returns("test");
        _runways
            .Setup(r => r.FindAsync("EFHK", "04R", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunwayGeometry("EFHK", "04R", Rwy04RThreshold, null, null, "test"));

        _ofp.Set(new OfpData { OriginIcao = "EFHK", DestinationIcao = "EFRO", PlannedRunwayOut = "04R" });
        _phase.SetPhase(FlightPhase.Preflight);

        _service = new PushbackSuggestionService(
            _store, _ofp, _phase, _gsx, _catalogue.Object,
            new RunwayLocator([_runways.Object], NullLogger<RunwayLocator>.Instance),
            _eventLog, NullLogger<PushbackSuggestionService>.Instance);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _service.Dispose();
        _store.Dispose();
        await _eventLog.DisposeAsync();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder left behind is no test failure.
        }
    }

    [Fact]
    public async Task AtEfroWithTheEfhkPlan_GsxNamesGate8_NoSuggestion_AndOneSkippedEvent()
    {
        At(EfroGate8, "Terminal [1-9] | Gate 8");

        await _service.EvaluateAsync();
        await _service.EvaluateAsync(); // the 15 s tick again: nothing more is written

        var view = _store.Snapshot();
        Assert.Null(view.Suggestion);
        Assert.Null(view.Stand);
        Assert.Empty(view.Options);

        var events = await EventsAsync();
        Assert.DoesNotContain(events, e => e.Type == "pushback-suggestion");
        var skipped = Assert.Single(events, e => e.Type == "pushback-suggestion-skipped").Payload;
        Assert.Equal("EFHK", skipped.GetProperty("origin").GetString());
        Assert.Equal("Gate 8", skipped.GetProperty("stand").GetString());
        Assert.Equal(PushbackSuggestionService.SkippedNotAtOrigin, skipped.GetProperty("reason").GetString());
        Assert.InRange(skipped.GetProperty("distanceKm").GetDouble(), 650, 750);
    }

    [Fact]
    public async Task ASuggestionAlreadyStored_IsClearedWhenTheAircraftIsNotAtThatAirport()
    {
        At(EfhkGate8, "Terminal 2 | Gate 8");
        await _service.EvaluateAsync();
        Assert.NotNull(_store.Snapshot().Suggestion);

        At(EfroGate8, "Terminal [1-9] | Gate 8");
        await _service.EvaluateAsync();

        Assert.Null(_store.Snapshot().Suggestion);
        Assert.Null(_store.Snapshot().Stand);
    }

    [Fact]
    public async Task AtEfhkGate24_TheSuggestionIsWrittenAsBefore()
    {
        At(EfhkGate24, "Terminal 2 | Gate 24");

        await _service.EvaluateAsync();

        var view = _store.Snapshot();
        Assert.NotNull(view.Suggestion);
        Assert.Equal("Gate 24", view.Stand);
        Assert.Equal("04R", view.Runway);

        var events = await EventsAsync();
        Assert.DoesNotContain(events, e => e.Type == "pushback-suggestion-skipped");
        var written = Assert.Single(events, e => e.Type == "pushback-suggestion").Payload;
        Assert.Equal("EFHK", written.GetProperty("airport").GetString());
        Assert.Equal("Gate 24", written.GetProperty("stand").GetString());
        Assert.Equal(PushbackSuggestionService.StandFromGsxExact, written.GetProperty("standFrom").GetString());
    }

    [Fact]
    public async Task WithoutAPosition_TheNameMatchStands_AsBefore()
    {
        At(null, "Terminal [1-9] | Gate 8");

        await _service.EvaluateAsync();

        Assert.NotNull(_store.Snapshot().Suggestion);
        Assert.Equal("Gate 8", _store.Snapshot().Stand);
        var events = await EventsAsync();
        Assert.Single(events, e => e.Type == "pushback-suggestion");
        Assert.DoesNotContain(events, e => e.Type == "pushback-suggestion-skipped");
    }

    [Fact]
    public void TheDistanceToTheAirport_IsToItsNearestParkingWithAPosition()
    {
        var efhk = new AirportParkings(
            "EFHK",
            [AirportParking.Bare(new ParkingIdentity(ParkingName.Gate, 99, ""), ParkingDataSources.GsxIni), Stand(8, EfhkGate8), Stand(24, EfhkGate24)],
            ParkingDataSources.GsxIni, [], DateTimeOffset.UtcNow);

        Assert.Equal(0, PushbackSuggestionService.DistanceToAirportKm(efhk, EfhkGate24)!.Value, 3);
        Assert.InRange(PushbackSuggestionService.DistanceToAirportKm(efhk, EfroGate8)!.Value, 650, 750);
        Assert.True(PushbackSuggestionService.DistanceToAirportKm(efhk, Rwy04RThreshold) < PushbackSuggestionService.OriginRadiusKm);

        var noPositions = efhk with { Parkings = [AirportParking.Bare(new ParkingIdentity(ParkingName.Gate, 8, ""), ParkingDataSources.GsxIni)] };
        Assert.Null(PushbackSuggestionService.DistanceToAirportKm(noPositions, EfroGate8));
    }

    private void At(GeoPoint? position, string gsxGateContext)
    {
        _phase.Data = new FlightDataSnapshot { IsValid = true, OnGround = true, Position = position };
        _gsx.Update(GsxDiagnosticsSnapshot.Empty with { GateContextKey = gsxGateContext });
    }

    /// <summary>A gate with a left and a right push, facing north-east at the stand.</summary>
    private static AirportParking Stand(int number, GeoPoint position)
        => AirportParking.Bare(new ParkingIdentity(ParkingName.Gate, number, ""), ParkingDataSources.GsxIni) with
        {
            GsxGateName = $"Gate {number}",
            Pose = new GeoPose(position, 45),
            Pushback = new ParkingPushback(PushbackDirections.Both,
            [
                new PushbackSlot("Nose Right - Facing NW on Taxi AD", PushbackSlotKind.Left, GeoPose.FromRaw(position.LatitudeDeg - 0.0005, position.LongitudeDeg - 0.001, 333)),
                new PushbackSlot("Nose Left - Facing SE on Taxi AD", PushbackSlotKind.Right, GeoPose.FromRaw(position.LatitudeDeg - 0.0005, position.LongitudeDeg - 0.001, 153)),
            ]),
        };

    private async Task<List<(string Type, JsonElement Payload)>> EventsAsync()
    {
        await _eventLog.DisposeAsync();
        return [.. File.ReadAllLines(_eventLog.Path)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Where(e => e.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object)
            .Select(e => (e.GetProperty("type").GetString() ?? "", e.GetProperty("payload")))];
    }
}
