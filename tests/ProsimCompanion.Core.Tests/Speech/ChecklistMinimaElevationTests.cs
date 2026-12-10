using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Abnormals;
using ProsimCompanion.Speech.Briefings;
using ProsimCompanion.Speech.Checklists;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// The Approach checklist's "Minimum" line hands the arrival runway elevation to the minima
/// capture (2026-12-10: it passed none, so the DA/MDA height check of the arrival briefing was
/// silent on this path).
/// </summary>
public sealed class ChecklistMinimaElevationTests
{
    private static readonly ChecklistItemDefinition MinimumLine = new()
    {
        Behavior = "captureMinima",
        Say = "Minimum",
        ConfirmCallout = "Minimum, set",
    };

    private readonly FakeRecognitionWindow _window = new();
    private readonly FakeArbiter _arbiter = new();
    private readonly Queue<string?> _heard = new();

    private async Task<(string[] Spoken, List<JsonElement> Captured)> RunMinimumLine(IArrivalRunwayElevation? elevation, params string?[] heard)
    {
        foreach (var utterance in heard)
        {
            _heard.Enqueue(utterance);
        }

        var dialogueMic = new Mock<IMicOwnership>();
        dialogueMic.Setup(m => m.Borrow(It.IsAny<string>())).Returns(Mock.Of<IDisposable>());
        dialogueMic.Setup(m => m.ListenAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(_heard.Count > 0 ? _heard.Dequeue() : null));

        var speech = SpeechTestSupport.SpeechMonitor(new SpeechOptions());
        var briefing = SpeechTestSupport.BriefingMonitor(new BriefingOptions { MinimaHeightCheckEnabled = true });
        var dataRefs = Mock.Of<IProsimDataRefs>();
        var eventLog = SpeechTestSupport.TempEventLog();
        var mic = new MicOwnership(_window, NullLogger<MicOwnership>.Instance);

        using var checklists = new ChecklistService(
            dataRefs, SpeechTestSupport.ChecklistMonitor(new ChecklistOptions()), NullLogger<ChecklistService>.Instance);
        using var router = new UtteranceRouter(
            new UtteranceInterpreter(speech),
            checklists,
            new FailureMonitor(_arbiter, dataRefs, new FakePhaseSource(), eventLog, NullLogger<FailureMonitor>.Instance),
            new VoiceFeatureRoster([]),
            _window,
            mic,
            _arbiter,
            SpeechTestSupport.PhraseBank(),
            SpeechTestSupport.Persona(),
            new LlmHealthStore(),
            NullLogger<UtteranceRouter>.Instance);
        using var engine = new SpokenChecklistEngine(
            speech,
            _arbiter,
            _window,
            mic,
            router,
            checklists,
            dataRefs,
            new ControlMonitor(dataRefs, NullLogger<ControlMonitor>.Instance),
            new ControlSweepService(dataRefs, NullLogger<ControlSweepService>.Instance),
            new SpeechStatusStore(),
            eventLog,
            NullLogger<SpokenChecklistEngine>.Instance,
            new MinimaCaptureDialogue(
                briefing, dialogueMic.Object, new ArrivalMinimaStore(), _arbiter, eventLog,
                NullLogger<MinimaCaptureDialogue>.Instance),
            SpeechTestSupport.PhraseBank(),
            SpeechTestSupport.Persona(),
            new ProsimCompanion.Speech.Commands.SpokenTokenSource(
                dataRefs, briefing, NullLogger<ProsimCompanion.Speech.Commands.SpokenTokenSource>.Instance),
            runwayElevation: elevation);

        Assert.True(await engine.RunCaptureMinimaAsync(MinimumLine, CancellationToken.None));

        await eventLog.DisposeAsync();
        var captured = File.ReadAllLines(eventLog.Path)
            .Select(l => JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "minima.captured")
            .Select(e => e.GetProperty("payload"))
            .ToList();
        return ([.. _arbiter.Requests.Select(r => r.Text)], captured);
    }

    [Fact]
    public async Task MinimumLine_WithTheRunwayElevation_AsksTheHeightQuestion()
    {
        var elevation = new Mock<IArrivalRunwayElevation>();
        elevation.Setup(e => e.ForMinimaCheckFt()).Returns(163);

        var (spoken, captured) = await RunMinimumLine(
            elevation.Object, "decision altitude two six three", "confirmed", "confirmed");

        Assert.Contains(spoken, s => s.Contains("that is one zero zero feet above the runway", StringComparison.Ordinal));
        var payload = Assert.Single(captured);
        Assert.Equal(163, payload.GetProperty("runwayElevationFt").GetDouble());
        Assert.True(payload.GetProperty("heightCheck").GetBoolean());
    }

    [Fact]
    public async Task MinimumLine_WithNoElevationSource_RunsAsBefore()
    {
        var (spoken, captured) = await RunMinimumLine(null, "decision altitude two six three", "confirmed");

        Assert.DoesNotContain(spoken, s => s.Contains("above the runway", StringComparison.Ordinal));
        Assert.False(Assert.Single(captured).TryGetProperty("runwayElevationFt", out _));
    }
}
