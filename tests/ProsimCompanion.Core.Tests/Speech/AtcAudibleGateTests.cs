using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Radios;
using ProsimCompanion.Core.Tests.Gsx.Fakes;
using ProsimCompanion.Core.Tests.TechLog;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Cabin;
using ProsimCompanion.Speech.Playback;
using ProsimCompanion.Speech.SayIntentions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// "Don't wait for ATC when VHF1 is not audible" (rc.21, DB; option
/// <c>sayIntentions.doNotWaitWhenAtcNotAudible</c>, off by default): the gate that Speech asks,
/// and the two waits that have their own radio rule - the First Officer's advisory lines
/// (<see cref="FoLineGate"/>) and the cabin chime. The speech queue's rule is in
/// <see cref="AtcTransmittingRuleTests"/>; the reading itself is the Audio project's
/// (<c>AcpChannelFeedTests</c>).
/// </summary>
public sealed class AtcAudibleGateTests
{
    private readonly SayIntentionsOptions _options = new() { Enabled = true, DoNotWaitWhenAtcNotAudible = true };
    private readonly Mock<IAtcAudibilitySource> _source = new();

    private AtcAudibleGate Gate(JsonlEventLog? eventLog = null, bool withSource = true)
        => new(OptionsSupport.Monitor(_options), NullLogger<AtcAudibleGate>.Instance, withSource ? _source.Object : null, eventLog);

    private void SourceSays(bool audible, string basis)
        => _source.Setup(s => s.Read(It.IsAny<AtcAudibleSource>())).Returns(new AtcAudibility(audible, basis));

    [Fact]
    public void TheOptionIsOffByDefault_AndTheSourceIsTheAudioPanel()
    {
        var defaults = new SayIntentionsOptions();

        Assert.False(defaults.DoNotWaitWhenAtcNotAudible);
        Assert.Equal("acp", defaults.AtcAudibleSource);
    }

    [Theory]
    [InlineData(false, true)]   // the option off
    [InlineData(true, false)]   // SayIntentions off
    public void OptionOff_AtcIsAudible_AndTheSourceIsNotAsked(bool sayIntentionsOn, bool optionOn)
    {
        _options.Enabled = sayIntentionsOn;
        _options.DoNotWaitWhenAtcNotAudible = optionOn;
        SourceSays(false, AtcAudibility.AcpLatch);

        Assert.Equal(new AtcAudibility(true, AtcAudibility.OptionOff), Gate().Read());
        _source.Verify(s => s.Read(It.IsAny<AtcAudibleSource>()), Times.Never);
    }

    [Fact]
    public void NoAudioPillar_OrACheckThatThrows_IsAudible()
    {
        Assert.Equal(new AtcAudibility(true, AtcAudibility.NoSource), Gate(withSource: false).Read());

        _source.Setup(s => s.Read(It.IsAny<AtcAudibleSource>())).Throws(new InvalidOperationException("no audio"));
        Assert.Equal(new AtcAudibility(true, AtcAudibility.Unknown), Gate().Read());
    }

    [Theory]
    [InlineData("acp", AtcAudibleSource.Acp)]
    [InlineData("voicemeeter", AtcAudibleSource.VoiceMeeter)]
    [InlineData(" Both ", AtcAudibleSource.Both)]
    [InlineData("", AtcAudibleSource.Acp)]
    [InlineData("something", AtcAudibleSource.Acp)]
    public void TheGateAsksTheSourceOfTheSettings(string setting, AtcAudibleSource expected)
    {
        _options.AtcAudibleSource = setting;
        SourceSays(false, AtcAudibility.AcpLatch);

        Assert.Equal(new AtcAudibility(false, AtcAudibility.AcpLatch), Gate().Read());
        _source.Verify(s => s.Read(expected), Times.Once);
    }

    [Fact]
    public async Task EachChange_IsOneEvent_WithTheAnswerTheBasisAndTheSource()
    {
        var eventLog = SpeechTestSupport.TempEventLog();
        var gate = Gate(eventLog);

        SourceSays(true, AtcAudibility.Heard);
        _ = gate.Read();                                   // audible from the start: no event
        SourceSays(false, AtcAudibility.AcpLatch);
        _ = gate.Read();
        _ = gate.Read();                                   // no change: no second event
        SourceSays(true, AtcAudibility.Heard);
        _ = gate.Read();

        var path = eventLog.Path;
        await eventLog.DisposeAsync();
        var lines = File.ReadAllLines(path).Where(l => l.Contains("\"type\":\"speech.atc-audible\"", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, lines.Length);
        Assert.Contains("\"atcAudible\":false", lines[0], StringComparison.Ordinal);
        Assert.Contains("\"audibleBasis\":\"acp-latch\"", lines[0], StringComparison.Ordinal);
        Assert.Contains("\"source\":\"acp\"", lines[0], StringComparison.Ordinal);
        Assert.Contains("\"atcAudible\":true", lines[1], StringComparison.Ordinal);
    }

    // ---- the First Officer's advisory lines ----

    [Fact]
    public void FoLineGate_ABusyRadioHoldsTheLine_ButNotWhenThePilotCannotHearIt()
    {
        var sim = new TableSimVars();
        SourceSays(true, AtcAudibility.Heard);
        using var gate = new FoLineGate(NullLogger<FoLineGate>.Instance, simVars: sim, atcAudible: Gate());
        sim.Push("L:SIAI_COM1_RECEIVING", 0);
        sim.Push("L:SIAI_RADIO_PTT", 0);

        // A quiet radio: nothing holds, and the audio panel is not read.
        Assert.Null(gate.Hold());
        _source.Verify(s => s.Read(It.IsAny<AtcAudibleSource>()), Times.Never);

        sim.Push("L:SIAI_COM1_RECEIVING", 1);
        Assert.Equal("radio", gate.Hold()?.Reason);

        SourceSays(false, AtcAudibility.AcpLatch);
        Assert.Null(gate.Hold());
    }

    [Fact]
    public void FoLineGate_TheOtherHoldsStay_WhenAtcIsNotAudible()
    {
        var sim = new TableSimVars();
        var checklist = new ProsimCompanion.Speech.Checklists.ChecklistActivity();
        checklist.Attach(() => true);
        SourceSays(false, AtcAudibility.AcpLatch);
        using var gate = new FoLineGate(NullLogger<FoLineGate>.Instance, checklist: checklist, simVars: sim, atcAudible: Gate());
        sim.Push("L:SIAI_COM1_RECEIVING", 1);

        Assert.Equal("checklist", gate.Hold()?.Reason);
    }

    // ---- the cabin chime ----

    [Fact]
    public async Task CabinChime_DoesNotWaitForAtc_ThatThePilotCannotHear()
    {
        var dataRefs = new FakeDataRefs();
        var eventLog = SpeechTestSupport.TempEventLog();
        SourceSays(false, AtcAudibility.AcpLatch);
        using var chime = new CabinChime(
            OptionsSupport.Monitor(new CabinOptions { UseProsimChime = true }),
            Mock.Of<ISpeechPlayback>(),
            dataRefs,
            eventLog,
            NullLogger<CabinChime>.Instance,
            atcAudible: Gate())
        {
            Delay = (_, _) => Task.CompletedTask,
            AtcTalking = () => true,                       // ATC never stops
        };

        await chime.RingAsync("cabin call", CancellationToken.None);
        await chime.LastSample;

        Assert.Contains(dataRefs.Writes, w => w.Name == ProsimDataRefNames.OhCallsFwd && Equals(w.Value, "press"));
        var path = eventLog.Path;
        await eventLog.DisposeAsync();
        var line = Assert.Single(File.ReadAllLines(path), l => l.Contains("\"type\":\"cabin.chime\"", StringComparison.Ordinal));
        Assert.DoesNotMatch("\"atcWaitedMs\":\\d", line);  // no wait: the field has no number
    }
}
