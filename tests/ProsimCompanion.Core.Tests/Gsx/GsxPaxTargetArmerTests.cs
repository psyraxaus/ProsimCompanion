using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Gsx;
using ProsimCompanion.Gsx.Automation;
using Xunit;

namespace ProsimCompanion.Core.Tests.Gsx;

/// <summary>
/// GSX must board our passenger figure (2026-12-09, LPPT on rc.12): the app armed 121, its own
/// "new OFP" SimBrief reload made GSX put 124 back four seconds later, and nothing wrote again
/// before Boarding was called eight minutes on. These tests pin the re-assertion.
/// </summary>
public sealed class GsxPaxTargetArmerTests : IDisposable
{
    private static readonly string Lvar = GsxLvarNames.NumPassengers.Name;

    private readonly TableSimVars _simVars = new();
    private readonly Mock<IGsxDecisionLog> _decisions = new();
    private readonly Mock<IDataRefSubscription> _bookedSeats = new();
    private readonly GsxPaxTargetArmer _armer;
    private string _seatString = Seats(121);

    public GsxPaxTargetArmerTests()
    {
        _bookedSeats.Setup(s => s.GetValue(It.IsAny<string?>())).Returns(() => _seatString);
        var prosim = new Mock<IProsimDataRefs>();
        prosim.Setup(p => p.SubscribeDynamic(ProsimDataRefNames.PaxBookedString.Name, It.IsAny<DataRefTier>())).Returns(_bookedSeats.Object);
        var options = new Mock<IOptionsMonitor<GsxOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new GsxOptions());
        _armer = new GsxPaxTargetArmer(prosim.Object, _simVars, options.Object, _decisions.Object, NullLogger<GsxAutomationService>.Instance);
    }

    public void Dispose() => _armer.Dispose();

    private static string Seats(int booked) => string.Join(',', Enumerable.Range(0, 132).Select(i => i < booked ? "true" : "false"));

    private int Writes => _simVars.Writes.Count(w => w.Name == Lvar);

    [Fact]
    public async Task GsxPutsItsOwnFigureBack_ALaterPumpWritesOursAgain()
    {
        Assert.True(await _armer.TryArmAsync());
        _simVars.Push(Lvar, 121); // our write read back
        Assert.True(await _armer.TryArmAsync());
        Assert.Equal(1, Writes);

        _simVars.Push(Lvar, 124); // GSX reloaded its SimBrief plan
        Assert.True(await _armer.TryArmAsync());

        Assert.Equal([(Lvar, 121d), (Lvar, 121d)], _simVars.Writes);
        _decisions.Verify(d => d.Record("pax target", "armed GSX with 121 passengers (booked manifest)"), Times.Once);
        _decisions.Verify(d => d.Record("pax target", "re-armed GSX with 121 passengers — GSX had 124"), Times.Once);
    }

    [Fact]
    public async Task OurOwnWrite_IsGivenThreePumpsToReadBack()
    {
        _simVars.Push(Lvar, 124);
        await _armer.TryArmAsync(); // the arming write; the LVAR cache still says 124

        await _armer.TryArmAsync();
        await _armer.TryArmAsync();
        Assert.Equal(1, Writes);

        await _armer.TryArmAsync(); // third pump without the read-back: GSX has it its own way
        Assert.Equal(2, Writes);
    }

    [Fact]
    public async Task BeforeBoarding_TheFigureIsWrittenAtOnce_WhateverReadBack()
    {
        await _armer.TryArmAsync();
        _simVars.Push(Lvar, 124);

        await _armer.AssertBeforeBoardingAsync();

        Assert.Equal(2, Writes);
        _decisions.Verify(
            d => d.Record("pax target", "re-armed GSX with 121 passengers — GSX had 124 (checked before the Boarding call)"),
            Times.Once);

        _simVars.Push(Lvar, 121);
        await _armer.AssertBeforeBoardingAsync();
        Assert.Equal(2, Writes); // GSX holds our figure — nothing to write
    }

    [Fact]
    public async Task BeforeBoarding_NotArmedYet_Arms()
    {
        await _armer.AssertBeforeBoardingAsync();

        Assert.Equal([(Lvar, 121d)], _simVars.Writes);
        _decisions.Verify(d => d.Record("pax target", "armed GSX with 121 passengers (booked manifest)"), Times.Once);
    }

    [Fact]
    public async Task AChangedManifest_IsWrittenOnTheNextPump()
    {
        await _armer.TryArmAsync();
        _simVars.Push(Lvar, 121);

        _seatString = Seats(118); // a forced re-import rolled the no-shows again
        await _armer.TryArmAsync();

        Assert.Equal((Lvar, 118d), _simVars.Writes[^1]);
        _decisions.Verify(d => d.Record("pax target", "re-armed GSX with 118 passengers — GSX had 121"), Times.Once);
    }

    [Fact]
    public async Task AGsxThatKeepsItsFigure_IsNotFoughtForEverByThePump_ButTheBoardingCallStillWrites()
    {
        await _armer.TryArmAsync();
        _simVars.Push(Lvar, 124); // never reads back ours

        for (var i = 0; i < 60; i++)
        {
            await _armer.TryArmAsync();
        }

        Assert.Equal(1 + GsxPaxTargetArmer.MaxReasserts, Writes);
        _decisions.Verify(
            d => d.RecordOnce("pax target", "GSX keeps 124 passengers against our 121 after 5 writes — not writing again until the Boarding call"),
            Times.AtLeastOnce);

        // The limit is the pump's: the write that decides what GSX boards always goes out.
        await _armer.AssertBeforeBoardingAsync();
        await _armer.AssertBeforeBoardingAsync();
        Assert.Equal(1 + GsxPaxTargetArmer.MaxReasserts + 2, Writes);

        _armer.Reset(); // a new departure cycle: the pump may write again
        await _armer.TryArmAsync();
        for (var i = 0; i < GsxPaxTargetArmer.EchoPumps; i++)
        {
            await _armer.TryArmAsync();
        }

        Assert.Equal(1 + GsxPaxTargetArmer.MaxReasserts + 2 + 2, Writes);
    }
}
