using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Cabin;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>The purser's cruise query dialogue (2026-10-09): mic borrowed, chime step first,
/// the question in the purser voice, the reply window, the matching acknowledgement — and a
/// busy mic that rings nothing and hands the latch back.</summary>
public sealed class CabinCruiseQueryDialogueTests
{
    private readonly FakeArbiter _arbiter = new();
    private readonly FakePhaseSource _phases = new();
    private readonly Mock<IMicOwnership> _mic = new();
    private readonly CabinOptions _options = new() { CruiseQuery = true, CruiseQueryWindowSeconds = 20 };
    private readonly List<IReadOnlyList<string>> _grammars = [];
    private int _rings;
    private readonly ProsimCompanion.Core.Tests.TechLog.TestTimeProvider _time = new();
    private ProsimCompanion.Core.EventLog.JsonlEventLog? _log;

    public CabinCruiseQueryDialogueTests()
    {
        _phases.SetPhase(FlightPhase.Cruise);
        _mic.Setup(m => m.Borrow(It.IsAny<string>())).Returns(Mock.Of<IDisposable>());
    }

    private void Hears(string? reply)
        => _mic.Setup(m => m.ListenAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<string>, TimeSpan, CancellationToken>((g, _, _) => _grammars.Add(g))
            .ReturnsAsync(reply);

    private CabinCruiseQueryDialogue Dialogue(bool? freeForm = true)
    {
        var monitor = new Mock<IOptionsMonitor<CabinOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(() => _options);
        IRecognitionWindow? window = null;
        if (freeForm is { } capable)
        {
            var w = new Mock<IRecognitionWindow>();
            w.SetupGet(x => x.FreeFormCapable).Returns(capable);
            window = w.Object;
        }

        _log = SpeechTestSupport.TempEventLog();
        return new CabinCruiseQueryDialogue(
            _mic.Object, _arbiter, monitor.Object, _phases, _log,
            NullLogger<CabinCruiseQueryDialogue>.Instance, window, time: _time);
    }

    private Task Ring(CancellationToken _)
    {
        _rings++;
        return Task.CompletedTask;
    }

    [Fact]
    public async Task EtaReply_GetsTheTimeAcknowledgement_InThePurserVoice()
    {
        Hears("about forty minutes, should be smooth");
        var result = await Dialogue().RunAsync(Ring, CancellationToken.None);

        Assert.Equal(CruiseQueryOutcome.Replied, result.Outcome);
        Assert.Equal(CruiseReplyKind.Both, result.Kind);
        Assert.Equal(1, _rings);
        Assert.Equal([_options.CruiseQueryText, _options.CruiseQueryEtaAckText], _arbiter.Requests.Select(r => r.Text));
        Assert.All(_arbiter.Requests, r => Assert.Equal(SpeechRole.Purser, r.Role));
        Assert.All(_arbiter.Requests, r => Assert.Equal(CabinCruiseQueryDialogue.Tag, r.Tag));
        // Free-form window with the LAN transcriber: an empty grammar, the raw sentence.
        Assert.Empty(Assert.Single(_grammars));
    }

    [Fact]
    public async Task Silence_GetsTheCheckBackLaterLine()
    {
        Hears(null);
        var result = await Dialogue().RunAsync(Ring, CancellationToken.None);

        Assert.Equal(CruiseQueryOutcome.NoReply, result.Outcome);
        Assert.Equal(_options.CruiseQueryNoReplyText, _arbiter.Requests[^1].Text);
    }

    [Fact]
    public async Task RideReply_GetsTheRideAcknowledgement()
    {
        Hears("expect some light chop over the mountains");
        var result = await Dialogue().RunAsync(Ring, CancellationToken.None);

        Assert.Equal(CruiseReplyKind.Ride, result.Kind);
        Assert.Equal(_options.CruiseQueryRideAckText, _arbiter.Requests[^1].Text);
    }

    [Fact]
    public async Task OfflineEngine_ListensWithTheClosedGrammar()
    {
        Hears("on time");
        await Dialogue(freeForm: false).RunAsync(Ring, CancellationToken.None);

        Assert.Equal(CabinCruiseQueryCore.OfflineGrammar, Assert.Single(_grammars));
    }

    [Fact]
    public async Task BusyMic_RingsNothing_SaysNothing()
    {
        _mic.Setup(m => m.Borrow(It.IsAny<string>())).Throws(new InvalidOperationException("borrowed"));
        var result = await Dialogue().RunAsync(Ring, CancellationToken.None);

        Assert.Equal(CruiseQueryOutcome.MicBusy, result.Outcome);
        Assert.Equal(0, _rings);
        Assert.Empty(_arbiter.Requests);
    }

    // ---- 2026-12-15 01:50:50Z: the query expired behind the arrival briefing (01:51:42Z),
    // the 20 s window opened all the same, and "We are on time for arrival. Thank you,
    // Kevin." at 01:51:53Z was taken as the answer to a question nobody had heard ----

    [Theory]
    [InlineData(SpeechOutcome.Expired)]
    [InlineData(SpeechOutcome.Dropped)]
    [InlineData(SpeechOutcome.Suppressed)]
    public async Task AQuestionThatWasNotSpoken_OpensNoWindow_NoAcknowledgement_NoLateWindow(SpeechOutcome outcome)
    {
        Hears("We are on time for arrival. Thank you, Kevin.");
        _arbiter.Outcome = _ => outcome;
        var dialogue = Dialogue();

        var result = await dialogue.RunAsync(Ring, CancellationToken.None);

        Assert.Equal(CruiseQueryOutcome.NotSpoken, result.Outcome);
        Assert.Null(result.Heard);
        _mic.Verify(m => m.ListenAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Single(_arbiter.Requests); // the question only: no acknowledgement
        Assert.False(dialogue.TryTakeLateAnswer("on time, smooth ahead"));

        await _log!.DisposeAsync();
        var events = File.ReadAllLines(_log.Path).Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement).ToList();
        var unspoken = Assert.Single(events, e => e.GetProperty("type").GetString() == CabinCruiseQueryDialogue.UnspokenEvent);
        Assert.Equal(outcome.ToString(), unspoken.GetProperty("payload").GetProperty("outcome").GetString());
        Assert.DoesNotContain(events, e => e.GetProperty("type").GetString() == CabinCruiseQueryDialogue.ReplyEvent);
    }

    [Fact]
    public async Task TheQuestionIsOnlyValidInTheCruise()
    {
        Hears("on time");
        await Dialogue().RunAsync(Ring, CancellationToken.None);

        var question = _arbiter.Requests[0];
        Assert.True(question.IsStillValid!());
        _phases.SetPhase(FlightPhase.Descent);
        Assert.False(question.IsStillValid!());
    }

    // ---- LGTS-EFHK 2026-12-12 on rc.16: query 01:53:52Z, window 20 s, 01:54:17Z silence ->
    // "No worries, we'll check back later."; 01:55:02Z "Arrival." and 01:55:03Z "On time,
    // smooth ahead." were voice.unmatched -> "Repeat please." / "Didn't catch that." ----

    private async Task<CabinCruiseQueryDialogue> AfterASilentWindow(bool lateAnswers = true)
    {
        _options.CruiseQueryLateAnswer = lateAnswers;
        Hears(null);
        var dialogue = Dialogue();
        Assert.Equal(CruiseQueryOutcome.NoReply, (await dialogue.RunAsync(Ring, CancellationToken.None)).Outcome);
        _arbiter.Requests.Clear();
        return dialogue;
    }

    private async Task<List<System.Text.Json.JsonElement>> LateReplies()
    {
        await _log!.DisposeAsync();
        return File.ReadAllLines(_log.Path)
            .Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("type").GetString() == CabinCruiseQueryDialogue.ReplyEvent
                && e.GetProperty("payload").TryGetProperty("late", out _))
            .Select(e => e.GetProperty("payload"))
            .ToList();
    }

    [Fact]
    public async Task TheFlightsLateAnswer_IsTakenAsTheCabinAnswer_AndAcknowledgedOnce()
    {
        var dialogue = await AfterASilentWindow();

        _time.Now += TimeSpan.FromSeconds(45);
        Assert.True(dialogue.TryTakeLateAnswer("Arrival."));
        _time.Now += TimeSpan.FromSeconds(1);
        Assert.True(dialogue.TryTakeLateAnswer("On time, smooth ahead."));   // the rest of the answer: absorbed

        var ack = Assert.Single(_arbiter.Requests);
        Assert.Equal(_options.CruiseQueryEtaAckText, ack.Text);
        Assert.Equal(SpeechRole.Purser, ack.Role);
        var late = await LateReplies();
        Assert.Equal(["eta", "eta+ride"], late.Select(p => p.GetProperty("kind").GetString()));
        Assert.Equal(45000, late[0].GetProperty("afterWindowMs").GetInt32());
        Assert.Equal("", late[1].GetProperty("ack").GetString());
    }

    [Theory]
    [InlineData("On time, smooth ahead.", true)]
    [InlineData("About forty minutes.", true)]
    [InlineData("Light chop for the next ten minutes.", true)]
    [InlineData("Copied, thank you.", false)]          // generic: not what the reply parser reads as an answer
    [InlineData("Gear down.", false)]
    [InlineData("Before start checklist.", false)]
    [InlineData("", false)]
    public async Task OnlyAnAnswerAboutTheTimeOrTheRide_IsALateAnswer(string heard, bool taken)
    {
        var dialogue = await AfterASilentWindow();
        _time.Now += TimeSpan.FromSeconds(30);

        Assert.Equal(taken, dialogue.TryTakeLateAnswer(heard));
        Assert.Equal(taken ? 1 : 0, _arbiter.Requests.Count);
    }

    [Fact]
    public async Task TheLateWindow_IsTwoMinutes()
    {
        var dialogue = await AfterASilentWindow();

        _time.Now += CabinCruiseQueryDialogue.LateAnswerWindow + TimeSpan.FromSeconds(1);
        Assert.False(dialogue.TryTakeLateAnswer("On time, smooth ahead."));
        Assert.Empty(_arbiter.Requests);

        var inTime = await AfterASilentWindow();
        _time.Now += CabinCruiseQueryDialogue.LateAnswerWindow;
        Assert.True(inTime.TryTakeLateAnswer("On time, smooth ahead."));
    }

    [Fact]
    public async Task WithTheOptionOff_ALateAnswerIsNotTaken_AsBefore()
    {
        Assert.False(new CabinOptions().CruiseQueryLateAnswer);
        var dialogue = await AfterASilentWindow(lateAnswers: false);
        _time.Now += TimeSpan.FromSeconds(45);

        Assert.False(dialogue.TryTakeLateAnswer("On time, smooth ahead."));
        Assert.Empty(_arbiter.Requests);
    }

    [Fact]
    public async Task AnAnswerInTheWindow_OrNoQueryAtAll_OpensNoLateWindow()
    {
        _options.CruiseQueryLateAnswer = true;
        Assert.False(Dialogue().TryTakeLateAnswer("On time, smooth ahead."));   // no query yet

        Hears("on time");
        var dialogue = Dialogue();
        await dialogue.RunAsync(Ring, CancellationToken.None);
        _arbiter.Requests.Clear();
        _time.Now += TimeSpan.FromSeconds(30);

        Assert.False(dialogue.TryTakeLateAnswer("Smooth ahead."));
        Assert.Empty(_arbiter.Requests);
    }

    // ---- rc.22, EE (finding E11 of the flight of 2026-12-22): the chime rang at 00:58:20Z,
    // the question waited behind a briefing and expired at 00:59:46Z - a chime with no call ----

    private readonly ProsimCompanion.Core.State.SpeechStatusStore _speech = new();

    private CabinCruiseQueryDialogue DialogueWithSpeech(TimeSpan quietWait)
    {
        var monitor = new Mock<IOptionsMonitor<CabinOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(() => _options);
        _log = SpeechTestSupport.TempEventLog();
        return new CabinCruiseQueryDialogue(
            _mic.Object, _arbiter, monitor.Object, _phases, _log,
            NullLogger<CabinCruiseQueryDialogue>.Instance, time: _time, speech: _speech)
        {
            QuietWait = quietWait,
        };
    }

    private async Task<List<System.Text.Json.JsonElement>> Events()
    {
        await _log!.DisposeAsync();
        return [.. File.ReadAllLines(_log.Path).Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement)];
    }

    [Theory]
    [InlineData("Arrival briefing, part 3.", 0)] // a line is spoken
    [InlineData(null, 2)]                         // lines wait in the queue
    public async Task WhileSpeechIsBusy_ThereIsNoChime_NoQuestion_AndTheCallerTriesAgain(string? nowPlaying, int queueDepth)
    {
        _speech.Update(s => s with { NowPlaying = nowPlaying, QueueDepth = queueDepth });
        var dialogue = DialogueWithSpeech(TimeSpan.FromMilliseconds(300));

        var result = await dialogue.RunAsync(Ring, CancellationToken.None);

        Assert.Equal(CruiseQueryOutcome.MicBusy, result.Outcome); // the service opens the query again
        Assert.Equal(0, _rings);
        Assert.Empty(_arbiter.Requests);
        var events = await Events();
        var deferred = Assert.Single(events, e => e.GetProperty("type").GetString() == CabinCruiseQueryDialogue.DeferredEvent);
        Assert.Equal("speech-busy", deferred.GetProperty("payload").GetProperty("reason").GetString());
        Assert.DoesNotContain(events, e => e.GetProperty("type").GetString() == CabinCruiseQueryDialogue.QueryEvent);
    }

    [Fact]
    public async Task TheChimeWaits_UntilTheRunningLineEnds_ThenTheQuestionFollows()
    {
        Hears("on time");
        _speech.Update(s => s with { NowPlaying = "Arrival briefing, part 3." });
        var dialogue = DialogueWithSpeech(TimeSpan.FromSeconds(20));

        var run = dialogue.RunAsync(Ring, CancellationToken.None);
        await Task.Delay(400);
        Assert.Equal(0, _rings); // not into the briefing
        Assert.Empty(_arbiter.Requests);

        _speech.Update(s => s with { NowPlaying = null });
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(CruiseQueryOutcome.Replied, result.Outcome);
        Assert.Equal(1, _rings);
        Assert.Equal(_options.CruiseQueryText, _arbiter.Requests[0].Text);
    }

    [Fact]
    public async Task WithQuietSpeech_TheCallIsAsBefore()
    {
        Hears("on time");
        var dialogue = DialogueWithSpeech(TimeSpan.FromSeconds(20));

        var result = await dialogue.RunAsync(Ring, CancellationToken.None);

        Assert.Equal(CruiseQueryOutcome.Replied, result.Outcome);
        Assert.Equal(1, _rings);
    }

    [Fact]
    public async Task TheQuestionAfterTheChime_HasNoShelfLife_SoAChimeAndAnExpiredQuestionNeverComeTogether()
    {
        Hears("on time");
        var dialogue = DialogueWithSpeech(TimeSpan.FromSeconds(20));

        await dialogue.RunAsync(Ring, CancellationToken.None);

        // The arbiter expires a line only by its Ttl: with none, the question of a chime that
        // rang can not end as "Expired". The descent still drops it (IsStillValid).
        var question = _arbiter.Requests[0];
        Assert.Equal(CabinCruiseQueryDialogue.Tag, question.Tag);
        Assert.Null(question.Ttl);
        Assert.NotNull(question.IsStillValid);
    }
}
