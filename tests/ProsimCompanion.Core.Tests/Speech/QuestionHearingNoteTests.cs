using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.TechLog;
using ProsimCompanion.Core.Tests.TechLog;
using ProsimCompanion.Speech.Gsx;
using ProsimCompanion.Speech.Recognition;
using ProsimCompanion.Speech.TechLog;
using ProsimCompanion.Web.Components;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// Commit AZ (rc.19, 2026-12-15): a question while the FO cannot hear the answer. 2026-12-14:
/// the de-icing question at 20:51:39Z with listening paused since 20:40:39Z; the walkaround
/// "Confirm?" one second after a pause at 00:45:37Z.
/// </summary>
public sealed class QuestionHearingNoteTests : IDisposable
{
    private readonly SpeechOptions _speech = new() { QuestionHearingNote = true };
    private readonly SpeechStatusStore _status = new();
    private readonly GroundOpsSignals _signals = new();
    private readonly DeiceRequestStore _deice;
    private readonly FakeArbiter _arbiter = new();
    private readonly QuestionHearingNote _note;

    /// <summary>The 20 s wait of the late paused line: the test ends it by hand.</summary>
    private readonly TaskCompletionSource _wait = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _eventDir = Directory.CreateTempSubdirectory("pc-hearing-events-").FullName;
    private readonly ProsimCompanion.Core.EventLog.JsonlEventLog _events;

    public QuestionHearingNoteTests()
    {
        _deice = new DeiceRequestStore(_signals);
        _events = new ProsimCompanion.Core.EventLog.JsonlEventLog(
            _eventDir, NullLogger<ProsimCompanion.Core.EventLog.JsonlEventLog>.Instance);
        _note = new QuestionHearingNote(_status, SpeechTestSupport.SpeechMonitor(_speech), _events, _arbiter)
        {
            Delay = (_, ct) => _wait.Task.WaitAsync(ct),
        };
    }

    private async Task<List<System.Text.Json.JsonElement>> UnheardEventsAsync()
    {
        await _events.DisposeAsync();
        return [.. Directory.GetFiles(_eventDir, "*.jsonl").SelectMany(File.ReadAllLines)
            .Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "voice.question-unheard")
            .Select(e => e.GetProperty("payload"))];
    }

    public void Dispose()
    {
        _note.Dispose();
        _deice.Dispose();
    }

    private void Paused(bool paused) => _status.Update(s => s with { ListeningPaused = paused });

    private void NoInput(bool noInput) => _status.Update(s => s with { MicNoInput = noInput });

    private CaptainsQuestionDialogue Dialogue(QuestionHearingNote? note)
    {
        var mic = new Mock<IMicOwnership>();
        mic.Setup(m => m.Borrow(It.IsAny<string>())).Returns(Mock.Of<IDisposable>());
        mic.Setup(m => m.ListenAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        var options = new Mock<IOptionsMonitor<GsxOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new GsxOptions());
        return new CaptainsQuestionDialogue(
            [_deice], [DeiceQuestionPhrases.Table], mic.Object, _arbiter, options.Object, SpeechTestSupport.TempEventLog(),
            NullLogger<CaptainsQuestionDialogue>.Instance, hearingNote: note);
    }

    private async Task<List<string>> AskDeiceAsync(QuestionHearingNote? note)
    {
        _deice.Publish(DeicePolicyVerdict.Ask, "cold", -12, "snow", "EFRO", "Captain, conditions call for de-icing. Request it?");
        using var dialogue = Dialogue(note);
        await dialogue.RunAsync(_deice.Snapshot().Question!);
        return [.. _arbiter.Requests.Select(r => r.Text)];
    }

    [Fact]
    public void OptionDefaultsOff()
        => Assert.False(new SpeechOptions().QuestionHearingNote);

    [Fact]
    public async Task Normal_NothingIsAdded()
    {
        var spoken = await AskDeiceAsync(_note);

        Assert.Equal("Captain, conditions call for de-icing. Request it?", spoken[0]);
        Assert.DoesNotContain(QuestionHearingNote.PausedLine, spoken);
        Assert.DoesNotContain(QuestionHearingNote.NoInputLine, spoken);
    }

    // ---- 2026-12-19: the paused line is late, for a captain who uses the toggle as PTT ----

    [Fact]
    public async Task ListeningPaused_NoLineWithTheQuestion()
    {
        Paused(true);

        var spoken = await AskDeiceAsync(_note);

        Assert.Equal("Captain, conditions call for de-icing. Request it?", spoken[0]);
        Assert.DoesNotContain(QuestionHearingNote.PausedLine, spoken);
    }

    [Fact]
    public async Task ListeningPaused_For20Seconds_NoPress_TheLineIsSaidOnce()
    {
        Paused(true);

        Assert.Null(_note.Take("deice"));
        Assert.DoesNotContain(_arbiter.Requests, r => r.Text == QuestionHearingNote.PausedLine);
        _wait.SetResult();
        await _note.LastWait;

        var line = Assert.Single(_arbiter.Requests, r => r.Text == QuestionHearingNote.PausedLine);
        Assert.Equal(QuestionHearingNote.Tag, line.Tag);
        var events = await UnheardEventsAsync();
        Assert.Equal(2, events.Count);
        Assert.True(events[0].GetProperty("noteDeferred").GetBoolean());
        Assert.False(events[0].TryGetProperty("said", out _));
        Assert.True(events[1].GetProperty("delayed").GetBoolean());
        Assert.Equal("paused", events[1].GetProperty("reason").GetString());
        Assert.Equal(QuestionHearingNote.PausedLine, events[1].GetProperty("said").GetString());
        Assert.Equal(20_000, events[1].GetProperty("waitedMs").GetInt32());
    }

    [Fact]
    public async Task APressOfTheToggle_InsideThe20Seconds_NoLine()
    {
        Paused(true);
        Assert.Null(_note.Take("deice"));

        Paused(false); // the captain presses to answer
        Paused(true);  // and lets go
        _wait.SetResult();
        await _note.LastWait;

        Assert.DoesNotContain(_arbiter.Requests, r => r.Text == QuestionHearingNote.PausedLine);
    }

    [Fact]
    public async Task ASettledQuestion_NoLine_AndAnotherTopicDoesNotSettleIt()
    {
        Paused(true);
        Assert.Null(_note.Take("deice"));
        _note.Settle("briefingThreats"); // not this question
        _note.Settle("deice");
        _wait.SetResult();
        await _note.LastWait;

        Assert.DoesNotContain(_arbiter.Requests, r => r.Text == QuestionHearingNote.PausedLine);
    }

    [Fact]
    public async Task TheDialogueThatEnded_SettlesItsQuestion()
    {
        Paused(true);

        await AskDeiceAsync(_note); // two silent listens, then the dialogue gives the question back
        _wait.SetResult();
        await _note.LastWait;

        Assert.DoesNotContain(_arbiter.Requests, r => r.Text == QuestionHearingNote.PausedLine);
    }

    [Fact]
    public async Task EcamConfirm_AndMinimaConfirm_AskTheNote()
    {
        NoInput(true);
        var io = new ScriptedEcamIo();
        var core = new ProsimCompanion.Speech.Abnormals.EcamDialogueCore(io, SpeechTestSupport.TempEventLog(), hearingNote: _note.Take);

        await core.SayHearingNoteAsync(CancellationToken.None);

        Assert.Equal([QuestionHearingNote.NoInputLine], io.Spoken);
        Assert.Equal("ecam.confirm", ProsimCompanion.Speech.Abnormals.EcamDialogueCore.HearingTopic);
        Assert.Equal("minima.confirm", ProsimCompanion.Speech.Briefings.MinimaCaptureDialogue.HearingTopic);
    }

    private sealed class ScriptedEcamIo : ProsimCompanion.Speech.Abnormals.IEcamDialogueIo
    {
        public List<string> Spoken { get; } = [];

        public Task SpeakAsync(string text, CancellationToken cancellationToken)
        {
            Spoken.Add(text);
            return Task.CompletedTask;
        }

        public Task<string?> ListenAsync(IReadOnlyList<string> grammar, TimeSpan timeout, CancellationToken cancellationToken)
            => Task.FromResult<string?>(null);

        public bool? TryEvaluate(ProsimCompanion.Core.Checklists.VerifyCondition condition) => null;
    }

    [Fact]
    public async Task NoMicrophoneInput_TheMicrophoneLineComesInstead_AlsoWhenPaused()
    {
        Paused(true);
        NoInput(true);

        var spoken = await AskDeiceAsync(_note);

        Assert.Equal("I can't hear you — check the microphone.", spoken[1]);
        Assert.DoesNotContain(QuestionHearingNote.PausedLine, spoken.Take(2));
    }

    [Fact]
    public void NoMicrophoneInput_IsSaidOncePerEpisode()
    {
        NoInput(true);
        Assert.Equal(QuestionHearingNote.NoInputLine, _note.Take("deice"));
        Assert.Null(_note.Take("walkaroundRaise"));          // same episode, not paused: nothing more

        Paused(true);
        Assert.Null(_note.Take("com1TuneOffer")); // paused too: that line comes late (2026-12-19)

        // The input comes back and stops again: a new episode, a new line.
        Paused(false);
        NoInput(false);
        Assert.Null(_note.Take("deice"));
        NoInput(true);
        Assert.Equal(QuestionHearingNote.NoInputLine, _note.Take("deice"));
    }

    [Fact]
    public async Task OptionOff_NothingIsAdded()
    {
        _speech.QuestionHearingNote = false;
        Paused(true);
        NoInput(true);

        var spoken = await AskDeiceAsync(_note);

        Assert.DoesNotContain(QuestionHearingNote.PausedLine, spoken);
        Assert.DoesNotContain(QuestionHearingNote.NoInputLine, spoken);
    }

    [Fact]
    public async Task WithoutTheNoteService_TheDialogueIsAsBefore()
    {
        Paused(true);
        var spoken = await AskDeiceAsync(note: null);
        Assert.DoesNotContain(QuestionHearingNote.PausedLine, spoken);
    }

    [Fact]
    public async Task TechLogConfirm_GetsTheLineAfterConfirm()
    {
        NoInput(true);
        var dir = Directory.CreateTempSubdirectory("pc-hearing-note-").FullName;
        var eventLog = SpeechTestSupport.TempEventLog();
        using var techLog = new TechLogService(
            OptionsSupport.Monitor(new TechLogOptions { Path = Path.Combine(dir, "techlog.json") }), eventLog, new FakePhaseSource(),
            NullLogger<TechLogService>.Instance, new TestTimeProvider());
        techLog.Start();
        var io = new FakeDialogueIo();
        var core = new TechLogDialogueCore(techLog, io, eventLog, _note.Take);

        await core.RunPrefilledRaiseAsync("Right navigation light unserviceable", MelCategory.C, "walkaround", CancellationToken.None);

        var confirm = io.Spoken.FindIndex(s => s.EndsWith("Confirm?", StringComparison.Ordinal));
        Assert.True(confirm >= 0);
        Assert.Equal("I can't hear you — check the microphone.", io.Spoken[confirm + 1]);
    }

    [Theory]
    [InlineData(true, false, false, null)]
    [InlineData(true, true, false, "gsxSettings.captainsQuestions.listeningPaused")]
    [InlineData(true, false, true, "gsxSettings.captainsQuestions.noInput")]
    [InlineData(true, true, true, "gsxSettings.captainsQuestions.noInput")]
    [InlineData(false, true, true, null)]
    public void StatusBoardNote_FollowsTheSameRule(bool optionOn, bool paused, bool noInput, string? expected)
    {
        Paused(paused);
        NoInput(noInput);
        Assert.Equal(expected, CaptainsQuestionPresentation.HearingNoteId(optionOn, _status.Snapshot()));
    }
}
