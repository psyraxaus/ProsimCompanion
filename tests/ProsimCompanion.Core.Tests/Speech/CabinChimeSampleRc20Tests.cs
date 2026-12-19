using System.Text.Json;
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

/// <summary>rc.20, CH. ESSA 2026-12-18: four CALLS FWD presses, the owner heard ProSim's
/// chime each time, and every <c>cabin.chime</c> read prosimSoundSeen false and
/// acpCallLampSeen false. The sample read the cached values every 50 ms only, so a value
/// that goes to 1 and back between two reads was not seen. These tests give the sample a
/// feed that pushes such short values.</summary>
public sealed class CabinChimeSampleRc20Tests
{
    private readonly CabinOptions _options = new() { UseProsimChime = true };
    private readonly Mock<ISpeechPlayback> _playback = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();

    private CabinChime Create(IProsimDataRefs dataRefs)
        => new(OptionsSupport.Monitor(_options), _playback.Object, dataRefs, _eventLog, NullLogger<CabinChime>.Instance)
        {
            Delay = (_, _) => Task.CompletedTask,
        };

    private async Task<JsonElement> ChimeEventAsync(CabinChime chime)
    {
        await chime.LastSample;
        var path = _eventLog.Path;
        await _eventLog.DisposeAsync();
        var line = Assert.Single(File.ReadAllLines(path), l => l.Contains("\"type\":\"cabin.chime\"", StringComparison.Ordinal));
        return JsonDocument.Parse(line).RootElement.GetProperty("payload");
    }

    [Fact]
    public async Task AShortSoundState_ThatIsBackAtZeroBeforeTheNextRead_IsSeen()
    {
        var feed = new PulseDataRefs();
        feed.OnPress = () =>
        {
            feed.Push(ProsimDataRefNames.AudioCabinCallFwd.Name, 1);
            feed.Push(ProsimDataRefNames.AudioCabinCallFwd.Name, 0);
        };
        using var chime = Create(feed);
        await chime.RingAsync("cabin call", CancellationToken.None);       // the first ring makes the subscriptions
        await chime.LastSample;

        await chime.RingAsync("cabin call", CancellationToken.None);

        await chime.LastSample;
        var path = _eventLog.Path;
        await _eventLog.DisposeAsync();
        var payloads = File.ReadAllLines(path)
            .Where(l => l.Contains("\"type\":\"cabin.chime\"", StringComparison.Ordinal))
            .Select(l => JsonDocument.Parse(l).RootElement.GetProperty("payload"))
            .ToArray();
        Assert.Equal(2, payloads.Length);
        Assert.All(payloads, p => Assert.True(p.GetProperty("prosimSoundSeen").GetBoolean()));
        Assert.False(payloads[1].GetProperty("acpCallLampSeen").GetBoolean());
        Assert.Contains(ProsimDataRefNames.AudioCabinCallFwd.Name, Names(payloads[1]));
    }

    [Fact]
    public async Task TheSwitch_ReadBackAsPushed_SaysProSimTookThePress()
    {
        var feed = new PulseDataRefs();
        feed.OnPress = () =>
        {
            feed.Push(ProsimDataRefNames.OhCallsFwd, 1);
            feed.Push(ProsimDataRefNames.OhCallsFwd, 0);
        };
        using var chime = Create(feed);

        await chime.RingAsync("cabin call", CancellationToken.None);

        var payload = await ChimeEventAsync(chime);
        Assert.True(payload.GetProperty("callsSwitchSeen").GetBoolean());
        Assert.False(payload.GetProperty("prosimSoundSeen").GetBoolean());
        Assert.False(payload.GetProperty("acpCallLampSeen").GetBoolean());
        Assert.Contains(ProsimDataRefNames.OhCallsFwd, Names(payload));    // two pushes: more than the first value
    }

    [Fact]
    public async Task NothingMoves_AllThreeAreFalse_AndNoNameIsListed_TheFlightsEvent()
    {
        var feed = new PulseDataRefs();
        using var chime = Create(feed);

        await chime.RingAsync("cabin ding: final loadsheet", CancellationToken.None);

        var payload = await ChimeEventAsync(chime);
        Assert.Equal("prosim", payload.GetProperty("source").GetString());
        Assert.False(payload.GetProperty("prosimSoundSeen").GetBoolean());
        Assert.False(payload.GetProperty("acpCallLampSeen").GetBoolean());
        Assert.False(payload.GetProperty("callsSwitchSeen").GetBoolean());
        Assert.Empty(Names(payload));
    }

    [Fact]
    public async Task TheFirstValueOfANewSubscription_IsNotAnAnswerToThePress()
    {
        var feed = new PulseDataRefs();
        feed.OnPress = () => feed.Push(ProsimDataRefNames.Asp2CabCall.Name, 0);   // ProSim's first value, one push
        using var chime = Create(feed);

        await chime.RingAsync("cabin call", CancellationToken.None);

        var payload = await ChimeEventAsync(chime);
        Assert.False(payload.GetProperty("acpCallLampSeen").GetBoolean());
        Assert.Empty(Names(payload));
    }

    [Fact]
    public async Task TheAftButton_WatchesTheAftSwitch()
    {
        _options.ProsimChimeButton = "AFT";
        var feed = new PulseDataRefs();
        feed.OnPress = () => feed.Push(ProsimDataRefNames.OhCallsAft, 1);
        using var chime = Create(feed);

        await chime.RingAsync("cabin call", CancellationToken.None);

        var payload = await ChimeEventAsync(chime);
        Assert.Equal("AFT", payload.GetProperty("button").GetString());
        Assert.True(payload.GetProperty("callsSwitchSeen").GetBoolean());
    }

    private static string[] Names(JsonElement payload)
        => [.. payload.GetProperty("updatedRefs").EnumerateArray().Select(e => e.GetString()!)];

    /// <summary>The real subscription table, with a press that lets the test push values the
    /// way ProSim does: on its own thread, between two reads of the sample.</summary>
    private sealed class PulseDataRefs : IProsimDataRefs
    {
        private readonly DataRefSubscriptionTable _table = new();
        private DateTimeOffset _clock = new(2026, 12, 18, 23, 23, 56, TimeSpan.Zero);

        public Action? OnPress { get; set; }

        public IDataRefSubscription SubscribeDynamic(string name, DataRefTier tier) => _table.Subscribe(name, tier);

        public Task WriteAsync(string name, object? value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task PressMomentaryAsync(string name, CancellationToken cancellationToken = default)
        {
            OnPress?.Invoke();
            return Task.CompletedTask;
        }

        public void Push(string name, object value)
        {
            _clock = _clock.AddMilliseconds(10);
            _table.UpdateValue(name, value, _clock);
        }
    }
}
