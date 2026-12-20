using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Steering;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Core.Tests.Speech;
using Xunit;

namespace ProsimCompanion.Core.Tests.Steering;

/// <summary>rc.21, DF: the values of the live tile on the Steering page. Read only.</summary>
public sealed class SteeringLiveRc21Tests
{
    [Fact]
    public void TheView_GivesTheSevenValues_AndWritesNothing()
    {
        var prosim = new FakeDataRefs();
        var sim = new TableSimVars();
        using var view = new SteeringLiveFeed(prosim, sim).Open();

        prosim.Values[ProsimDataRefNames.FcInputTillerTotal.Name] = 0.25;
        prosim.Values[ProsimDataRefNames.FcInputRudderTotal.Name] = -0.5;
        prosim.Values[ProsimDataRefNames.FcCaptTillerPedalDisconnect.Name] = 1;
        prosim.Values[ProsimDataRefNames.FcNosewheel.Name] = 18.5;
        sim.Push("RUDDER POSITION", -0.48);
        sim.Push("GEAR CENTER STEER ANGLE", 6.0);
        sim.Push("GROUND VELOCITY", 12.0);

        Assert.Equal(new SteeringLiveReading(0.25, -0.5, true, 18.5, -0.48, 6.0, 12.0), view.Read());
        Assert.Empty(prosim.Writes);
        Assert.Empty(sim.Writes);
    }

    [Fact]
    public void AValueThatDidNotArrive_IsNotKnown_NotZero()
    {
        using var view = new SteeringLiveFeed(new FakeDataRefs(), new TableSimVars()).Open();

        Assert.Equal(new SteeringLiveReading(null, null, null, null, null, null, null), view.Read());
    }

    [Fact]
    public void WithNoProSimAndNoMsfs_TheViewStillWorks()
    {
        using var view = new SteeringLiveFeed().Open();

        Assert.Equal(new SteeringLiveReading(null, null, null, null, null, null, null), view.Read());
    }

    [Fact]
    public void ThePedalDisconnect_NotPushed_IsFalse()
    {
        var prosim = new FakeDataRefs();
        using var view = new SteeringLiveFeed(prosim).Open();
        prosim.Values[ProsimDataRefNames.FcCaptTillerPedalDisconnect.Name] = 0;

        Assert.False(view.Read().PedalDisconnect);
    }
}
