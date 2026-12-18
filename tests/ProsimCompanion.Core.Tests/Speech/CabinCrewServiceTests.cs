using ProsimCompanion.Core.Day;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Flight;
using ProsimCompanion.Speech.Cabin;
using ProsimCompanion.Speech.Playback;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// The cabin-crew shell through its seams (C4): the beacon is the engine's committed ground
/// fact, the phase the phase source, the doors ProSim's — the tick is driven directly, no
/// timer. The first tests this module has had; they cover the paths the refactor touched.
/// </summary>
public sealed class CabinCrewServiceTests : IDisposable
{
    private readonly FakeDataRefs _dataRefs = new();
    private readonly FakeFlightSource _flightData = new()
    {
        Snapshot = new FlightDataSnapshot { IsValid = true, IsReady = true, OnGround = true },
    };
    private readonly FakePhaseSource _flight = new();
    private readonly FakeGroundFactsSource _groundFacts = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly SpeechStatusStore _store = new();
    private readonly GroundOpsSignals _signals = new();
    private readonly CabinOptions _options = new()
    {
        Enabled = true,
        CabinSecure = true,
        CabinSecureMinDelaySeconds = 0,
        CabinSecureSecondsPerPax = 0,
        CabinReady = false,
        RequireCabChannel = false,
        Chime = false,
        FoAcknowledge = false,
        AmbientEvents = false,
        CruiseQuery = false,
    };
    private readonly CabinCrewService _service;
    private readonly GsxDiagnosticsStore _gsx = new();
    private readonly OfpStore _ofp = new();
    private readonly DutyDaySignals _dutyDay = new();
    private int _secured;

    public CabinCrewServiceTests()
    {
        var options = new Mock<IOptionsMonitor<CabinOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(() => _options);
        var playback = new Mock<ISpeechPlayback>();
        playback.Setup(p => p.PlayChimeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>())).Returns(Task.CompletedTask);
        _signals.CabinSecured += () => _secured++;

        _service = new CabinCrewService(
            _dataRefs, _flightData, _flight, _groundFacts, _arbiter, playback.Object, options.Object,
            SpeechTestSupport.TempEventLog(), _store, _gsx, _ofp,
            NullLogger<CabinCrewService>.Instance, _signals, afterDuty: new AfterDutyQuiet(_dutyDay, _ofp));
        _service.Attach();
        _flight.SetPhase(FlightPhase.PushbackAndStart);
    }

    public void Dispose() => _service.Dispose();

    private void WaitForReport(string tag)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!_arbiter.Tags.Contains(tag) && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }
    }

    [Fact]
    public void CommittedBeaconOn_DoorsClosed_AtPushback_ReportsCabinSecure()
    {
        _groundFacts.Facts = GroundFacts.None with { BeaconOn = true };

        _service.Tick();
        WaitForReport("cabin.secure");

        Assert.Equal(CabinSecureState.Secure, _store.Snapshot().CabinSecure);
        Assert.Equal(1, _secured);
        Assert.Contains("cabin.secure", _arbiter.Tags);
    }

    // ---- ProSim's own cabin chime (2026-12-19): the purser's call goes through the one seam ----

    private CabinCrewService WithChime(ICabinChime chime, ISpeechPlayback playback)
    {
        _service.Dispose();                                           // the fixture's own service must not report too
        _options.Chime = true;
        var options = new Mock<IOptionsMonitor<CabinOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(() => _options);
        var service = new CabinCrewService(
            _dataRefs, _flightData, _flight, _groundFacts, _arbiter, playback, options.Object,
            SpeechTestSupport.TempEventLog(), _store, _gsx, _ofp,
            NullLogger<CabinCrewService>.Instance, _signals, afterDuty: new AfterDutyQuiet(_dutyDay, _ofp), cabinChime: chime);
        service.Attach();
        return service;
    }

    [Fact]
    public void ThePursersCall_RingsThroughTheChimeSeam_BeforeThePurserSpeaks()
    {
        var requestsAtRing = -1;
        var chime = new Mock<ICabinChime>();
        chime.Setup(c => c.RingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .Callback(() => requestsAtRing = _arbiter.Requests.Count)
            .Returns(Task.CompletedTask);
        var playback = new Mock<ISpeechPlayback>();
        using var service = WithChime(chime.Object, playback.Object);
        _groundFacts.Facts = GroundFacts.None with { BeaconOn = true };

        service.Tick();
        WaitForReport("cabin.secure");

        chime.Verify(c => c.RingAsync("cabin call", It.IsAny<CancellationToken>(), true), Times.Once); // it waits for ATC itself
        Assert.Equal(0, requestsAtRing);                              // the chime and its settle come before the voice
        playback.Verify(p => p.PlayChimeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()), Times.Never);
        Assert.Contains("cabin.secure", _arbiter.Tags);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThePursersCall_WithTheRealSeam_SynthWhenOff_CallsButtonWhenOn(bool useProsim)
    {
        _options.UseProsimChime = useProsim;
        var playback = new Mock<ISpeechPlayback>();
        playback.Setup(p => p.PlayChimeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>())).Returns(Task.CompletedTask);
        var options = new Mock<IOptionsMonitor<CabinOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(() => _options);
        using var chime = new CabinChime(options.Object, playback.Object, _dataRefs, SpeechTestSupport.TempEventLog(), NullLogger<CabinChime>.Instance)
        {
            Delay = (_, _) => Task.CompletedTask,
        };
        using var service = WithChime(chime, playback.Object);
        _groundFacts.Facts = GroundFacts.None with { BeaconOn = true };

        service.Tick();
        WaitForReport("cabin.secure");

        var presses = _dataRefs.Writes.Count(w => w.Name == ProsimDataRefNames.OhCallsFwd && Equals(w.Value, "press"));
        Assert.Equal(useProsim ? 1 : 0, presses);
        playback.Verify(p => p.PlayChimeAsync("cabin", It.IsAny<CancellationToken>(), "cabin call"), useProsim ? Times.Never() : Times.Once());
    }

    [Fact]
    public void CommittedBeaconOff_NoReport()
    {
        _groundFacts.Facts = GroundFacts.None with { BeaconOn = false };

        _service.Tick();
        _service.Tick();

        Assert.Equal(CabinSecureState.None, _store.Snapshot().CabinSecure);
        Assert.Empty(_arbiter.Requests);
        Assert.Equal(0, _secured);
    }

    [Fact]
    public void TheBeaconFactAloneDecides_NotTheSampleField()
    {
        // The flight-data sample carries a raw BeaconOn as well; the cabin reads the
        // committed fact. A sample saying "on" with the fact "off" is not a secure cabin.
        _flightData.Snapshot = _flightData.Snapshot with { BeaconOn = true };
        _groundFacts.Facts = GroundFacts.None with { BeaconOn = false };

        _service.Tick();

        Assert.Equal(CabinSecureState.None, _store.Snapshot().CabinSecure);
        Assert.Empty(_arbiter.Requests);
    }

    [Fact]
    public void NotLive_HoldsEvenWithTheBeaconOn()
    {
        // Issue #114: ProSim pushes plausible data with no MSFS session; the live gate holds.
        _flight.SetLive(false);
        _groundFacts.Facts = GroundFacts.None with { BeaconOn = true };

        _service.Tick();

        Assert.Equal(CabinSecureState.None, _store.Snapshot().CabinSecure);
        Assert.Empty(_arbiter.Requests);
    }

    [Fact]
    public void OpenDoor_HoldsTheReport()
    {
        _dataRefs.Values[ProsimCompanion.Core.Aircraft.ProsimDataRefNames.Door1L.Name] = true;
        _groundFacts.Facts = GroundFacts.None with { BeaconOn = true };

        _service.Tick();

        Assert.Equal(CabinSecureState.None, _store.Snapshot().CabinSecure);
        Assert.Empty(_arbiter.Requests);
    }

    [Fact]
    public void WithADelay_TheFirstTickArmsAndPublishesSecuring()
    {
        // Issue #134: the report waits a pax-scaled while; the pill reads "securing" meanwhile.
        _options.CabinSecureMinDelaySeconds = 60;
        _groundFacts.Facts = GroundFacts.None with { BeaconOn = true };

        _service.Tick();
        _service.Tick();

        Assert.Equal(CabinSecureState.Securing, _store.Snapshot().CabinSecure);
        Assert.Empty(_arbiter.Requests);
        Assert.NotNull(_service.Capture()); // the armed timer is snapshot state (#167)
    }

    [Fact]
    public void Turnaround_RearmsTheReport()
    {
        _groundFacts.Facts = GroundFacts.None with { BeaconOn = true };
        _service.Tick();
        WaitForReport("cabin.secure");
        Assert.Equal(CabinSecureState.Secure, _store.Snapshot().CabinSecure);

        // Same leg: no second report however often the tick runs.
        _service.Tick();
        Assert.Single(_arbiter.Requests);

        // Shutdown, then the next leg's Preflight: the core re-arms and the pill clears.
        _flight.SetPhase(FlightPhase.TaxiIn);
        _flight.SetPhase(FlightPhase.Shutdown);
        _groundFacts.Facts = GroundFacts.None;
        _flight.SetPhase(FlightPhase.Preflight);
        Assert.Equal(CabinSecureState.None, _store.Snapshot().CabinSecure);

        _flight.SetPhase(FlightPhase.PushbackAndStart);
        _groundFacts.Facts = GroundFacts.None with { BeaconOn = true };
        _service.Tick();
        WaitForReport("cabin.secure");
        Assert.Equal(2, _arbiter.Requests.Count);
        Assert.Equal(2, _secured);
    }

    // ---- "boarding complete, N on board, doors closed" (owner request 2026-11-07, plan V3) ----

    [Fact]
    public void BoardingCompleted_DoorsClosed_InDeparture_ReportsOnce()
    {
        _flight.SetPhase(FlightPhase.Departure);
        _signals.RaiseBoardingCompleted();

        _service.Tick();
        WaitForReport("cabin.boarding-complete");
        _service.Tick();

        Assert.Single(_arbiter.Tags, t => t == "cabin.boarding-complete");
        Assert.DoesNotContain("cabin.secure", _arbiter.Tags); // no beacon yet
    }

    [Fact]
    public void NoBoardingCompleted_OrSwitchedOff_NoBoardingReport()
    {
        _flight.SetPhase(FlightPhase.Departure);
        _service.Tick();
        Assert.DoesNotContain("cabin.boarding-complete", _arbiter.Tags);

        _options.BoardingCompleteReport = false;
        _signals.RaiseBoardingCompleted();
        _service.Tick();
        Assert.DoesNotContain("cabin.boarding-complete", _arbiter.Tags);
    }

    [Fact]
    public void BoardingCompleted_ClearsWithTheCycleReset()
    {
        _flight.SetPhase(FlightPhase.Departure);
        _signals.RaiseBoardingCompleted();
        _signals.RaiseFlightCycleReset(FlightCycleResetKind.NewPlan);

        _service.Tick();

        Assert.DoesNotContain("cabin.boarding-complete", _arbiter.Tags);
    }

    // ---- The boarding-delay call (2026-12-11: spoken before boarding and after the end of duty) ----

    private void GsxBoards(int boarded, int target = 112)
    {
        _gsx.Update(_gsx.Snapshot() with
        {
            Services = [new GsxServiceView(GsxServiceIds.Boarding, "Boarding", "performing", "Active", false, false, null)],
        });
        _gsx.UpdateBoardingCounters(new GsxBoardingCountersView(target, boarded, null, null, null));
    }

    private void AtTheGateWithAmbientCalls()
    {
        _options.AmbientEvents = true;
        _options.BoardingDelayProbability = 1.0;
        _options.CabinSecure = false;
        _flight.SetPhase(FlightPhase.Departure);
    }

    [Fact]
    public void BoardingDelay_WhileGsxBoards_NamesThePassengersStillToBoard()
    {
        AtTheGateWithAmbientCalls();
        _ofp.Set(new OfpData { RequestId = "196419102", OriginIcao = "EFHK", DestinationIcao = "LGTS", PaxCount = 112 });
        GsxBoards(boarded: 80);

        _service.Tick();
        WaitForReport("cabin.boarding");

        string? text;
        lock (_arbiter.Requests)
        {
            text = _arbiter.Requests.FirstOrDefault(r => r.Tag == "cabin.boarding")?.Text;
        }

        Assert.Equal("Flight deck, cabin crew. We have a short delay, 32 passengers still to board.", text);
    }

    [Fact]
    public void BoardingDelay_BeforeTheOfp_OrBeforeBoarding_IsNotCalled()
    {
        AtTheGateWithAmbientCalls();

        _service.Tick(); // 02:04:40Z: at the gate, no OFP, GSX not boarding
        GsxBoards(boarded: 80);
        _service.Tick(); // boarding, still no OFP
        Thread.Sleep(100);

        Assert.DoesNotContain("cabin.boarding", _arbiter.Tags);
    }

    [Fact]
    public void AfterTheEndOfDuty_TheCabinDoesNotCall_UntilAnotherPlan()
    {
        AtTheGateWithAmbientCalls();
        _ofp.Set(new OfpData { RequestId = "196419102", OriginIcao = "EFHK", DestinationIcao = "LGTS", PaxCount = 112 });
        GsxBoards(boarded: 80);
        _dutyDay.RaiseDayEnded(new DutyDayEnded("day-20261211", "web", DateTimeOffset.UtcNow)); // 06:22:46Z

        _service.Tick(); // 06:25:39Z
        Thread.Sleep(100);
        Assert.DoesNotContain("cabin.boarding", _arbiter.Tags);

        _ofp.Set(new OfpData { RequestId = "196500000", OriginIcao = "LGTS", DestinationIcao = "EFHK", PaxCount = 112 });
        _service.Tick();
        WaitForReport("cabin.boarding");
        Assert.Contains("cabin.boarding", _arbiter.Tags);
    }
}
