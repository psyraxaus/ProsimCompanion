using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Tests.TechLog;
using ProsimCompanion.Speech.Cabin;
using ProsimCompanion.Speech.Playback;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>The application-start and final-loadsheet dings go through the cabin-chime seam
/// (2026-12-19): the synthesized chime with the option off, the CALLS press with it on.</summary>
public sealed class CabinDingChimeTests
{
    private readonly CabinOptions _options = new() { DingOnStartup = true, DingOnFinal = true };
    private readonly FakeDataRefs _dataRefs = new();
    private readonly Mock<ISpeechPlayback> _playback = new();
    private readonly LoadsheetStore _loadsheets = new();

    public CabinDingChimeTests()
        => _playback.Setup(p => p.PlayChimeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>())).Returns(Task.CompletedTask);

    private int Presses => _dataRefs.Writes.Count(w => w.Name == ProsimDataRefNames.OhCallsFwd && Equals(w.Value, "press"));

    private int Synths => _playback.Invocations.Count(i => i.Method.Name == nameof(ISpeechPlayback.PlayChimeAsync));

    private static void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }
    }

    private (CabinDingService Service, CabinChime Chime) Create()
    {
        var chime = new CabinChime(OptionsSupport.Monitor(_options), _playback.Object, _dataRefs, SpeechTestSupport.TempEventLog(), NullLogger<CabinChime>.Instance)
        {
            Delay = (_, _) => Task.CompletedTask,
        };
        return (new CabinDingService(_loadsheets, _playback.Object, OptionsSupport.Monitor(_options), NullLogger<CabinDingService>.Instance, chime), chime);
    }

    [Fact]
    public async Task OptionOff_TheStartDing_AndTheFinalLoadsheetDing_AreTheSynthChime()
    {
        var (service, chime) = Create();
        using var _ = chime;
        using var __ = service;

        await service.StartAsync(CancellationToken.None);
        WaitFor(() => Synths == 1);
        _loadsheets.Update(s => s with { Final = s.Final with { Status = LoadsheetSlotStatus.Sent } });
        WaitFor(() => Synths == 2);

        _playback.Verify(p => p.PlayChimeAsync("cabin", It.IsAny<CancellationToken>(), "cabin ding: startup"), Times.Once);
        _playback.Verify(p => p.PlayChimeAsync("cabin", It.IsAny<CancellationToken>(), "cabin ding: final loadsheet"), Times.Once);
        Assert.Equal(0, Presses);
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task OptionOn_TheTwoDings_PressTheCallsButton_AndThereIsNoSynthChime()
    {
        _options.UseProsimChime = true;
        var (service, chime) = Create();
        using var _ = chime;
        using var __ = service;

        await service.StartAsync(CancellationToken.None);
        WaitFor(() => Presses == 1);
        _loadsheets.Update(s => s with { Final = s.Final with { Status = LoadsheetSlotStatus.Sent } });
        WaitFor(() => Presses == 2);

        Assert.Equal(2, Presses);
        Assert.Equal(0, Synths);
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task WithNoSeam_TheDingIsTheSynthChime_AsBefore()
    {
        using var service = new CabinDingService(_loadsheets, _playback.Object, OptionsSupport.Monitor(_options), NullLogger<CabinDingService>.Instance);

        await service.StartAsync(CancellationToken.None);
        WaitFor(() => Synths == 1);

        _playback.Verify(p => p.PlayChimeAsync("cabin", It.IsAny<CancellationToken>(), "cabin ding: startup"), Times.Once);
        await service.StopAsync(CancellationToken.None);
    }
}
