using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Radios;
using ProsimCompanion.Speech.Radios;
using ProsimCompanion.Speech.Recognition;
using ProsimCompanion.Speech.SayIntentions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// Commit BL (2026-12-19): "Please set the correct ATC frequency." (2026-12-15 02:55:21Z,
/// COM1 on 124.850, Ground 118.125 assigned) was a did-not-catch.
/// </summary>
public sealed class CorrectFrequencyVoiceFeatureTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 2, 30, 0, TimeSpan.Zero);

    private readonly SayIntentionsOptions _options = new() { Enabled = true };
    private readonly RadioStore _radios = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly Mock<IRadioTuner> _tuner = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();

    public CorrectFrequencyVoiceFeatureTests()
        => _tuner.Setup(t => t.TuneCom1Async(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(RadioTuneOutcome.Tuned);

    private CorrectFrequencyVoiceFeature Feature(bool withTuner = true)
    {
        var monitor = new Mock<IOptionsMonitor<SayIntentionsOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(() => _options);
        return new CorrectFrequencyVoiceFeature(
            monitor.Object, _radios, _arbiter, _eventLog, NullLogger<CorrectFrequencyVoiceFeature>.Instance,
            withTuner ? _tuner.Object : null);
    }

    private void Assign(string station, int khz)
        => _radios.Update(s => s with
        {
            Com1ActiveKhz = 124_850,
            Com1Live = true,
            Assigned = new RadioAssignment(station, khz, RadioAssignmentSource.CorrectFrequency, T0),
        });

    private async Task<System.Text.Json.JsonElement> EventAsync()
    {
        await _eventLog.DisposeAsync();
        return File.ReadAllLines(_eventLog.Path).Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement)
            .Single(e => e.GetProperty("type").GetString() == CorrectFrequencyVoiceFeature.EventName)
            .GetProperty("payload");
    }

    [Theory]
    [InlineData("set the correct ATC frequency")]
    [InlineData("Tune the correct frequency.")]
    [InlineData("tune it")]
    [InlineData("tune ground")]
    public async Task TheWords_TuneTheAssignedFrequency_WithTheConfirmLineOfTheOffer(string heard)
    {
        Assign("GROUND", 118_125);
        var feature = Feature();

        await feature.HandleAsync(heard, CommandMatcher.Normalize(heard));

        _tuner.Verify(t => t.TuneCom1Async(118_125, CorrectFrequencyVoiceFeature.TuneReason, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal("Ground tuned.", Assert.Single(_arbiter.Requests).Text);
        var payload = await EventAsync();
        Assert.Equal("Tuned", payload.GetProperty("outcome").GetString());
        Assert.Equal(118_125, payload.GetProperty("assignedKhz").GetInt32());
        Assert.Equal(124_850, payload.GetProperty("com1Khz").GetInt32());
    }

    [Fact]
    public async Task WithNoAssignment_OneLine_AndNothingIsTuned()
    {
        var feature = Feature();

        await feature.HandleAsync("set the correct frequency", "set the correct frequency");

        _tuner.Verify(t => t.TuneCom1Async(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(CorrectFrequencyVoiceFeature.NoAssignmentLine, Assert.Single(_arbiter.Requests).Text);
        Assert.Equal("no-assignment", (await EventAsync()).GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task ANamedStationThatAtcDidNotAssign_IsNotTuned()
    {
        Assign("Stockholm Ground", 121_705);
        var feature = Feature();

        await feature.HandleAsync("tune tower", "tune tower");

        _tuner.Verify(t => t.TuneCom1Async(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal("No Tower frequency is assigned, Captain. ATC assigned Stockholm Ground.", Assert.Single(_arbiter.Requests).Text);
        Assert.Equal("station-not-assigned", (await EventAsync()).GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData("tune approach", "Arlanda Arrival")]
    [InlineData("tune center", "Sweden Control")]
    [InlineData("tune delivery", "CLEARANCE")]
    public async Task ANamedStation_MatchesTheWordsAnAssignmentCarries(string heard, string station)
    {
        Assign(station, 126_650);
        await Feature().HandleAsync(heard, heard);

        _tuner.Verify(t => t.TuneCom1Async(126_650, CorrectFrequencyVoiceFeature.TuneReason, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WithNoTuner_ThePlainUnableLine()
    {
        Assign("GROUND", 118_125);
        await Feature(withTuner: false).HandleAsync("tune it", "tune it");

        Assert.Equal("Unable to tune COM one, Captain. The radio is yours.", Assert.Single(_arbiter.Requests).Text);
    }

    [Theory]
    [InlineData("gear up")]
    [InlineData("tune one one eight decimal one")]
    [InlineData("tune box one")]
    [InlineData("tune the ILS")]
    [InlineData("set the frequency")]
    [InlineData("tune ground one two one decimal seven")]
    public void OtherWords_AreNotClaimed(string heard)
    {
        Assign("GROUND", 118_125);
        Assert.False(Feature().TryHandle(heard));
        Assert.False(CorrectFrequencyVoiceFeature.IsRequest(CommandMatcher.Normalize(heard)));
    }

    [Theory]
    [InlineData("please tune ground", true)]
    [InlineData("tune it please", true)]
    [InlineData("could you set the correct frequency", true)]
    public void IsRequest_SeesTheWordsThroughCourtesyWords(string heard, bool expected)
        => Assert.Equal(expected, CorrectFrequencyVoiceFeature.IsRequest(CommandMatcher.Normalize(heard)));

    [Fact]
    public void FollowsTheSayIntentionsSwitch()
    {
        var feature = Feature();
        Assert.True(feature.Enabled);
        _options.Enabled = false;
        Assert.False(feature.Enabled);
    }
}
