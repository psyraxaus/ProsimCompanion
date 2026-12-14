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

    public QuestionHearingNoteTests()
    {
        _deice = new DeiceRequestStore(_signals);
        _note = new QuestionHearingNote(_status, SpeechTestSupport.SpeechMonitor(_speech), SpeechTestSupport.TempEventLog());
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

    [Fact]
    public async Task ListeningPaused_TheLineComesRightAfterTheQuestion()
    {
        Paused(true);

        var spoken = await AskDeiceAsync(_note);

        Assert.Equal("Captain, conditions call for de-icing. Request it?", spoken[0]);
        Assert.Equal("Listening is paused.", spoken[1]);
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
        Assert.Equal(QuestionHearingNote.PausedLine, _note.Take("com1TuneOffer")); // paused too: say that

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
        Paused(true);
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
        Assert.Equal("Listening is paused.", io.Spoken[confirm + 1]);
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
