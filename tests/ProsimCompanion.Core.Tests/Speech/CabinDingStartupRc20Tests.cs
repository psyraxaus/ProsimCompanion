using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.TechLog;
using ProsimCompanion.Speech.Cabin;
using ProsimCompanion.Speech.Playback;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>rc.20, CI. 2026-12-19: with ProSim's own cabin chime on, the start ding fell back
/// to the synthesized chime at each of three app starts, with a warning and a stack trace
/// ("ProSim is not connected"): the ding rang 80 ms after "Connecting to ProSim".</summary>
public sealed class CabinDingStartupRc20Tests
{
    private readonly CabinOptions _options = new() { DingOnStartup = true, DingOnFinal = true, UseProsimChime = true };
    private readonly FakeDataRefs _dataRefs = new();
    private readonly Mock<ISpeechPlayback> _playback = new();
    private readonly LoadsheetStore _loadsheets = new();
    private readonly ConnectionStatusStore _connections = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly Mock<ILogger<CabinChime>> _chimeLog = new();
    private int _polls;

    public CabinDingStartupRc20Tests()
        => _playback.Setup(p => p.PlayChimeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>())).Returns(Task.CompletedTask);

    private int Presses => _dataRefs.Writes.Count(w => w.Name == ProsimDataRefNames.OhCallsFwd && Equals(w.Value, "press"));

    private int Synths => _playback.Invocations.Count(i => i.Method.Name == nameof(ISpeechPlayback.PlayChimeAsync));

    private int Logged(LogLevel level)
        => _chimeLog.Invocations.Count(i => i.Method.Name == nameof(ILogger.Log) && (LogLevel)i.Arguments[0] == level);

    /// <param name="connectAtPoll">The poll of the start ding at which ProSim connects; 0 = never.</param>
    private (CabinDingService Service, CabinChime Chime) Create(int connectAtPoll)
    {
        var chime = new CabinChime(
            OptionsSupport.Monitor(_options), _playback.Object, _dataRefs, _eventLog, _chimeLog.Object, connections: _connections)
        {
            Delay = (_, _) => Task.CompletedTask,
        };
        var service = new CabinDingService(_loadsheets, _playback.Object, OptionsSupport.Monitor(_options), NullLogger<CabinDingService>.Instance, chime)
        {
            Delay = (_, _) =>
            {
                if (++_polls == connectAtPoll)
                {
                    _connections.Set(Subsystems.Prosim, ConnectionState.Connected);
                }

                return Task.CompletedTask;
            },
        };
        return (service, chime);
    }

    private async Task<string[]> EventsAsync(CabinChime chime)
    {
        await chime.LastSample;
        var path = _eventLog.Path;
        await _eventLog.DisposeAsync();
        return [.. File.ReadAllLines(path).Where(l => l.Contains("\"type\":\"cabin.chime\"", StringComparison.Ordinal))];
    }

    [Fact]
    public async Task TheStartDing_WaitsForProSim_AndThenPressesTheCallsButton()
    {
        _connections.Set(Subsystems.Prosim, ConnectionState.Connecting);
        var (service, chime) = Create(connectAtPoll: 7);
        using var _ = chime;
        using var __ = service;

        await service.StartAsync(CancellationToken.None);
        await service.LastPlay;

        Assert.Equal(7, _polls);                     // 3.5 s of the 60
        Assert.Equal(1, Presses);
        Assert.Equal(0, Synths);
        Assert.Equal(0, Logged(LogLevel.Warning));
        var line = Assert.Single(await EventsAsync(chime));
        Assert.Contains("\"source\":\"prosim\"", line, StringComparison.Ordinal);
        Assert.Contains("\"reason\":\"cabin ding: startup\"", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProSimStaysAway_AfterSixtySecondsTheSynthChimePlays_WithInfoAndNoWarning()
    {
        var (service, chime) = Create(connectAtPoll: 0);
        using var _ = chime;
        using var __ = service;

        await service.StartAsync(CancellationToken.None);
        await service.LastPlay;

        Assert.Equal(120, _polls);                   // 120 polls of 500 ms = 60 s
        Assert.Equal(0, Presses);                    // no press that can only fail
        Assert.Equal(1, Synths);
        Assert.Equal(0, Logged(LogLevel.Warning));
        Assert.Equal(1, Logged(LogLevel.Information));
        Assert.DoesNotContain(_chimeLog.Invocations, i => i.Arguments[3] is Exception);   // no stack trace
        var line = Assert.Single(await EventsAsync(chime));
        Assert.Contains("\"source\":\"synth\"", line, StringComparison.Ordinal);
        Assert.Contains("\"fallback\":true", line, StringComparison.Ordinal);
        Assert.Contains("\"fallbackReason\":\"prosim-not-connected\"", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProSimAlreadyConnected_TheStartDingDoesNotWait()
    {
        _connections.Set(Subsystems.Prosim, ConnectionState.Connected);
        var (service, chime) = Create(connectAtPoll: 0);
        using var _ = chime;
        using var __ = service;

        await service.StartAsync(CancellationToken.None);
        await service.LastPlay;

        Assert.Equal(0, _polls);
        Assert.Equal(1, Presses);
    }

    [Fact]
    public async Task OptionOff_TheStartDingDoesNotWaitForProSim()
    {
        _options.UseProsimChime = false;
        var (service, chime) = Create(connectAtPoll: 0);
        using var _ = chime;
        using var __ = service;

        await service.StartAsync(CancellationToken.None);
        await service.LastPlay;

        Assert.Equal(0, _polls);
        Assert.Equal(1, Synths);
        var line = Assert.Single(await EventsAsync(chime));
        Assert.Contains("\"fallback\":false", line, StringComparison.Ordinal);
        Assert.DoesNotContain("fallbackReason", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheFinalLoadsheetDing_NeverWaits_ItFallsBackAtOnce_WithOneInfoLineForTheEpisode()
    {
        _options.DingOnStartup = false;
        var (service, chime) = Create(connectAtPoll: 0);
        using var _ = chime;
        using var __ = service;
        await service.StartAsync(CancellationToken.None);

        _loadsheets.Update(s => s with { Final = s.Final with { Status = LoadsheetSlotStatus.Sent } });
        await service.LastPlay;
        await chime.RingAsync("cabin call", CancellationToken.None);

        Assert.Equal(0, _polls);
        Assert.Equal(2, Synths);                     // no chime is lost
        Assert.Equal(1, Logged(LogLevel.Information));
        Assert.Equal(0, Logged(LogLevel.Warning));
    }

    [Fact]
    public async Task APressThatFails_WithProSimConnected_KeepsTheWarning()
    {
        _connections.Set(Subsystems.Prosim, ConnectionState.Connected);
        var dataRefs = new Mock<IProsimDataRefs> { DefaultValue = DefaultValue.Mock };
        dataRefs.Setup(d => d.PressMomentaryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("the write was refused"));
        using var chime = new CabinChime(
            OptionsSupport.Monitor(_options), _playback.Object, dataRefs.Object, _eventLog, _chimeLog.Object, connections: _connections)
        {
            Delay = (_, _) => Task.CompletedTask,
        };

        await chime.RingAsync("cabin call", CancellationToken.None);

        Assert.Equal(1, Logged(LogLevel.Warning));
        var line = Assert.Single(await EventsAsync(chime));
        Assert.Contains("\"fallbackReason\":\"press-failed\"", line, StringComparison.Ordinal);
    }
}
