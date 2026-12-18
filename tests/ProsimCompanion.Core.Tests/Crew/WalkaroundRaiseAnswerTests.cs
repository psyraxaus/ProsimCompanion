using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Crew;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.TechLog;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Core.Tests.TechLog;
using ProsimCompanion.Speech.Crew;
using ProsimCompanion.Speech.Persona;
using Xunit;

namespace ProsimCompanion.Core.Tests.Crew;

/// <summary>
/// Commit BI (rc.19): what the walkaround service does with the captain's answer to "shall I
/// raise it in the tech log?", and the airport of its de-icing question. The "no" path had no
/// test (rc.19 report, out of scope): the finding is noted, nothing is raised.
/// </summary>
public sealed class WalkaroundRaiseAnswerTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 14, 0, 45, 0, TimeSpan.Zero);

    private readonly string _dir = Directory.CreateTempSubdirectory("pc-walk-answer-").FullName;
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly GroundOpsSignals _signals = new();
    private readonly Mock<ITechLogService> _techLog = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly OfpStore _ofp = new();
    private readonly WalkaroundRaiseStore _raise;
    private readonly DeiceRequestStore _deice;
    private WalkaroundService? _service;

    public WalkaroundRaiseAnswerTests()
    {
        _raise = new WalkaroundRaiseStore(_signals);
        _deice = new DeiceRequestStore(_signals);
    }

    public void Dispose()
    {
        _service?.Dispose();
        _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private WalkaroundService Service(IDepartureAirportSource? departureAirport = null)
    {
        var persona = new Mock<IOptionsMonitor<PersonaOptions>>();
        persona.SetupGet(m => m.CurrentValue).Returns(new PersonaOptions());
        var styled = new StyledSpeechService(
            SpeechTestSupport.Persona(), persona.Object, SpeechTestSupport.BriefingMonitor(new BriefingOptions()),
            _eventLog, NullLogger<StyledSpeechService>.Instance);
        _service = new WalkaroundService(
            OptionsSupport.Monitor(new GroundCrewOptions()),
            new FakePhaseSource(),
            Mock.Of<IGroundFactsSource>(),
            new GsxDiagnosticsStore(),
            new BoardingEvidenceStore(),
            new DepartureCycleState(),
            _signals,
            new FoAvailabilityStore(),
            new WalkaroundFindingBank(NullLogger<WalkaroundFindingBank>.Instance, configDirectory: _dir),
            _raise,
            _techLog.Object,
            _arbiter,
            styled,
            _eventLog,
            NullLogger<WalkaroundService>.Instance,
            deice: _deice,
            ofp: _ofp,
            departureAirport: departureAirport);
        _service.Start();
        return _service;
    }

    private static WalkaroundSample Sample()
        => new(FlightPhase.Preflight, Live: true, Parked: true, EnginesOff: true, PrepComplete: true, RefuelStage: null, NowUtc: T0);

    private static WalkaroundFinding Tyre()
        => new("tyre", "tyre spoken", WalkaroundSeverity.Deferrable, "Nose wheel tyre worn", MelCategory.C, WalkaroundConditions.None, 1, false);

    private static WalkaroundFinding Ice()
        => new("ice", "ice spoken", WalkaroundSeverity.Cosmetic, null, MelCategory.C, WalkaroundConditions.None, 1, true);

    private List<(string Type, JsonElement Payload)> Events()
    {
        _eventLog.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return [.. File.ReadAllLines(_eventLog.Path)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Select(e => (e.GetProperty("type").GetString()!, e.GetProperty("payload")))];
    }

    [Fact]
    public async Task No_TheFindingIsNoted_AndNothingIsRaised()
    {
        var service = Service();
        await service.HandleFindingAsync(Tyre(), Sample());
        Assert.Equal("tyre", _raise.Snapshot().FindingId);                // the question is on the table

        Assert.True(_raise.Decline("voice", "the captain said no"));

        var events = Events();
        var noted = Assert.Single(events, e => e.Type == "walkaround.noted").Payload;
        Assert.Equal("tyre", noted.GetProperty("finding").GetString());
        Assert.Equal("Nose wheel tyre worn", noted.GetProperty("title").GetString());
        Assert.Equal("voice", noted.GetProperty("source").GetString());
        Assert.DoesNotContain(events, e => e.Type == "walkaround.techLogRaised");
        _techLog.Verify(t => t.RaiseDefect(It.IsAny<TechLogDefect>()), Times.Never);
        Assert.DoesNotContain(_arbiter.Requests, r => r.Tag == "walkaround.nogo");
    }

    [Fact]
    public async Task No_IsNotedOnce_ASecondAnswerHasNoFindingLeft()
    {
        var service = Service();
        await service.HandleFindingAsync(Tyre(), Sample());
        _raise.Decline("voice", "the captain said no");

        // The next question's answer must not note the first finding again.
        _raise.Ask("other", "Other title", MelCategory.C);
        _raise.Decline("voice", "no again");

        Assert.Single(Events(), e => e.Type == "walkaround.noted");
    }

    [Fact]
    public async Task TheDeiceQuestion_NamesTheAirportTheAircraftStandsAt()
    {
        // Rovaniemi after the leg from Helsinki: the plan's origin is the airport left.
        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EFHK", DestinationIcao = "EFRO" });
        var here = new Mock<IDepartureAirportSource>();
        here.SetupGet(d => d.CurrentIcao).Returns("EFRO");
        var service = Service(here.Object);

        await service.HandleFindingAsync(Ice(), Sample());

        Assert.Equal("EFRO", _deice.Snapshot().Icao);
    }

    [Fact]
    public async Task TheDeiceQuestion_WithoutThePositionRule_NamesThePlansOrigin()
    {
        _ofp.Set(new OfpData { RequestId = "A", OriginIcao = "EFHK", DestinationIcao = "EFRO" });
        var service = Service();

        await service.HandleFindingAsync(Ice(), Sample());

        Assert.Equal("EFHK", _deice.Snapshot().Icao);
    }
}
