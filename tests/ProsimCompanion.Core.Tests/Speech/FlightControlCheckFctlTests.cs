using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Tests.Diagnostics.Ecam;
using ProsimCompanion.Prosim.DataRefs;
using ProsimCompanion.Speech.Checklists;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// Commit AY (rc.19, 2026-12-15). B9: the FO's own sweep in the shipped Flight Control Check
/// goes aft first (owner report 2026-12-14: the FO sidestick moved the wrong way). B8: the
/// ECAM F/CTL page is selected for the check and given back (off by default).
/// </summary>
public sealed class FlightControlCheckFctlTests : IDisposable
{
    private readonly SpeechOptions _options = new() { FctlPageForControlCheck = true };
    private readonly TableDataRefs _feed = new();
    private readonly Mock<IProsimDataRefs> _dataRefs = new();
    private readonly FctlPageSelector _selector;
    private int _presses;
    private bool _pressTogglesLight = true;

    public FlightControlCheckFctlTests()
    {
        _dataRefs.Setup(d => d.SubscribeDynamic(It.IsAny<string>(), It.IsAny<DataRefTier>()))
            .Returns((string name, DataRefTier tier) => _feed.SubscribeDynamic(name, tier));
        _dataRefs.Setup(d => d.PressMomentaryAsync(ProsimDataRefNames.EcamFctl, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                _presses++;
                if (_pressTogglesLight)
                {
                    Light(_selector!.Lit() != true);
                }

                return Task.CompletedTask;
            });
        _selector = new FctlPageSelector(
            _dataRefs.Object, SpeechTestSupport.SpeechMonitor(_options), SpeechTestSupport.TempEventLog(),
            NullLogger<FctlPageSelector>.Instance)
        {
            Delay = (_, _) => Task.CompletedTask,
        };
    }

    public void Dispose() => _selector.Dispose();

    /// <summary>ProSim's value for the light. The selector subscribes on its first read, and
    /// the feed delivers to subscribers only - so subscribe first, as the live feed would
    /// deliver the current value right after the subscription.</summary>
    private void Light(bool on)
    {
        _ = _selector.Lit();
        _feed.Push(ProsimDataRefNames.EcamFctlIndicator.Name, (byte)(on ? 1 : 0));
    }

    [Fact]
    public async Task FirstRead_WaitsForTheFirstValueOfTheLight()
    {
        // The light is ON but its value arrives only after the subscription is made.
        var polls = 0;
        using var selector = new FctlPageSelector(
            _dataRefs.Object, SpeechTestSupport.SpeechMonitor(_options), SpeechTestSupport.TempEventLog(),
            NullLogger<FctlPageSelector>.Instance)
        {
            Delay = (_, _) =>
            {
                if (++polls == 3)
                {
                    _feed.Push(ProsimDataRefNames.EcamFctlIndicator.Name, (byte)1);
                }

                return Task.CompletedTask;
            },
        };

        await selector.SelectAsync(CancellationToken.None);

        Assert.Equal(0, _presses); // already lit: not pressed off
    }

    // ---- B9: the sweep in the shipped file ------------------------------------------------------

    private sealed record Step(string Dataref, double To);

    private static List<Step> ShippedSweep()
    {
        var path = Path.Combine(RepoRoot(), "src", "ProsimCompanion.App", "config", "checklists", "flight-control-check.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return [.. doc.RootElement.GetProperty("items")[0].GetProperty("action").GetProperty("steps").EnumerateArray()
            .Select(s => new Step(s.GetProperty("dataref").GetString()!, s.GetProperty("to").GetDouble()))];
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ProsimCompanion.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    [Fact]
    public void Sweep_Pitch_GoesAftFirst_ThenForward_ThenNeutral()
    {
        // The convention this test pins (owner report 2026-12-14, to be proven by the
        // controlcheck.sweep-step telemetry of commit AU): on system.analog.A_FC_FO_PITCH the
        // normalized +1 (raw 1024) is the AFT stop. Airbus order: full aft, full forward, neutral.
        var pitch = ShippedSweep().Where(s => s.Dataref == "system.analog.A_FC_FO_PITCH").Select(s => s.To).ToList();

        Assert.Equal([1.0, -1.0, 0.0], pitch);
        Assert.Equal(1024, CopilotControls.NormalizedToRaw(pitch[0]));
        Assert.Equal(0, CopilotControls.NormalizedToRaw(pitch[1]));
        Assert.Equal(512, CopilotControls.NormalizedToRaw(pitch[2]));
    }

    [Theory]
    [InlineData("system.analog.A_FC_FO_ROLL")]
    [InlineData("system.analog.A_FC_FO_RUDDER")]
    public void Sweep_RollAndRudder_GoLeftFirst_ThenRight_ThenNeutral(string dataref)
        => Assert.Equal([-1.0, 1.0, 0.0], ShippedSweep().Where(s => s.Dataref == dataref).Select(s => s.To).ToList());

    [Fact]
    public void Sweep_Order_IsPitchRollRudder_AndOnlyTheFoSideAnalogs()
    {
        var sweep = ShippedSweep();
        Assert.Equal(9, sweep.Count);
        Assert.Equal(
            ["system.analog.A_FC_FO_PITCH", "system.analog.A_FC_FO_ROLL", "system.analog.A_FC_FO_RUDDER"],
            sweep.Select(s => s.Dataref).Distinct().ToList());
    }

    // ---- B8: the ECAM F/CTL page ---------------------------------------------------------------

    [Fact]
    public void OptionDefaultsOff()
        => Assert.False(new SpeechOptions().FctlPageForControlCheck);

    [Fact]
    public void WriteGate_AllowsTheFctlButton_AndNoOtherEcamButton()
    {
        Assert.True(ProsimWriteGate.IsAllowed(ProsimDataRefNames.EcamFctl));
        Assert.False(ProsimWriteGate.IsAllowed(ProsimDataRefNames.EcamEngine));
        Assert.False(ProsimWriteGate.IsAllowed(ProsimDataRefNames.EcamDoor));
        Assert.False(ProsimWriteGate.IsAllowed(ProsimDataRefNames.EcamFctlIndicator.Name));
    }

    [Fact]
    public async Task NotLit_PressAtTheStart_AndAgainAtTheEnd()
    {
        Light(false);

        await _selector.SelectAsync(CancellationToken.None);
        Assert.Equal(1, _presses);
        Assert.True(_selector.Lit());

        await _selector.RestoreAsync();
        Assert.Equal(2, _presses);
        Assert.False(_selector.Lit());

        // A second restore (nothing selected by the FO any more) presses nothing.
        await _selector.RestoreAsync();
        Assert.Equal(2, _presses);
    }

    [Fact]
    public async Task AlreadyLit_NoPressAtTheStart_AndThePilotsPageIsLeftAtTheEnd()
    {
        Light(true);

        await _selector.SelectAsync(CancellationToken.None);
        await _selector.RestoreAsync();

        Assert.Equal(0, _presses);
        Assert.True(_selector.Lit());
    }

    [Fact]
    public async Task End_PressesOnlyWhileTheLightIsOn()
    {
        Light(false);
        await _selector.SelectAsync(CancellationToken.None);

        // The pilot changed the SD page during the check: the light is off.
        Light(false);
        await _selector.RestoreAsync();

        Assert.Equal(1, _presses); // a press now would select the page again
    }

    [Fact]
    public async Task End_LightNotReadable_NoPress()
    {
        // No value for the light at all: pressed at the start (not lit as far as known),
        // nothing at the end.
        _pressTogglesLight = false;

        await _selector.SelectAsync(CancellationToken.None);
        await _selector.RestoreAsync();

        Assert.Equal(1, _presses);
    }

    [Fact]
    public async Task OptionOff_NoWrites()
    {
        _options.FctlPageForControlCheck = false;
        Light(false);

        await _selector.SelectAsync(CancellationToken.None);
        await _selector.RestoreAsync();

        Assert.Equal(0, _presses);
        _dataRefs.Verify(d => d.PressMomentaryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _dataRefs.Verify(d => d.WriteAsync(It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task APressThatFails_DoesNotStopTheCheck_AndNothingIsPressedAtTheEnd()
    {
        Light(false);
        _dataRefs.Setup(d => d.PressMomentaryAsync(ProsimDataRefNames.EcamFctl, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("ProSim not connected"));

        await _selector.SelectAsync(CancellationToken.None); // no throw
        await _selector.RestoreAsync();

        _dataRefs.Verify(d => d.PressMomentaryAsync(ProsimDataRefNames.EcamFctl, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OnlyTheMomentaryPressIsUsed_TheSwitchIsNeverWritten()
    {
        Light(false);
        await _selector.SelectAsync(CancellationToken.None);
        await _selector.RestoreAsync();

        _dataRefs.Verify(d => d.WriteAsync(It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
