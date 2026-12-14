using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Abnormals;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Briefings;
using ProsimCompanion.Speech.Checklists;
using ProsimCompanion.Speech.Gsx;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// The voice lock-out of 2026-12-12 (LGTS, FIN1898, rc.16 7b0320a3, session-20261211-225434),
/// through the real checklist engine, router and mic ownership. 10:06:20 Cockpit Preparation
/// "Gear Pins and Covers" done; 10:06:20.9 the wrong-frequency question borrowed the mic
/// between two items (window closed); 10:06:22.1 the checklist opened "Fuel Quantity"'s
/// window behind the borrow; 10:06:32 "Yes, please." answered the question; the release put
/// back "closed" - and recognition never listened again until the app was restarted.
/// </summary>
public sealed class VoiceLockoutTests : IAsyncDisposable
{
    private static readonly List<ChecklistDefinition> Definitions =
    [
        new()
        {
            Checklist = "Cockpit Preparation",
            Items =
            [
                new() { Behavior = "acknowledge", Say = "Gear Pins and Covers", AcceptedPhrases = ["removed"], ConfirmCallout = "Gear pins and covers, removed" },
                new() { Behavior = "acknowledge", Say = "Fuel Quantity", AcceptedPhrases = ["checked"], ConfirmCallout = "Fuel quantity, checked" },
            ],
        },
    ];

    /// <summary>An arbiter whose speech can be made to wait: the test holds the FO's next line
    /// to stand between two checklist items, as the live timing did.</summary>
    private sealed class GatedArbiter : ISpeechArbiter
    {
        private readonly object _gate = new();
        private string? _holdText;
        private TaskCompletionSource _hold = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Spoken { get; } = [];

        public event Action<SpeechArbiterEvent>? Observed
        {
            add { }
            remove { }
        }

        /// <summary>The next line with this text waits until <see cref="Release"/>.</summary>
        public void HoldAt(string text)
        {
            lock (_gate)
            {
                _holdText = text;
                _hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public bool Holding { get; private set; }

        public void Release()
        {
            lock (_gate)
            {
                _holdText = null;
                _hold.TrySetResult();
            }
        }

        public async Task<SpeechOutcome> EnqueueAsync(SpeechRequest request, CancellationToken cancellationToken = default)
        {
            Task? wait = null;
            lock (_gate)
            {
                if (_holdText is not null && request.Text.Contains(_holdText, StringComparison.Ordinal))
                {
                    wait = _hold.Task;
                    Holding = true;
                }
            }

            if (wait is not null)
            {
                await wait.WaitAsync(cancellationToken);
                Holding = false;
            }

            lock (Spoken)
            {
                Spoken.Add(request.Text);
            }

            return SpeechOutcome.Spoken;
        }

        public Task<SpeechOutcome> SpeakAsync(string text, SpeechPriority priority = SpeechPriority.Normal, CancellationToken cancellationToken = default)
            => EnqueueAsync(new SpeechRequest(text, priority), cancellationToken);
    }

    private readonly FakeRecognitionWindow _window = new();
    private readonly GatedArbiter _arbiter = new();
    private readonly JsonlEventLog _eventLog = SpeechTestSupport.TempEventLog();
    private readonly ChecklistService _checklists;
    private readonly MicOwnership _mic;
    private readonly UtteranceRouter _router;
    private readonly SpokenChecklistEngine _engine;
    private readonly ChecklistActivity _activity = new();
    private readonly SpeechStatusStore _status = new();
    private readonly Mock<IVoiceListeningControl> _listening = new();
    private readonly GroundOpsSignals _signals = new();
    private readonly DeiceRequestStore _deice;
    private readonly CaptainsQuestionDialogue _questions;
    private readonly VoiceWindowGuard _guard;

    public VoiceLockoutTests()
    {
        var speech = SpeechTestSupport.SpeechMonitor(new SpeechOptions());
        var briefing = SpeechTestSupport.BriefingMonitor(new BriefingOptions());
        var dataRefs = new Mock<IProsimDataRefs> { DefaultValue = DefaultValue.Mock }.Object;
        _mic = new MicOwnership(_window, NullLogger<MicOwnership>.Instance);

        _checklists = new ChecklistService(
            dataRefs, SpeechTestSupport.ChecklistMonitor(new ChecklistOptions()), NullLogger<ChecklistService>.Instance);
        _router = new UtteranceRouter(
            new UtteranceInterpreter(speech),
            _checklists,
            new FailureMonitor(_arbiter, dataRefs, new FakePhaseSource(), _eventLog, NullLogger<FailureMonitor>.Instance),
            new VoiceFeatureRoster([]),
            _window,
            _mic,
            _arbiter,
            SpeechTestSupport.PhraseBank(),
            SpeechTestSupport.Persona(),
            new LlmHealthStore(),
            NullLogger<UtteranceRouter>.Instance)
        {
            DefinitionSource = () => Definitions,
        };
        _engine = new SpokenChecklistEngine(
            speech,
            _arbiter,
            _window,
            _mic,
            _router,
            _checklists,
            dataRefs,
            new ControlMonitor(dataRefs, NullLogger<ControlMonitor>.Instance),
            new ControlSweepService(dataRefs, NullLogger<ControlSweepService>.Instance),
            new SpeechStatusStore(),
            _eventLog,
            NullLogger<SpokenChecklistEngine>.Instance,
            new MinimaCaptureDialogue(
                briefing, _mic, new ArrivalMinimaStore(), _arbiter, _eventLog,
                NullLogger<MinimaCaptureDialogue>.Instance),
            SpeechTestSupport.PhraseBank(),
            SpeechTestSupport.Persona(),
            new ProsimCompanion.Speech.Commands.SpokenTokenSource(
                dataRefs, briefing, NullLogger<ProsimCompanion.Speech.Commands.SpokenTokenSource>.Instance),
            activity: _activity);
        _engine.Start();

        _deice = new DeiceRequestStore(_signals);
        var gsx = new Mock<IOptionsMonitor<GsxOptions>>();
        gsx.SetupGet(o => o.CurrentValue).Returns(new GsxOptions { VoiceControlEnabled = true });
        _questions = new CaptainsQuestionDialogue(
            [_deice], [DeiceQuestionPhrases.Table], _mic, _arbiter, gsx.Object, _eventLog,
            NullLogger<CaptainsQuestionDialogue>.Instance, _activity)
        {
            Delay = (_, ct) => Task.Delay(5, ct),
        };
        _guard = new VoiceWindowGuard(
            _router, _window, _mic, _status, _eventLog, NullLogger<VoiceWindowGuard>.Instance, _listening.Object);
    }

    public async ValueTask DisposeAsync()
    {
        _arbiter.Release();
        _questions.Dispose();
        _guard.Dispose();
        _engine.Dispose();
        _checklists.Dispose();
        _deice.Dispose();
        await CloseLog();
    }

    private bool _logClosed;

    private async Task CloseLog()
    {
        if (!_logClosed)
        {
            _logClosed = true;
            await _eventLog.DisposeAsync();
        }
    }

    private async Task<List<JsonElement>> Events(string type)
    {
        await CloseLog();
        return [.. File.ReadAllLines(_eventLog.Path)
            .Select(l => JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("type").GetString() == type)
            .Select(e => e.GetProperty("payload"))];
    }

    private const string DeicePrompt = "Captain, conditions call for de-icing — OAT -2, snow. Request it?";

    private CaptainsQuestion AskDeice()
    {
        _deice.Publish(DeicePolicyVerdict.Ask, "snow", -2, "snow", "LGTS", DeicePrompt);
        return _deice.Snapshot().Question!;
    }

    private int TimesSpoken(string text)
    {
        lock (_arbiter.Spoken)
        {
            return _arbiter.Spoken.Count(s => s == text);
        }
    }

    private async Task StartAndAwaitGearPins()
    {
        _window.Hear("cockpit preparation checklist");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Gear Pins and Covers", "the Gear Pins line");
    }

    /// <summary>A dialogue's turn on the borrowed mic: one listen, one answer.</summary>
    private async Task ListenAndAnswer(string answer)
    {
        var listen = _mic.ListenAsync(["yes", "no"], TimeSpan.FromSeconds(12), CancellationToken.None);
        await WaitUntil(() => _mic.IsListening, "the dialogue's listen");
        _window.Hear(answer);
        Assert.Equal(answer, await listen);
    }

    // The idle grammar: the start phrase of the one checklist here is in it.
    private void AssertIdleGrammar()
        => Assert.Contains(_window.CurrentGrammar, p => p.Contains("cockpit preparation", StringComparison.OrdinalIgnoreCase));

    private void AssertItemWindow(string item, string acceptedPhrase)
    {
        Assert.Equal(item, Host.AwaitingItem?.Say);
        Assert.True(_window.WindowOpen, "window closed while the item awaits");
        Assert.Contains(acceptedPhrase, _window.CurrentGrammar);
    }

    private IChecklistRoutingHost Host => _engine;

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "timed out waiting for " + what);
    }

    // The flight's own sequence. On 7b0320a3 the last assertion fails: the window is closed
    // while "Fuel Quantity" awaits its answer, and nothing ever opens it again.
    [Fact]
    public async Task AQuestionBorrowedBetweenTwoItems_LeavesTheNextItemItsWindow()
    {
        _window.Hear("cockpit preparation checklist");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Gear Pins and Covers", "the Gear Pins line");

        // 10:06:20 the item is answered; the FO's next challenge is still to come.
        _arbiter.HoldAt("Fuel Quantity");
        _window.Hear("removed");
        await WaitUntil(() => _arbiter.Holding, "the gap between the two items");
        Assert.Null(Host.AwaitingItem);
        Assert.False(_window.WindowOpen);

        // 10:06:20.9 the captain's question borrows the mic in that gap, as
        // CaptainsQuestionDialogue does (Borrow, speak, ListenAsync, dispose).
        var borrow = _mic.Borrow("com1TuneOffer");

        // 10:06:22.1 the checklist speaks "Fuel Quantity" and opens its window behind the borrow.
        _arbiter.Release();
        await WaitUntil(() => Host.AwaitingItem?.Say == "Fuel Quantity", "the Fuel Quantity line");

        // 10:06:30-32 the question is voiced and answered "Yes, please."
        var listen = _mic.ListenAsync(["yes", "no"], TimeSpan.FromSeconds(12), CancellationToken.None);
        await WaitUntil(() => _mic.IsListening, "the question's listen");
        _window.Hear("Yes, please.");
        Assert.Equal("Yes, please.", await listen);
        borrow.Dispose();

        // The item still awaits - and it must have a window, with its own answer in it.
        Assert.Equal("Fuel Quantity", Host.AwaitingItem?.Say);
        Assert.True(_window.WindowOpen, "window closed while the item awaits");
        Assert.Contains("checked", _window.CurrentGrammar);

        // And the checklist goes on from the pilot's answer.
        _window.Hear("checked");
        await WaitUntil(() => _arbiter.Spoken.Any(s => s.Contains("checklist complete", StringComparison.OrdinalIgnoreCase)), "the end of the checklist");
    }

    // ---- layers 2 and 3: a borrow at every point of a run never costs the item its window ----

    [Fact]
    public async Task ABorrowBeforeTheChecklistIsStarted_TheFirstItemGetsItsWindowAtTheRelease()
    {
        var borrow = _mic.Borrow("techlog:raise");
        _engine.StartChecklist("Cockpit Preparation");     // the web button, while a dialogue has the mic
        await WaitUntil(() => Host.AwaitingItem?.Say == "Gear Pins and Covers", "the Gear Pins line");

        await ListenAndAnswer("Yes, please.");
        borrow.Dispose();

        AssertItemWindow("Gear Pins and Covers", "removed");
    }

    [Fact]
    public async Task ABorrowWhileTheChallengeIsSpoken_TheItemGetsItsWindowAtTheRelease()
    {
        _arbiter.HoldAt("Gear Pins and Covers");
        _window.Hear("cockpit preparation checklist");
        await WaitUntil(() => _arbiter.Holding, "the first challenge being spoken");

        var borrow = _mic.Borrow("crew-hail");
        _arbiter.Release();
        await WaitUntil(() => Host.AwaitingItem?.Say == "Gear Pins and Covers", "the Gear Pins line");
        await ListenAndAnswer("Yes, please.");
        borrow.Dispose();

        AssertItemWindow("Gear Pins and Covers", "removed");
    }

    [Fact]
    public async Task ABorrowWhileTheItemAwaits_PutsTheItemsWindowBack()
    {
        await StartAndAwaitGearPins();

        var borrow = _mic.Borrow("confirmCommand");
        await ListenAndAnswer("Yes, please.");
        Assert.False(_window.WindowOpen);                    // the listen closed it behind itself
        borrow.Dispose();

        AssertItemWindow("Gear Pins and Covers", "removed");
    }

    [Fact]
    public async Task ABorrowThatEndsBetweenTwoItems_LeavesNoWindow_AndTheNextItemOpensItsOwn()
    {
        await StartAndAwaitGearPins();
        _arbiter.HoldAt("Fuel Quantity");
        _window.Hear("removed");
        await WaitUntil(() => _arbiter.Holding, "the gap between the two items");

        var borrow = _mic.Borrow("ecam");
        await ListenAndAnswer("Yes, please.");
        borrow.Dispose();
        Assert.False(_window.WindowOpen);                    // nothing awaits: the FO is still speaking
        Assert.Null(_router.WindowWantedFor());

        _arbiter.Release();
        await WaitUntil(() => Host.AwaitingItem?.Say == "Fuel Quantity", "the Fuel Quantity line");
        AssertItemWindow("Fuel Quantity", "checked");
    }

    [Fact]
    public async Task AfterTheRun_ABorrowGivesTheIdleGrammarBack()
    {
        await StartAndAwaitGearPins();
        _window.Hear("removed");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Fuel Quantity", "the Fuel Quantity line");
        _window.Hear("checked");
        await WaitUntil(() => !Host.RunActive, "the end of the run");

        var borrow = _mic.Borrow("small-talk");
        await ListenAndAnswer("Yes, please.");
        borrow.Dispose();

        Assert.True(_window.WindowOpen);
        AssertIdleGrammar();
        Assert.Equal("idle", _router.WindowWantedFor());
    }

    // ---- layer 1: a captain's question waits for the checklist ----

    [Fact]
    public async Task ACaptainsQuestion_WaitsForTheRunningChecklist_AndIsVoicedOnceWhenItEnds()
    {
        await StartAndAwaitGearPins();
        Assert.True(_activity.Busy);

        var voiced = _questions.RunAsync(AskDeice());
        await Task.Delay(100);
        Assert.Equal(0, TimesSpoken(DeicePrompt));
        Assert.False(_mic.IsBorrowed);
        AssertItemWindow("Gear Pins and Covers", "removed");

        _window.Hear("removed");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Fuel Quantity", "the Fuel Quantity line");
        Assert.Equal(0, TimesSpoken(DeicePrompt));           // between the items too
        _window.Hear("checked");

        await WaitUntil(() => _mic.IsListening, "the question's listen after the checklist");
        Assert.Equal(1, TimesSpoken(DeicePrompt));
        _window.Hear("affirm");
        await voiced;

        Assert.True(_deice.Snapshot().RequestThisCycle);
        Assert.Equal(1, TimesSpoken(DeicePrompt));
        Assert.True(_window.WindowOpen);
        AssertIdleGrammar();

        var deferred = Assert.Single(await Events("voice.question-deferred"));
        Assert.Equal("checklist", deferred.GetProperty("reason").GetString());
        Assert.Equal("voiced", deferred.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task ACaptainsQuestion_IsVoicedAfterTheChecklistIsCancelled()
    {
        await StartAndAwaitGearPins();
        var voiced = _questions.RunAsync(AskDeice());
        await Task.Delay(50);
        Assert.Equal(0, TimesSpoken(DeicePrompt));

        _window.Hear("cancel checklist");

        await WaitUntil(() => _mic.IsListening, "the question's listen after the cancel");
        _window.Hear("negative");
        await voiced;
        Assert.Equal(1, TimesSpoken(DeicePrompt));
        Assert.Equal("captain said 'negative'", _deice.Snapshot().Declined);
    }

    [Fact]
    public async Task ACaptainsQuestion_IsVoicedWhileTheChecklistIsHeld_AndTheHoldKeepsItsWindow()
    {
        await StartAndAwaitGearPins();
        var voiced = _questions.RunAsync(AskDeice());
        await Task.Delay(50);
        Assert.Equal(0, TimesSpoken(DeicePrompt));

        _window.Hear("hold the checklist");
        await WaitUntil(() => _mic.IsListening, "the question's listen during the hold");
        _window.Hear("affirm");
        await voiced;

        Assert.Equal("Gear Pins and Covers", Host.HeldItem?.Say);
        Assert.True(_window.WindowOpen, "window closed while the checklist is held");
        Assert.Contains("resume checklist", _window.CurrentGrammar);
    }

    [Fact]
    public async Task ACaptainsQuestion_SettledWhileItWaited_IsNeverVoiced()
    {
        await StartAndAwaitGearPins();
        var voiced = _questions.RunAsync(AskDeice());
        await Task.Delay(50);

        Assert.True(_deice.Decline("web", "button"));        // the web card answered it
        await voiced;
        _window.Hear("removed");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Fuel Quantity", "the Fuel Quantity line");
        _window.Hear("checked");
        await WaitUntil(() => !Host.RunActive, "the end of the run");

        Assert.Equal(0, TimesSpoken(DeicePrompt));
        Assert.Equal("withdrawn", Assert.Single(await Events("voice.question-deferred")).GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task ACaptainsQuestion_BehindABorrowedMicrophone_WaitsAndIsVoiced_NotSkipped()
    {
        var other = _mic.Borrow("techlog:raise");
        var voiced = _questions.RunAsync(AskDeice());
        await Task.Delay(50);
        Assert.Equal(0, TimesSpoken(DeicePrompt));

        other.Dispose();
        await WaitUntil(() => _mic.IsListening, "the question's listen after the other dialogue");
        _window.Hear("affirm");
        await voiced;

        Assert.Equal(1, TimesSpoken(DeicePrompt));
        Assert.True(_deice.Snapshot().RequestThisCycle);
    }

    // ---- layer 4: the watchdog, resume and reset ----

    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 10, 7, 0, TimeSpan.Zero);

    [Fact]
    public async Task ANormalChecklistRun_GivesTheWatchdogNothingToDo()
    {
        var at = T0;
        void TickTwice(string stage)
        {
            Assert.True(_guard.ProcessTick(at) is null, "watchdog fired " + stage);
            at += TimeSpan.FromSeconds(30);
            Assert.True(_guard.ProcessTick(at) is null, "watchdog fired " + stage);
            at += TimeSpan.FromSeconds(1);
        }

        TickTwice("idle");
        await StartAndAwaitGearPins();
        TickTwice("with an item awaiting");

        _arbiter.HoldAt("Fuel Quantity");
        _window.Hear("removed");
        await WaitUntil(() => _arbiter.Holding, "the gap between the two items");
        TickTwice("between two items");

        var borrow = _mic.Borrow("com1TuneOffer");
        TickTwice("while a dialogue speaks on the borrowed mic");
        _arbiter.Release();
        await WaitUntil(() => Host.AwaitingItem?.Say == "Fuel Quantity", "the Fuel Quantity line");
        TickTwice("with an item awaiting behind a borrow");
        var listen = _mic.ListenAsync(["yes"], TimeSpan.FromSeconds(12), CancellationToken.None);
        await WaitUntil(() => _mic.IsListening, "the listen");
        TickTwice("during a borrowed listen");
        _window.Hear("yes");
        await listen;
        TickTwice("between a listen and the release");
        borrow.Dispose();
        TickTwice("after the release");

        _window.Hear("hold the checklist");
        await WaitUntil(() => Host.HeldItem is not null, "the hold");
        TickTwice("held");
        _window.Hear("resume checklist");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Fuel Quantity", "the resume");
        _window.Hear("checked");
        await WaitUntil(() => !Host.RunActive, "the end of the run");
        TickTwice("after the run");

        Assert.Empty(await Events("voice.window-recovered"));
    }

    [Fact]
    public async Task TheWatchdog_ReopensTheItemsWindow_ThreeSecondsAfterItWasClosed()
    {
        await StartAndAwaitGearPins();
        _window.CloseListeningWindow();                      // whatever closed it

        Assert.Null(_guard.ProcessTick(T0));
        Assert.Null(_guard.ProcessTick(T0.AddSeconds(2)));
        Assert.False(_window.WindowOpen);
        var recovery = _guard.ProcessTick(T0.AddSeconds(3));

        Assert.NotNull(recovery);
        Assert.Equal("checklist: Gear Pins and Covers", recovery.Awaiting);
        Assert.Equal("window-closed", recovery.Reason);
        Assert.Equal(3000, recovery.ClosedForMs);
        AssertItemWindow("Gear Pins and Covers", "removed");
        Assert.Null(_guard.ProcessTick(T0.AddSeconds(10)));

        var logged = Assert.Single(await Events("voice.window-recovered"));
        Assert.Equal("checklist: Gear Pins and Covers", logged.GetProperty("awaiting").GetString());
        Assert.Equal(3000, logged.GetProperty("closedForMs").GetInt32());
    }

    [Fact]
    public void TheWatchdog_ReopensTheIdleGrammar_AndABorrowedListen()
    {
        _window.CloseListeningWindow();
        Assert.Null(_guard.ProcessTick(T0));
        Assert.Equal("idle", _guard.ProcessTick(T0.AddSeconds(3))?.Awaiting);
        AssertIdleGrammar();

        using var borrow = _mic.Borrow("com1TuneOffer");
        var listen = _mic.ListenAsync(["yes"], TimeSpan.FromSeconds(12), CancellationToken.None);
        _window.CloseListeningWindow();
        Assert.Null(_guard.ProcessTick(T0.AddSeconds(20)));
        var recovery = _guard.ProcessTick(T0.AddSeconds(24));
        Assert.Equal("dialogue", recovery?.Awaiting);
        Assert.Equal(["yes"], _window.CurrentGrammar);
        _window.Hear("yes");
        Assert.True(listen.IsCompleted || listen.Wait(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task TheWatchdog_StandsDown_WhileThePilotPausedVoice_AndWhileTheFoSpeaks()
    {
        await StartAndAwaitGearPins();
        _window.CloseListeningWindow();

        _listening.SetupGet(l => l.Paused).Returns(true);
        Assert.Null(_guard.ProcessTick(T0));
        Assert.Null(_guard.ProcessTick(T0.AddSeconds(30)));
        _listening.SetupGet(l => l.Paused).Returns(false);

        _status.Update(s => s with { NowPlaying = "Still waiting on Gear Pins and Covers" });
        Assert.Null(_guard.ProcessTick(T0.AddSeconds(31)));
        Assert.Null(_guard.ProcessTick(T0.AddSeconds(50)));
        _status.Update(s => s with { NowPlaying = null });

        Assert.Null(_guard.ProcessTick(T0.AddSeconds(51)));  // the three seconds start now
        Assert.NotNull(_guard.ProcessTick(T0.AddSeconds(54)));
        Assert.True(_window.WindowOpen);
    }

    [Fact]
    public async Task ANowPlayingThatNeverClears_DoesNotDisarmTheWatchdog()
    {
        await StartAndAwaitGearPins();
        _window.CloseListeningWindow();
        _status.Update(s => s with { NowPlaying = "a line that never ended" });

        Assert.Null(_guard.ProcessTick(T0));
        Assert.Null(_guard.ProcessTick(T0.AddSeconds(59)));
        Assert.Null(_guard.ProcessTick(T0.AddSeconds(60)));  // the hold is over; three seconds from here
        Assert.NotNull(_guard.ProcessTick(T0.AddSeconds(63)));
    }

    [Fact]
    public async Task ResumeVoice_PutsTheItemsWindowBack()
    {
        await StartAndAwaitGearPins();
        _window.CloseListeningWindow();

        _guard.OnResumed();

        AssertItemWindow("Gear Pins and Covers", "removed");
    }

    // 10:07:00 pause, 10:07:01 resume - and no "listening" line ever again.
    [Fact]
    public async Task ResetVoice_DropsAStuckBorrow_ClearsThePause_AndOpensTheItemsWindow()
    {
        await StartAndAwaitGearPins();
        _ = _mic.Borrow("a dialogue that never came back");
        _window.CloseListeningWindow();
        _listening.SetupGet(l => l.Paused).Returns(true);

        var said = _guard.Reset("web");

        Assert.False(_mic.IsBorrowed);
        _listening.Verify(l => l.SetPaused(false, "voice-reset"), Times.Once);
        AssertItemWindow("Gear Pins and Covers", "removed");
        Assert.Equal("Voice reset. Listening for the checklist answer.", said);
        _window.Hear("removed");
        await WaitUntil(() => Host.AwaitingItem?.Say == "Fuel Quantity", "the checklist going on after the reset");

        var reset = Assert.Single(await Events("voice.reset"));
        Assert.Equal("web", reset.GetProperty("by").GetString());
        Assert.Equal("a dialogue that never came back", reset.GetProperty("droppedBorrow").GetString());
        Assert.True(reset.GetProperty("wasPaused").GetBoolean());
        Assert.Equal("checklist", reset.GetProperty("window").GetString());
    }

    [Fact]
    public void ResetVoice_WithNothingStuck_OpensTheIdleGrammar()
    {
        _window.CloseListeningWindow();

        Assert.Equal("Voice reset. Listening.", _guard.Reset("command"));

        Assert.True(_window.WindowOpen);
        AssertIdleGrammar();
    }
}
