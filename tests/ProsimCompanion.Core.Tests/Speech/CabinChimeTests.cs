using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.TechLog;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Cabin;
using ProsimCompanion.Speech.Playback;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>ProSim's own chime for cabin calls (2026-12-19, option cabin.useProsimChime, off
/// by default): the one seam of the three cabin-chime callers.</summary>
public sealed class CabinChimeTests
{
    private readonly CabinOptions _options = new();
    private readonly FakeDataRefs _dataRefs = new();
    private readonly Mock<ISpeechPlayback> _playback = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly List<TimeSpan> _delays = [];

    public CabinChimeTests()
        => _playback.Setup(p => p.PlayChimeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>())).Returns(Task.CompletedTask);

    private CabinChime Create(IProsimDataRefs? dataRefs = null, ILogger<CabinChime>? logger = null)
        => new(OptionsSupport.Monitor(_options), _playback.Object, dataRefs ?? _dataRefs, _eventLog, logger ?? NullLogger<CabinChime>.Instance)
        {
            Delay = (time, _) =>
            {
                lock (_delays)
                {
                    _delays.Add(time);
                }

                return Task.CompletedTask;
            },
        };

    private async Task<string[]> EventsAsync(CabinChime chime)
    {
        await chime.LastSample;
        var path = _eventLog.Path;
        await _eventLog.DisposeAsync();
        return [.. File.ReadAllLines(path).Where(l => l.Contains("\"type\":\"cabin.chime\"", StringComparison.Ordinal))];
    }

    private IEnumerable<string> Presses => _dataRefs.Writes.Where(w => Equals(w.Value, "press")).Select(w => w.Name);

    [Fact]
    public async Task OptionOff_TheSynthesizedChimePlays_AndNoButtonIsPressed()
    {
        using var chime = Create();

        await chime.RingAsync("cabin call", CancellationToken.None);

        _playback.Verify(p => p.PlayChimeAsync("cabin", It.IsAny<CancellationToken>(), "cabin call"), Times.Once);
        Assert.Empty(_dataRefs.Writes);
        Assert.Empty(_delays);                                        // no settle: the synth call ends with the tone
        var line = Assert.Single(await EventsAsync(chime));
        Assert.Contains("\"source\":\"synth\"", line, StringComparison.Ordinal);
        Assert.Contains("\"reason\":\"cabin call\"", line, StringComparison.Ordinal);
        Assert.Contains("\"fallback\":false", line, StringComparison.Ordinal);
        Assert.DoesNotContain("\"button\"", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("FWD", ProsimDataRefNames.OhCallsFwd)]
    [InlineData("AFT", ProsimDataRefNames.OhCallsAft)]
    [InlineData("aft", ProsimDataRefNames.OhCallsAft)]
    [InlineData("", ProsimDataRefNames.OhCallsFwd)]
    [InlineData("MECH", ProsimDataRefNames.OhCallsFwd)]               // only FWD or AFT is ever pressed
    public async Task OptionOn_TheChosenCallsButtonIsPressed_AndThereIsNoSynthChime(string choice, string expected)
    {
        _options.UseProsimChime = true;
        _options.ProsimChimeButton = choice;
        using var chime = Create();

        await chime.RingAsync("cabin ding: final loadsheet", CancellationToken.None);

        Assert.Equal([expected], Presses);
        Assert.Single(_dataRefs.Writes);                              // the press and no other write
        _playback.Verify(p => p.PlayChimeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()), Times.Never);
        var line = Assert.Single(await EventsAsync(chime));
        Assert.Contains("\"source\":\"prosim\"", line, StringComparison.Ordinal);
        Assert.Contains($"\"button\":\"{CabinChime.Button(_options)}\"", line, StringComparison.Ordinal);
        Assert.Contains("\"fallback\":false", line, StringComparison.Ordinal);
        Assert.Contains("\"callsSwitchSeen\":", line, StringComparison.Ordinal);
        Assert.Contains("\"updatedRefs\":", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OptionOn_TheCallWaitsTheSettle_BeforeAVoiceMayFollow()
    {
        _options.UseProsimChime = true;
        using var chime = Create();

        await chime.RingAsync("cabin call", CancellationToken.None);
        await chime.LastSample;

        lock (_delays)
        {
            Assert.Contains(CabinChime.ProsimChimeSettle, _delays);
        }

        Assert.Equal(TimeSpan.FromMilliseconds(500), CabinChime.ProsimChimeSettle);
    }

    [Fact]
    public async Task OptionOn_ThePressFails_TheSynthChimePlaysInTheSameCall_WithOneWarningForTheEpisode()
    {
        _options.UseProsimChime = true;
        var dataRefs = new Mock<IProsimDataRefs> { DefaultValue = DefaultValue.Mock };
        dataRefs.Setup(d => d.PressMomentaryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("ProSim is not connected"));
        var logger = new Mock<ILogger<CabinChime>>();
        using var chime = Create(dataRefs.Object, logger.Object);

        await chime.RingAsync("cabin call", CancellationToken.None);
        await chime.RingAsync("cabin call", CancellationToken.None);

        _playback.Verify(p => p.PlayChimeAsync("cabin", It.IsAny<CancellationToken>(), "cabin call"), Times.Exactly(2)); // no chime is lost
        logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
        var lines = await EventsAsync(chime);
        Assert.Equal(2, lines.Length);
        Assert.All(lines, l =>
        {
            Assert.Contains("\"source\":\"synth\"", l, StringComparison.Ordinal);
            Assert.Contains("\"fallback\":true", l, StringComparison.Ordinal);
            Assert.Contains("\"button\":\"FWD\"", l, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task OptionOn_WhileAtcTransmits_NoButtonIsPressed_UntilAtcHasFinished()
    {
        _options.UseProsimChime = true;
        var polls = 0;
        var pressesWhileTalking = 0;
        using var chime = Create();
        chime.AtcTalking = () =>
        {
            pressesWhileTalking += Presses.Count();
            return ++polls <= 3;                                      // ATC talks for three polls
        };

        await chime.RingAsync("cabin call", CancellationToken.None);

        Assert.Equal(0, pressesWhileTalking);
        Assert.Equal([ProsimDataRefNames.OhCallsFwd], Presses);
        Assert.Contains("\"atcWaitedMs\":750", Assert.Single(await EventsAsync(chime)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OptionOn_AtcNeverStops_ThePressComesAtTheLongestWait()
    {
        _options.UseProsimChime = true;
        using var chime = Create();
        chime.AtcTalking = () => true;

        await chime.RingAsync("cabin call", CancellationToken.None);

        Assert.Equal([ProsimDataRefNames.OhCallsFwd], Presses);
        Assert.Contains($"\"atcWaitedMs\":{(int)AtcTransmittingRule.MaxDefer.TotalMilliseconds}", Assert.Single(await EventsAsync(chime)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheArbitersSlotAlreadyWaited_SoTheChimeDoesNotWaitAgain()
    {
        _options.UseProsimChime = true;
        var asked = 0;
        using var chime = Create();
        chime.AtcTalking = () =>
        {
            asked++;
            return true;
        };

        await chime.RingAsync("cabin.secure", CancellationToken.None, waitForAtc: false);

        Assert.Equal(0, asked);
        Assert.Equal([ProsimDataRefNames.OhCallsFwd], Presses);
    }

    [Fact]
    public async Task OptionOff_AtcIsNotLookedAt_TheSynthPathIsUnchanged()
    {
        var asked = 0;
        using var chime = Create();
        chime.AtcTalking = () =>
        {
            asked++;
            return true;
        };

        await chime.RingAsync("cabin call", CancellationToken.None);

        Assert.Equal(0, asked);
        _playback.Verify(p => p.PlayChimeAsync("cabin", It.IsAny<CancellationToken>(), "cabin call"), Times.Once);
    }

    // rc.21, DL: prosimSoundSeen and acpCallLampSeen read false on each press of the flights
    // of 2026-12-18 and 2026-12-19 with the chime heard each time. The two fields are gone;
    // callsSwitchSeen and updatedRefs stay.
    [Fact]
    public async Task TheEvent_HasNoSoundAndLampFields_AlsoWhenThoseDatarefsAreLit()
    {
        _options.UseProsimChime = true;
        _dataRefs.Values[ProsimDataRefNames.AudioCabinCallFwd.Name] = 1;
        _dataRefs.Values[ProsimDataRefNames.Asp2CabCall.Name] = 2;
        using var chime = Create();

        await chime.RingAsync("cabin call", CancellationToken.None);

        var line = Assert.Single(await EventsAsync(chime));
        Assert.DoesNotContain("prosimSoundSeen", line, StringComparison.Ordinal);
        Assert.DoesNotContain("acpCallLampSeen", line, StringComparison.Ordinal);
        Assert.Contains("\"callsSwitchSeen\":", line, StringComparison.Ordinal);
        Assert.Contains("\"updatedRefs\":", line, StringComparison.Ordinal);
    }
}
