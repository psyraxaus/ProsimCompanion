using ProsimCompanion.Core.Radios;
using ProsimCompanion.Web.Components;
using Xunit;

namespace ProsimCompanion.Core.Tests.Web;

/// <summary>Radios tile (owner request 2026-10-25): the verdict never says WRONG without both
/// sides known, and the station chips mark active and assigned.</summary>
public sealed class FlightStatusRadiosPresentationTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 25, 16, 35, 0, TimeSpan.Zero);

    private static RadioSnapshot Live(int activeKhz, RadioAssignment? assigned, bool siOn = true)
        => RadioSnapshot.Empty with
        {
            Com1ActiveKhz = activeKhz,
            Com1StandbyKhz = 121_800,
            Com1Live = true,
            Assigned = assigned,
            SayIntentionsOn = siOn,
            Airports =
            [
                new AirportStations("EFHK",
                [
                    new AtcStation("GROUND", "Helsinki Ground", 118_125),
                    new AtcStation("TOWER", "", 119_700),
                    new AtcStation("DELIVERY", "", 118_125),
                ], Now),
            ],
        };

    private static readonly RadioAssignment Ground = new("GROUND", 118_125, RadioAssignmentSource.CorrectFrequency, Now);

    // ---- issue #241, LOWW→EGLL 2026-11-15: red WRONG FREQUENCY during a normal hand-off ----

    /// <summary>The issue's picture: COM1 119.800, ATC expects Vienna Radar 118.560 since 19:57Z.</summary>
    private static readonly DateTimeOffset HandOffAt = new(2026, 11, 15, 19, 57, 0, TimeSpan.Zero);

    private static readonly RadioAssignment ViennaRadar = new("Vienna Radar", 118_560, RadioAssignmentSource.Handoff, HandOffAt);

    private static readonly TimeSpan Grace = RadioSnapshot.NewFrequencyGrace(60);

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    [InlineData(59)]
    public void InTheGraceTimeAfterAHandOff_TheTileShowsNewFrequency_NotWrongFrequency(int secondsAfter)
    {
        var view = FlightStatusPresentation.Radios(Live(119_800, ViennaRadar), "LOWW", true, HandOffAt.AddSeconds(secondsAfter), Grace);

        Assert.Equal("handoff", view.StateClass);
        Assert.Equal("flightStatus.radios.newFrequency", view.StateTextId);
        Assert.True(view.CanTuneAssigned);                 // the Tune button is there from the first second
        Assert.Equal("118.560", view.AssignedFrequency);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(240)]                                      // the second picture, four minutes later
    public void AfterTheGraceTime_ACom1OnAnotherFrequency_IsWrongFrequency(int secondsAfter)
    {
        var view = FlightStatusPresentation.Radios(Live(119_800, ViennaRadar), "LOWW", true, HandOffAt.AddSeconds(secondsAfter), Grace);

        Assert.Equal("mismatch", view.StateClass);
        Assert.Equal("flightStatus.radios.mismatch", view.StateTextId);
    }

    [Fact]
    public void TunedInsideTheGraceTime_IsOnFrequencyAtOnce_AndLeavingItLaterIsWrongAtOnce()
    {
        var tuned = FlightStatusPresentation.Radios(Live(118_560, ViennaRadar), "LOWW", true, HandOffAt.AddSeconds(15), Grace);
        Assert.Equal("match", tuned.StateClass);

        // Ten minutes on: the pilot dials away. No grace time: nothing new was assigned.
        var left = FlightStatusPresentation.Radios(Live(121_500, ViennaRadar), "LOWW", true, HandOffAt.AddMinutes(10), Grace);
        Assert.Equal("mismatch", left.StateClass);
    }

    [Fact]
    public void TheFrequencyState_AndTheGraceFromTheFirstOfficersWait()
    {
        var radio = Live(119_800, ViennaRadar);
        Assert.Equal(RadioFrequencyState.NewFrequency, radio.FrequencyState(HandOffAt.AddSeconds(59), Grace));
        Assert.Equal(RadioFrequencyState.WrongFrequency, radio.FrequencyState(HandOffAt.AddSeconds(60), Grace));
        Assert.Equal(RadioFrequencyState.OnFrequency, Live(118_560, ViennaRadar).FrequencyState(HandOffAt, Grace));
        Assert.Equal(RadioFrequencyState.Unknown, Live(119_800, null).FrequencyState(HandOffAt, Grace));
        Assert.Equal(RadioFrequencyState.Unknown, (radio with { Com1Live = false }).FrequencyState(HandOffAt, Grace));

        Assert.Equal(TimeSpan.FromSeconds(60), RadioSnapshot.NewFrequencyGrace(60));
        Assert.Equal(TimeSpan.FromSeconds(120), RadioSnapshot.NewFrequencyGrace(120));
        Assert.Equal(TimeSpan.FromSeconds(10), RadioSnapshot.NewFrequencyGrace(0));   // the report's own floor
    }

    [Fact]
    public void WithNoTimeGiven_TheTileHasNoGraceTime_AsBefore()
        => Assert.Equal("mismatch", FlightStatusPresentation.Radios(Live(119_800, ViennaRadar), "LOWW", true).StateClass);

    [Fact]
    public void TheBoardPill_HasTheThreeStates()
    {
        Assert.Equal(("new", "monitor.radios.newFreq"), FlightMonitorPresentation.RadiosState(Live(119_800, ViennaRadar), HandOffAt.AddSeconds(5), Grace));
        Assert.Equal(("warn", "monitor.radios.wrongFreq"), FlightMonitorPresentation.RadiosState(Live(119_800, ViennaRadar), HandOffAt.AddSeconds(90), Grace));
        Assert.Equal(("ok", "monitor.radios.onFreq"), FlightMonitorPresentation.RadiosState(Live(118_560, ViennaRadar), HandOffAt.AddSeconds(5), Grace));
        Assert.Null(FlightMonitorPresentation.RadiosState(Live(119_800, null), HandOffAt, Grace));
    }

    [Fact]
    public void AStationInSmallLetters_IsWrittenAsAName()
    {
        var view = FlightStatusPresentation.Radios(Live(118_125, Ground with { Station = "ground" }), "EFHK");

        Assert.Equal("Ground", view.AssignedStation);
    }

    [Fact]
    public void OnFrequency_IsMatch_WithTheTuneButtonHidden()
    {
        var view = FlightStatusPresentation.Radios(Live(118_125, Ground), "EFHK");

        Assert.Equal("match", view.StateClass);
        Assert.Equal("flightStatus.radios.match", view.StateTextId);
        Assert.Equal("118.125", view.Active);
        Assert.Equal("121.800", view.Standby);
        Assert.Equal("Ground", view.AssignedStation);
        Assert.Equal("118.125", view.AssignedFrequency);
        Assert.False(view.CanTuneAssigned);
    }

    [Fact]
    public void WrongFrequency_IsMismatch_WithTheTuneButton()
    {
        var view = FlightStatusPresentation.Radios(Live(121_800, Ground), "EFHK");

        Assert.Equal("mismatch", view.StateClass);
        Assert.True(view.CanTuneAssigned);
        Assert.Equal(118_125, view.AssignedKhz);
    }

    [Fact]
    public void NoAssignment_IsUnknown_NeverWrong()
    {
        var view = FlightStatusPresentation.Radios(Live(121_800, null), "EFHK");

        Assert.Equal("unknown", view.StateClass);
        Assert.Equal("flightStatus.radios.unknown", view.StateTextId);
        Assert.Equal("flightStatus.radios.noAssignment", view.HintTextId);
        Assert.False(view.CanTuneAssigned);
    }

    [Fact]
    public void SayIntentionsOff_SaysSo_WithTheSettingsHint()
    {
        var view = FlightStatusPresentation.Radios(Live(121_800, null, siOn: false), "EFHK");

        Assert.Equal("off", view.StateClass);
        Assert.Equal("flightStatus.radios.offHint", view.HintTextId);
    }

    [Fact]
    public void ProsimGone_WithAnAssignment_IsUnknownAndShowsDashes()
    {
        var view = FlightStatusPresentation.Radios(Live(121_800, Ground) with { Com1Live = false }, "EFHK");

        Assert.Equal("unknown", view.StateClass);
        Assert.Equal("flightStatus.radios.noProsim", view.StateTextId);
        Assert.Equal("---.---", view.Active);
        Assert.False(view.CanTuneAssigned);
    }

    /// <summary>2026-11-16: the tile said PROSIM OFFLINE with ProSim connected, because COM1 read 0.</summary>
    [Fact]
    public void ProsimConnected_ButCom1NotRead_SaysCom1NotRead_NotProsimOffline()
    {
        var notLive = FlightStatusPresentation.Radios(Live(0, Ground) with { Com1Live = false }, "EFHK", prosimConnected: true);
        var zero = FlightStatusPresentation.Radios(Live(0, Ground), "EFHK", prosimConnected: true);

        Assert.Equal("unknown", notLive.StateClass);
        Assert.Equal("flightStatus.radios.com1NotRead", notLive.StateTextId);
        Assert.Equal("flightStatus.radios.com1NotRead", zero.StateTextId);
        Assert.False(zero.CanTuneAssigned);

        // Not connected keeps the old word; a read COM1 keeps its verdict.
        Assert.Equal("flightStatus.radios.noProsim", FlightStatusPresentation.Radios(Live(0, Ground), "EFHK", prosimConnected: false).StateTextId);
        Assert.Equal("flightStatus.radios.mismatch", FlightStatusPresentation.Radios(Live(121_800, Ground), "EFHK", prosimConnected: true).StateTextId);
    }

    [Fact]
    public void Stations_DedupeByFrequency_MarkActiveAndAssigned_UseCallsignOrTypeWord()
    {
        var view = FlightStatusPresentation.Radios(Live(119_700, Ground), "EFHK");

        Assert.Equal("EFHK", view.StationsIcao);
        Assert.Equal(2, view.Stations.Count);
        var ground = view.Stations[0];
        Assert.Equal("Helsinki Ground", ground.Label);
        Assert.True(ground.IsAssigned);
        Assert.False(ground.IsActive);
        var tower = view.Stations[1];
        Assert.Equal("Tower", tower.Label);
        Assert.Equal("119.700", tower.Frequency);
        Assert.True(tower.IsActive);
        Assert.False(tower.IsAssigned);
    }

    [Fact]
    public void Stations_ForAnotherAirport_AreEmpty()
    {
        var view = FlightStatusPresentation.Radios(Live(119_700, Ground), "EGLL");

        Assert.Empty(view.Stations);
        Assert.Equal("", view.StationsIcao);
    }
}
