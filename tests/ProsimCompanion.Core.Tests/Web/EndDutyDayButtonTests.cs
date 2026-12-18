using ProsimCompanion.Core.Flight;
using ProsimCompanion.Web.Components;
using Xunit;

namespace ProsimCompanion.Core.Tests.Web;

/// <summary>Issue #242, LOWW→EGLL 2026-11-15: Flight Status offered END DUTY DAY in the climb
/// (17,579 ft) and in the cruise (FL380). The button is for the gate and for after on-blocks.</summary>
public sealed class EndDutyDayButtonTests
{
    [Theory]
    [InlineData(FlightPhase.ColdAndDark)]
    [InlineData(FlightPhase.Preflight)]     // at the gate, also before the first flight of the day
    [InlineData(FlightPhase.Departure)]     // boarding
    [InlineData(FlightPhase.Shutdown)]      // on blocks after the arrival
    [InlineData(FlightPhase.Unknown)]       // no usable data
    public void WithADayOpen_TheButtonShows_AtTheGateAndFromOnBlocks(FlightPhase phase)
        => Assert.True(FlightStatusPresentation.ShowEndDutyDay(dayActive: true, flightLive: true, phase));

    [Theory]
    [InlineData(FlightPhase.PushbackAndStart)]
    [InlineData(FlightPhase.TaxiOut)]
    [InlineData(FlightPhase.TakeoffRoll)]
    [InlineData(FlightPhase.InitialClimb)]
    [InlineData(FlightPhase.Climb)]         // the issue's first picture
    [InlineData(FlightPhase.Cruise)]        // the issue's second picture
    [InlineData(FlightPhase.Descent)]
    [InlineData(FlightPhase.Approach)]
    [InlineData(FlightPhase.LandingRollout)]
    [InlineData(FlightPhase.TaxiIn)]        // not on blocks yet
    public void WithADayOpen_TheButtonIsHidden_FromThePushbackToTheTaxiIn(FlightPhase phase)
        => Assert.False(FlightStatusPresentation.ShowEndDutyDay(dayActive: true, flightLive: true, phase));

    [Fact]
    public void EveryPhaseIsInOneOfTheTwoLists_AndAirborneIsNeverShown()
    {
        FlightPhase[] shown = [FlightPhase.ColdAndDark, FlightPhase.Preflight, FlightPhase.Departure, FlightPhase.Shutdown, FlightPhase.Unknown];
        foreach (var phase in Enum.GetValues<FlightPhase>())
        {
            var show = FlightStatusPresentation.ShowEndDutyDay(true, true, phase);
            Assert.Equal(shown.Contains(phase), show);
            if (phase.IsAirborne())
            {
                Assert.False(show);
            }
        }
    }

    [Fact]
    public void WithNoDayOpen_ThereIsNoButton_InAnyPhase()
    {
        foreach (var phase in Enum.GetValues<FlightPhase>())
        {
            Assert.False(FlightStatusPresentation.ShowEndDutyDay(dayActive: false, flightLive: true, phase));
            Assert.False(FlightStatusPresentation.ShowEndDutyDay(dayActive: false, flightLive: false, phase));
        }
    }

    [Fact]
    public void WithNoLiveFlight_ThePhaseSaysNothing_AndTheButtonShows()
    {
        // The sim or ProSim is off and the last phase read is still "Cruise": the pilot must
        // still be able to end the day from this page.
        Assert.True(FlightStatusPresentation.ShowEndDutyDay(dayActive: true, flightLive: false, FlightPhase.Cruise));
        Assert.True(FlightStatusPresentation.ShowEndDutyDay(dayActive: true, flightLive: false, FlightPhase.TaxiOut));
    }
}
