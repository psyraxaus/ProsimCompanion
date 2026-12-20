using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.Speech;
using ProsimCompanion.Core.Weather;
using ProsimCompanion.Speech.SayIntentions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Weather;

/// <summary>ATIS changes heard on the frequency (EFHK–LGTS, TST1297, 2026-12-11 on rc.15:
/// Kilo broadcast 02:25:09Z, on the board 02:29:19Z; Lima 02:55:29Z → 02:59:20Z).</summary>
public sealed class AtisBroadcastTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 11, 2, 25, 9, TimeSpan.Zero);
    private const string Kilo = "All aircraft be advised, information Kilo is now current. QNH 991.";
    private const string Lima = "Attention all aircraft, information Lima is now current. QNH 991.";

    [Theory]
    [InlineData(Kilo, "K", 991)]
    [InlineData(Lima, "L", 991)]
    [InlineData("All aircraft, information Uniform is now current.", "U", null)]
    [InlineData("All aircraft be advised, information Sierra is now current. QNH 1028", "S", 1028)]
    [InlineData("Information J is current, QNH 1013.", "J", 1013)]
    public void TheBroadcast_GivesTheLetterAndTheQnh(string text, string letter, int? qnh)
    {
        Assert.True(AtisBroadcastParser.TryParse(text, out var parsedLetter, out var parsedQnh));
        Assert.Equal(letter, parsedLetter);
        Assert.Equal(qnh, parsedQnh);
    }

    [Theory]
    [InlineData("Testair-one-two-niner-seven, have you got information Victor?")]
    [InlineData("Testair-one-two-niner-seven, QNH 991, taxi to holding point runway 04R.")]
    [InlineData("When you're a little closer, grab the ATIS at MAKEDONIA for your arrival runway.")]
    [InlineData("All aircraft, information Banana is now current.")]
    [InlineData("")]
    [InlineData(null)]
    public void OtherLines_AreNoBroadcast(string? text)
        => Assert.False(AtisBroadcastParser.TryParse(text, out _, out _));

    [Fact]
    public void AQnhThatIsNoPressure_IsLeftOut()
    {
        Assert.True(AtisBroadcastParser.TryParse("All aircraft, information Kilo is now current. QNH 99.", out _, out var none));
        Assert.Null(none);
        Assert.True(AtisBroadcastParser.TryParse("All aircraft, information Kilo is now current. QNH 2992.", out _, out var inches));
        Assert.Null(inches);
    }

    // ---- the store ----

    private static WxFacts Facts(string? atis, double qnh = 991)
        => MetarParser.ToFacts("EFHK 110220Z 10013KT 2700 -SN DRSN OVC011 M01/M02 Q0991") with { AtisLetter = atis, QnhHpa = qnh };

    [Fact]
    public void TheBroadcastLetter_Wins_UntilTheCacheCarriesIt()
    {
        var store = new AtisBroadcastStore();
        var note = store.Note("EFHK", "K", 992, heldLetter: "J", T0);

        Assert.Equal(new AtisBroadcastNote("EFHK", "J", "K", 992, T0), note);
        // The cache still says Juliet: Kilo and its QNH are laid over it.
        var over = store.Apply("efhk", Facts("J"));
        Assert.Equal("K", over.AtisLetter);
        Assert.Equal(992, over.QnhHpa);
        // Another station is not touched.
        Assert.Equal("V", store.Apply("LGTS", Facts("V")).AtisLetter);
        // The cache caught up: it is the source again, and the note is gone for good.
        Assert.Equal(991, store.Apply("EFHK", Facts("K")).QnhHpa);
        Assert.Null(store.For("EFHK"));
        Assert.Equal("J", store.Apply("EFHK", Facts("J")).AtisLetter);
    }

    [Fact]
    public void ACacheThatHasMovedOnPastTheBroadcast_IsNewer()
    {
        var store = new AtisBroadcastStore();
        store.Note("EFHK", "K", 991, "J", T0);

        Assert.Equal("L", store.Apply("EFHK", Facts("L")).AtisLetter);
        Assert.Null(store.For("EFHK"));
    }

    [Fact]
    public void TheSameLetter_IsNoChange()
    {
        var store = new AtisBroadcastStore();
        Assert.Null(store.Note("EFHK", "K", 991, heldLetter: "K", T0));     // the cache has it already
        Assert.NotNull(store.Note("EFHK", "L", 991, heldLetter: "K", T0));
        Assert.Null(store.Note("EFHK", "L", 991, heldLetter: "L", T0.AddMinutes(1))); // the broadcast, repeated
        Assert.Null(store.Note("", "M", 991, null, T0));
    }

    [Fact]
    public void ASecondChange_BeforeTheCacheCaughtUp_StillWins()
    {
        var store = new AtisBroadcastStore();
        store.Note("EFHK", "K", 991, "J", T0);
        var second = store.Note("EFHK", "L", 990, heldLetter: "K", T0.AddMinutes(30));

        Assert.Equal("K", second!.From);
        Assert.Equal("L", store.Apply("EFHK", Facts("J")).AtisLetter);   // the cache two letters behind
        Assert.Equal("L", store.Apply("EFHK", Facts("K")).AtisLetter);   // one behind
        Assert.Equal("L", store.Apply("EFHK", Facts(null)).AtisLetter);  // no letter at all
        Assert.Equal(990, store.Apply("EFHK", Facts("K")).QnhHpa);
    }

    [Fact]
    public void WithNoLetterHeld_TheBroadcastFillsTheGap()
    {
        var store = new AtisBroadcastStore();
        var note = store.Note("EFHK", "K", null, heldLetter: null, T0);

        Assert.Null(note!.From);
        var over = store.Apply("EFHK", Facts(null));
        Assert.Equal("K", over.AtisLetter);
        Assert.Equal(991, over.QnhHpa); // the broadcast gave no QNH: the observation's stands
        store.Clear();
        Assert.Null(store.Apply("EFHK", Facts(null)).AtisLetter);
    }

    [Fact]
    public async Task TheWeatherChain_ReturnsTheBroadcastLetter_OverTheCachedOne()
    {
        // The METAR tier has no letter; the SayIntentions cache backfills Juliet; Kilo was broadcast.
        var cache = new WeatherStore();
        cache.Update(s => s with { Departure = new AirportWeather("EFHK", "Helsinki information Juliett", "", "", "04R", null, null) });
        var broadcasts = new AtisBroadcastStore();
        var tier = new Mock<IWxProvider>();
        tier.Setup(p => p.ProbeAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(WxProbe.Found(Facts(null)));
        var chain = new CompositeWxProvider([tier.Object], cache, NullLogger<CompositeWxProvider>.Instance, broadcasts);

        Assert.Equal("J", (await chain.ProbeAsync("EFHK")).Facts.AtisLetter);
        broadcasts.Note("EFHK", "K", 991, "J", T0);
        var probe = await chain.ProbeAsync("EFHK");
        Assert.Equal("K", probe.Facts.AtisLetter);
        Assert.Equal("04R", probe.Facts.ActiveRunway);

        cache.Update(s => s with { Departure = s.Departure! with { Atis = "Helsinki information Kilo" } });
        Assert.Equal("K", (await chain.ProbeAsync("EFHK")).Facts.AtisLetter);
        Assert.Null(broadcasts.For("EFHK"));
    }

    // ---- what the FO says ----

    [Fact]
    public void TheCall_NamesTheLetterAndTheQnh_AndTheAltimeterWhenItDiffers()
    {
        Assert.Equal("Information Kilo is now current, QNH niner niner one.", AtisBroadcastCall.Compose("K", 991, 991));
        Assert.Equal("Information Kilo is now current, QNH niner niner one.", AtisBroadcastCall.Compose("K", 991, null));
        Assert.Equal(
            "Information Kilo is now current, QNH niner niner one. Our altimeter shows one zero one three.",
            AtisBroadcastCall.Compose("K", 991, 1013));
        Assert.Equal("Information Uniform is now current.", AtisBroadcastCall.Compose("U", null, 1013));
    }

    // ---- the service ----

    private sealed class Harness
    {
        public AtisBroadcastStore Broadcasts { get; } = new();
        public HeroWeatherStore Cards { get; } = new();
        public WeatherStore Cache { get; } = new();
        public SopOptions Sop { get; } = new();
        public FakeArbiter Arbiter { get; } = new();
        public FakeFlightSource Flight { get; } = new() { Snapshot = new FlightDataSnapshot { IsValid = true, OnGround = true } };
        public AtisBroadcastService Service { get; }

        public Harness()
        {
            Cards.Update(_ => new HeroWeatherSnapshot(
                WeatherCard.From(WeatherCardRole.Local, "EFHK", "Helsinki Vantaa", WxProbe.Found(Facts("J"))),
                WeatherCard.From(WeatherCardRole.Destination, "LGTS", "Makedonia", WxProbe.Found(Facts("U", 1013))),
                T0.AddMinutes(-6), false));
            Cache.Update(s => s with { FetchedAtUtc = T0.AddMinutes(-6) });
            Service = new AtisBroadcastService(
                Broadcasts, Cards, Cache, SpeechTestSupport.SopMonitor(Sop), SpeechTestSupport.SpeechMonitor(new SpeechOptions()),
                SpeechTestSupport.TempEventLog(), NullLogger<AtisBroadcastService>.Instance,
                flightData: Flight, arbiter: Arbiter);
        }
    }

    [Fact]
    public void OnTheGround_TheBroadcastIsTheLocalStations_AndTheCacheIsMarkedStale()
    {
        var h = new Harness();

        var note = h.Service.Observe(Kilo, T0);

        Assert.Equal(new AtisBroadcastNote("EFHK", "J", "K", 991, T0), note);
        Assert.Null(h.Cache.Snapshot().FetchedAtUtc); // the next refresh fetches past the TTL
        Assert.Equal("K", h.Broadcasts.Apply("EFHK", Facts("J")).AtisLetter);
        Assert.Empty(h.Arbiter.Requests);             // the FO's call is off by default
        // The same broadcast again, and a line that is none: nothing.
        Assert.Null(h.Service.Observe(Kilo, T0.AddSeconds(30)));
        Assert.Null(h.Service.Observe("Testair-one-two-niner-seven, taxi to holding point runway 04R via Y.", T0));
    }

    [Fact]
    public void Airborne_TheBroadcastIsTheDestinations()
    {
        var h = new Harness();
        h.Flight.Snapshot = new FlightDataSnapshot { IsValid = true, OnGround = false };

        var note = h.Service.Observe("All aircraft be advised, information Victor is now current. QNH 1013.", T0);

        Assert.Equal("LGTS", note!.Icao);
        Assert.Equal("U", note.From);
        Assert.Null(h.Broadcasts.For("EFHK"));
    }

    [Fact]
    public void WithTheOptionOn_TheFoSaysItOncePerChange()
    {
        var h = new Harness();
        h.Sop.Monitoring.DestinationWeather.AnnounceAtisBroadcast = true;

        h.Service.Observe(Kilo, T0);
        h.Service.Observe(Kilo, T0.AddSeconds(20));

        var spoken = Assert.Single(h.Arbiter.Requests);
        Assert.Equal("Information Kilo is now current, QNH niner niner one.", spoken.Text);
        Assert.Equal("atis.changed", spoken.Tag);
    }

    // rc.21, DC: not after the landing clearance or below 1,000 ft; the board still has the letter.
    [Theory]
    [InlineData(true, 2400, false, "landing-clearance")]
    [InlineData(false, 700, false, "below-1000ft")]
    [InlineData(false, 2400, true, null)]
    public async Task WithTheOptionOn_TheFoSaysNothing_WhenTheCrewIsBusyWithTheLanding(bool cleared, double radioFt, bool spoken, string? reason)
    {
        var phases = new FakePhaseSource();
        phases.SetPhase(FlightPhase.Approach);
        var flight = new FakeFlightSource { Snapshot = new FlightDataSnapshot { IsValid = true, OnGround = false, RadioAltitudeFt = radioFt } };
        var eventLog = SpeechTestSupport.TempEventLog();
        var landing = new LandingClearanceWatch(eventLog, NullLogger<LandingClearanceWatch>.Instance, phases, flight);
        var h = new Harness();
        h.Sop.Monitoring.DestinationWeather.AnnounceAtisBroadcast = true;
        var service = new AtisBroadcastService(
            h.Broadcasts, h.Cards, h.Cache, SpeechTestSupport.SopMonitor(h.Sop), SpeechTestSupport.SpeechMonitor(new SpeechOptions()),
            eventLog, NullLogger<AtisBroadcastService>.Instance, flightData: flight, arbiter: h.Arbiter, landing: landing);
        if (cleared)
        {
            landing.Observe("Testair 421, runway 34, cleared to land");
        }

        var note = service.Observe(Kilo, T0);

        Assert.Equal("LGTS", note!.Icao);                              // the letter is taken in each case
        Assert.Equal("K", h.Broadcasts.For("LGTS")!.To);
        Assert.Equal(spoken ? 1 : 0, h.Arbiter.Requests.Count);
        var path = eventLog.Path;
        await eventLog.DisposeAsync();
        var dropped = File.ReadAllLines(path).Where(l => l.Contains("\"type\":\"atis.notice-dropped\"", StringComparison.Ordinal)).ToArray();
        if (reason is null)
        {
            Assert.Empty(dropped);
        }
        else
        {
            var line = Assert.Single(dropped);
            Assert.Contains($"\"reason\":\"{reason}\"", line, StringComparison.Ordinal);
            Assert.Contains("\"notice\":\"atc-broadcast\"", line, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheNewOption_IsOffByDefault()
        => Assert.False(new SopOptions().Monitoring.DestinationWeather.AnnounceAtisBroadcast);
}
