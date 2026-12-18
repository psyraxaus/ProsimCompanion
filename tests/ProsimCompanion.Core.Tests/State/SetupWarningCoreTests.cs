using ProsimCompanion.Core.State;
using Xunit;

namespace ProsimCompanion.Core.Tests.State;

/// <summary>
/// The set-up warnings (2026-12-19). Flight 1, 2026-12-15: a ProSim reinstall cleared the
/// SimBrief pilot ID, the log said so once a minute at INFO and the ground services ran from
/// the MCDU plan. Flight 2, 2026-12-18: <c>day.enabled</c> was false in settings.json, no
/// duty day opened and the whole leg stayed out of the logbook.
/// </summary>
public sealed class SetupWarningCoreTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 2, 29, 16, TimeSpan.Zero);

    private static SetupWarningInputs Inputs(
        bool enabled = true, bool connected = true, string? pilotId = "123456", bool fmsPlan = false,
        bool ofp = false, bool boarding = false, bool dayOpen = false, bool quiet = false)
        => new(enabled, connected, pilotId, fmsPlan, ofp, boarding, dayOpen, quiet);

    private static SetupWarningResult After(SetupWarningCore core, SetupWarningInputs inputs, int seconds = 25)
    {
        core.ProcessTick(inputs, T0);
        return core.ProcessTick(inputs, T0.AddSeconds(seconds));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("  ", true)]
    [InlineData("0", true)]
    [InlineData(" 0 ", true)]
    [InlineData("123456", false)]
    public void IsNoPilotId_IsTheImportersTest(string? id, bool none)
        => Assert.Equal(none, SetupWarningCore.IsNoPilotId(id));

    [Fact]
    public void NoPilotId_IsFlaggedAfterTheSettleTime_NotAtOnce()
    {
        var core = new SetupWarningCore();
        var inputs = Inputs(pilotId: null);

        Assert.False(core.ProcessTick(inputs, T0).Flags.NoSimbriefPilotId);
        Assert.False(core.ProcessTick(inputs, T0.AddSeconds(15)).Flags.NoSimbriefPilotId);
        Assert.True(core.ProcessTick(inputs, T0.AddSeconds(20)).Flags.NoSimbriefPilotId);
    }

    [Fact]
    public void NoPilotId_IsNotFlagged_WhileProsimIsNotConnected_OrTheOptionIsOff()
    {
        Assert.False(After(new SetupWarningCore(), Inputs(pilotId: null, connected: false)).Flags.Any);
        Assert.False(After(new SetupWarningCore(), Inputs(enabled: false, pilotId: null, fmsPlan: true, ofp: true)).Flags.Any);
    }

    [Fact]
    public void NoPilotId_IsSpokenOnce_WhenAPlanIsInTheMcduWithNoOfp()
    {
        var core = new SetupWarningCore();
        // At start-up: flagged, and nothing is said while the MCDU holds no plan.
        var idle = After(core, Inputs(pilotId: "0"));
        Assert.True(idle.Flags.NoSimbriefPilotId);
        Assert.False(idle.SpeakNoPilotId);

        var planned = Inputs(pilotId: "0", fmsPlan: true);
        Assert.True(core.ProcessTick(planned, T0.AddSeconds(60)).SpeakNoPilotId);
        Assert.False(core.ProcessTick(planned, T0.AddSeconds(65)).SpeakNoPilotId);
        Assert.False(core.ProcessTick(planned, T0.AddSeconds(600)).SpeakNoPilotId);

        // The MCDU was cleared and another plan was typed in: once more.
        core.ProcessTick(Inputs(pilotId: "0"), T0.AddSeconds(700));
        Assert.True(core.ProcessTick(planned, T0.AddSeconds(800)).SpeakNoPilotId);
    }

    [Fact]
    public void NoPilotId_IsNotSpoken_WhenAnOfpIsLoaded()
    {
        var result = After(new SetupWarningCore(), Inputs(pilotId: null, fmsPlan: true, ofp: true, dayOpen: true));

        Assert.True(result.Flags.NoSimbriefPilotId);
        Assert.False(result.SpeakNoPilotId);
    }

    [Fact]
    public void PilotIdSet_ClearsTheFlag()
    {
        var core = new SetupWarningCore();
        After(core, Inputs(pilotId: null));

        Assert.False(core.ProcessTick(Inputs(pilotId: "123456"), T0.AddSeconds(30)).Flags.NoSimbriefPilotId);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void NoDutyDay_IsFlaggedAndOfferedOnce_WhenAnOfpIsLoadedOrTheBoardingRuns(bool ofp, bool boarding)
    {
        var core = new SetupWarningCore();
        var inputs = Inputs(ofp: ofp, boarding: boarding);

        // A new plan opens the day a moment after it loads: nothing before the settle time.
        Assert.False(core.ProcessTick(inputs, T0).Flags.NoDutyDay);
        var first = core.ProcessTick(inputs, T0.AddSeconds(20));
        Assert.True(first.Flags.NoDutyDay);
        Assert.True(first.OfferDutyDay);

        var later = core.ProcessTick(inputs, T0.AddSeconds(900));
        Assert.True(later.Flags.NoDutyDay);
        Assert.False(later.OfferDutyDay);
    }

    [Fact]
    public void NoDutyDay_IsNotFlagged_WhenTheDayOpensInsideTheSettleTime()
    {
        var core = new SetupWarningCore();
        core.ProcessTick(Inputs(ofp: true), T0);

        var result = core.ProcessTick(Inputs(ofp: true, dayOpen: true), T0.AddSeconds(25));

        Assert.False(result.Flags.NoDutyDay);
        Assert.False(result.OfferDutyDay);
    }

    [Fact]
    public void NoDutyDay_IsNotFlagged_WithNoPlanAndNoBoarding_OrAfterTheEndOfDuty_OrWithTheOptionOff()
    {
        Assert.False(After(new SetupWarningCore(), Inputs()).Flags.NoDutyDay);
        // The day was ended and the flown plan is still loaded.
        Assert.False(After(new SetupWarningCore(), Inputs(ofp: true, quiet: true)).Flags.NoDutyDay);
        Assert.False(After(new SetupWarningCore(), Inputs(enabled: false, ofp: true, boarding: true)).Flags.NoDutyDay);
    }

    [Fact]
    public void DayStarted_ClearsTheFlag_AndTheNextPlanWithNoDayIsOfferedAgain()
    {
        var core = new SetupWarningCore();
        After(core, Inputs(ofp: true));

        Assert.False(core.ProcessTick(Inputs(ofp: true, dayOpen: true), T0.AddSeconds(60)).Flags.NoDutyDay);

        core.ProcessTick(Inputs(ofp: true), T0.AddSeconds(4000));
        Assert.True(core.ProcessTick(Inputs(ofp: true), T0.AddSeconds(4030)).OfferDutyDay);
    }
}
