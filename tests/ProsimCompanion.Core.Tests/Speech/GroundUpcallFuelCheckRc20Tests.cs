using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Crew;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// Commit CC (rc.20; ESSA 2026-12-18): the ground crew's fuel check. "Refueling complete,
/// 4.2 tonnes on board" was said with 4,176 kg against a block fuel of 5,200 kg.
/// </summary>
public sealed class GroundUpcallFuelCheckRc20Tests
{
    private static GroundUpcallCore.UpcallSample Sample(GsxServiceStage refuel)
        => new(
            Phase: FlightPhase.Preflight,
            GroundPower: false,
            Chocks: false,
            RefuelStage: refuel,
            CateringStage: GsxServiceStage.Waiting,
            CallOnGroundPower: true,
            CallOnChocks: true,
            CallOnRefuelComplete: true,
            CallOnCateringComplete: true,
            CallOnRefuelStarted: true);

    [Fact]
    public void AnAbortedRefuelling_GivesNoCompleteCall()
    {
        // Requested, then the abort: the board shows the step held, never Completed.
        var (state, _) = GroundUpcallCore.Evaluate(GroundUpcallCore.UpcallState.Initial, Sample(GsxServiceStage.Waiting));
        (state, _) = GroundUpcallCore.Evaluate(state, Sample(GsxServiceStage.Requested));
        (_, var call) = GroundUpcallCore.Evaluate(state, Sample(GsxServiceStage.Held));

        Assert.Null(call);
    }

    [Fact]
    public void AfterAShortEnd_TheNextRunIsReportedLikeAFirstOne()
    {
        var (state, _) = GroundUpcallCore.Evaluate(GroundUpcallCore.UpcallState.Initial, Sample(GsxServiceStage.Waiting));
        (state, _) = GroundUpcallCore.Evaluate(state, Sample(GsxServiceStage.Active));
        (state, var first) = GroundUpcallCore.Evaluate(state, Sample(GsxServiceStage.Completed));
        Assert.Equal(GroundUpcallCore.UpcallKind.RefuelComplete, first);

        state = GroundUpcallCore.OnRefuelEndedShort(state);
        (state, _) = GroundUpcallCore.Evaluate(state, Sample(GsxServiceStage.Held));
        (state, var started) = GroundUpcallCore.Evaluate(state, Sample(GsxServiceStage.Active));
        (_, var second) = GroundUpcallCore.Evaluate(state, Sample(GsxServiceStage.Completed));

        Assert.Equal(GroundUpcallCore.UpcallKind.RefuelStarted, started);
        Assert.Equal(GroundUpcallCore.UpcallKind.RefuelComplete, second);
    }

    [Fact]
    public void BoardingComplete_WithTheFuelShort_WarnsOncePerCycle()
    {
        var (state, warn) = GroundUpcallCore.OnBoardingCompleted(GroundUpcallCore.UpcallState.Initial, 4176, 5200, GsxServiceStage.Held);
        Assert.NotNull(warn);
        Assert.Equal(1024, warn.ShortKg);

        (state, var again) = GroundUpcallCore.OnBoardingCompleted(state, 4176, 5200, GsxServiceStage.Held);
        Assert.Null(again);

        (_, var nextLeg) = GroundUpcallCore.OnBoardingCompleted(GroundUpcallCore.OnFlightCycleReset(state), 4176, 5200, GsxServiceStage.Held);
        Assert.NotNull(nextLeg);
    }

    [Theory]
    [InlineData(5200, 5200, GsxServiceStage.Completed)]      // the fuel is there
    [InlineData(5150, 5200, GsxServiceStage.Completed)]      // inside the tolerance
    [InlineData(4176, 0, GsxServiceStage.Waiting)]           // no figure
    [InlineData(4176, 5200, GsxServiceStage.Requested)]      // the truck is on its way
    [InlineData(4708, 5200, GsxServiceStage.Active)]         // the flight at 23:23: fuelling
    public void BoardingComplete_DoesNotWarn(double fobKg, double figureKg, GsxServiceStage refuel)
    {
        var (_, warn) = GroundUpcallCore.OnBoardingCompleted(GroundUpcallCore.UpcallState.Initial, fobKg, figureKg, refuel);

        Assert.Null(warn);
    }
}
