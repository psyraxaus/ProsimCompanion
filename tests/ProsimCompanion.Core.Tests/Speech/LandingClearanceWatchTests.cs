using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.SayIntentions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// "The crew is busy with the landing" (rc.21, DC; flight of 2026-12-19: the destination ATIS
/// notice on short final): the words of the landing clearance, how long it holds, and the
/// two reasons a notice stays silent. The two notices are tested with their services
/// (<c>DestinationWeatherWatchTests</c>, <c>AtisBroadcastTests</c>).
/// </summary>
public sealed class LandingClearanceWatchTests
{
    [Theory]
    [InlineData("Testair 421, runway 22 left, cleared to land, wind 130 degrees 8 knots", true)]
    [InlineData("Testair 421 wind calm runway 04R cleared to land", true)]
    [InlineData("Testair 421, cleared touch-and-go runway 15", true)]
    [InlineData("Testair 421, runway 22 left, cleared for the option", true)]
    [InlineData("Testair 421, continue approach, expect late landing clearance", false)]
    [InlineData("Testair 421, you are not cleared to land, continue approach", false)]
    [InlineData("Testair 421, landing clearance cancelled, go around", false)]
    [InlineData("Testair 421, cleared ILS approach runway 22 left", false)]
    [InlineData("Testair 421, runway 22 right, cleared for takeoff", false)]
    [InlineData("Testair 421, descend to altitude 3000 feet", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TheLine_IsTheLandingClearance_OnlyWhenAtcGivesIt(string? text, bool expected)
        => Assert.Equal(expected, LandingClearanceLine.IsClearedToLand(text));

    private sealed class Rig : IAsyncDisposable
    {
        public FakePhaseSource Phases { get; } = new();
        public FakeFlightSource Flight { get; } = new() { Snapshot = new FlightDataSnapshot { IsValid = true, OnGround = false, RadioAltitudeFt = 2400 } };
        public GroundOpsSignals Signals { get; } = new();
        public JsonlEventLog EventLog { get; } = SpeechTestSupport.TempEventLog();
        public LandingClearanceWatch Watch { get; }

        public Rig()
        {
            Phases.SetPhase(FlightPhase.Approach);
            Watch = new LandingClearanceWatch(EventLog, NullLogger<LandingClearanceWatch>.Instance, Phases, Flight, Signals);
            Watch.Start();
        }

        public void Height(double radioFt, bool onGround = false)
            => Flight.Snapshot = new FlightDataSnapshot { IsValid = true, OnGround = onGround, RadioAltitudeFt = radioFt };

        public async Task<string[]> EventsAsync()
        {
            var path = EventLog.Path;
            await EventLog.DisposeAsync();
            return [.. File.ReadAllLines(path).Where(l => l.Contains("\"type\":\"atc.landing-clearance\"", StringComparison.Ordinal))];
        }

        public async ValueTask DisposeAsync()
        {
            Watch.Dispose();
            await EventLog.DisposeAsync();
        }
    }

    private const string ClearedToLand = "Testair 421, runway 22 left, cleared to land";

    [Fact]
    public async Task HighOnTheApproach_WithNoClearance_TheCrewHasTime()
    {
        await using var rig = new Rig();

        Assert.False(rig.Watch.Cleared);
        Assert.Null(rig.Watch.QuietReason());
    }

    [Fact]
    public async Task AfterTheLandingClearance_ItIsQuiet_AtAnyHeight_AndTheEventIsWrittenOnce()
    {
        await using var rig = new Rig();

        Assert.True(rig.Watch.Observe(ClearedToLand));
        Assert.False(rig.Watch.Observe(ClearedToLand));         // said again: no second event
        Assert.Equal(LandingClearanceWatch.ReasonClearance, rig.Watch.QuietReason());

        rig.Phases.SetPhase(FlightPhase.LandingRollout);
        rig.Height(0, onGround: true);
        Assert.Equal(LandingClearanceWatch.ReasonClearance, rig.Watch.QuietReason());

        var line = Assert.Single(await rig.EventsAsync());
        Assert.Contains("\"cleared\":true", line, StringComparison.Ordinal);
        Assert.Contains("\"reason\":\"atc\"", line, StringComparison.Ordinal);
        Assert.Contains("\"phase\":\"Approach\"", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(999, FlightPhase.Approach, true)]
    [InlineData(999, FlightPhase.Descent, true)]
    [InlineData(1000, FlightPhase.Approach, false)]
    [InlineData(400, FlightPhase.InitialClimb, false)]   // after the take-off the watch has no say
    [InlineData(400, FlightPhase.Cruise, false)]
    public async Task Below1000FtRadioHeight_OnTheApproach_ItIsQuiet(double radioFt, FlightPhase phase, bool quiet)
    {
        await using var rig = new Rig();
        rig.Phases.SetPhase(phase);
        rig.Height(radioFt);

        Assert.Equal(quiet ? LandingClearanceWatch.ReasonHeight : null, rig.Watch.QuietReason());
    }

    [Fact]
    public async Task OnTheGround_OrWithNoValidData_TheHeightSaysNothing()
    {
        await using var rig = new Rig();
        rig.Height(0, onGround: true);
        Assert.Null(rig.Watch.QuietReason());

        rig.Flight.Snapshot = new FlightDataSnapshot { IsValid = false, OnGround = false, RadioAltitudeFt = 0 };
        Assert.Null(rig.Watch.QuietReason());
    }

    [Fact]
    public async Task TheClearanceIsGone_AfterAGoAroundCall_AClimb_TheTaxiIn_OrANewFlight()
    {
        await using var rig = new Rig();

        rig.Watch.Observe(ClearedToLand);
        Assert.True(rig.Watch.Observe("Testair 421, go around, I say again go around"));
        Assert.False(rig.Watch.Cleared);

        rig.Watch.Observe(ClearedToLand);
        rig.Phases.SetPhase(FlightPhase.Climb);                  // the crew went around
        Assert.False(rig.Watch.Cleared);
        rig.Phases.SetPhase(FlightPhase.Approach);
        Assert.False(rig.Watch.Cleared);                         // it does not come back

        rig.Watch.Observe(ClearedToLand);
        rig.Phases.SetPhase(FlightPhase.TaxiIn);
        Assert.False(rig.Watch.Cleared);

        rig.Phases.SetPhase(FlightPhase.Approach);
        rig.Watch.Observe(ClearedToLand);
        rig.Signals.RaiseFlightCycleReset();
        Assert.False(rig.Watch.Cleared);
    }

    [Fact]
    public async Task ALandingClearance_InAPhaseWithNoLanding_IsNotHeld()
    {
        await using var rig = new Rig();
        rig.Phases.SetPhase(FlightPhase.TaxiOut);

        Assert.False(rig.Watch.Observe(ClearedToLand));
        rig.Phases.SetPhase(FlightPhase.Approach);
        Assert.False(rig.Watch.Cleared);
    }
}
