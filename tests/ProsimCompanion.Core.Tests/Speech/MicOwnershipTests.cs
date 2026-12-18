using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Abnormals;
using ProsimCompanion.Speech.Checklists;
using ProsimCompanion.Speech.Recognition;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>Scriptable recognition window standing in for RecognitionController.</summary>
internal sealed class FakeRecognitionWindow : IRecognitionWindow
{
    public event EventHandler<RecognizedEventArgs>? Accepted;

    public event EventHandler<RecognizedEventArgs>? Rejected;

    public bool WindowOpen { get; private set; }

    public bool FreeFormCapable { get; set; } = true;

    public IReadOnlyList<string> CurrentGrammar { get; private set; } = [];

    /// <summary>Every grammar passed to OpenListeningWindow, in order.</summary>
    public List<IReadOnlyList<string>> Opened { get; } = [];

    public int CloseCount { get; private set; }

    public void OpenListeningWindow(IReadOnlyList<string> grammar)
    {
        CurrentGrammar = grammar;
        WindowOpen = true;
        Opened.Add(grammar);
    }

    public void CloseListeningWindow()
    {
        WindowOpen = false;
        CloseCount++;
    }

    public void Hear(string text)
        => Accepted?.Invoke(this, new RecognizedEventArgs(text, 1.0, null, null));

    public void Hear(string text, double peakSpeechProb)
        => Accepted?.Invoke(this, new RecognizedEventArgs(text, 1.0, null, null) { PeakSpeechProb = peakSpeechProb });

    public void Reject(string text)
        => Rejected?.Invoke(this, new RecognizedEventArgs(text, 0.0, null, null));
}

public sealed class MicOwnershipTests
{
    private readonly FakeRecognitionWindow _window = new();
    private readonly MicOwnership _mic;

    public MicOwnershipTests()
    {
        _mic = new MicOwnership(_window, NullLogger<MicOwnership>.Instance);
    }

    // ---- the standing-window gate (voice lock-out, LGTS 2026-12-12 on rc.16) ----

    [Fact]
    public void AStandingWindowOpenedDuringABorrow_IsRemembered_AndAppliedAtTheRelease()
    {
        var borrow = _mic.Borrow("com1TuneOffer");           // between two checklist items: closed
        _mic.OpenStandingWindow(["checked"]);                 // the next item, behind the borrow

        Assert.False(_window.WindowOpen);                     // not applied: the mic is not the checklist's
        Assert.Empty(_window.Opened);

        borrow.Dispose();

        Assert.True(_window.WindowOpen);
        Assert.Equal(["checked"], _window.CurrentGrammar);
    }

    [Fact]
    public void AStandingWindowClosedDuringABorrow_StaysClosedAtTheRelease()
    {
        _mic.OpenStandingWindow(["removed"]);
        var borrow = _mic.Borrow("techlog:raise");
        _mic.CloseStandingWindow();                           // the item was skipped from the web meanwhile

        borrow.Dispose();

        Assert.False(_window.WindowOpen);
    }

    [Fact]
    public void WithNoBorrow_TheStandingWindowIsAppliedAtOnce()
    {
        _mic.OpenStandingWindow(["removed"]);
        Assert.True(_window.WindowOpen);
        Assert.Equal(["removed"], _window.CurrentGrammar);

        _mic.CloseStandingWindow();
        Assert.False(_window.WindowOpen);
    }

    [Fact]
    public void ResetBorrow_DropsTheBorrow_AppliesTheStandingWindow_AndTheOldScopeIsAStaleNoOp()
    {
        _mic.OpenStandingWindow(["removed"]);
        var stuck = _mic.Borrow("a dialogue that never came back");
        _window.CloseListeningWindow();

        Assert.Equal("a dialogue that never came back", _mic.ResetBorrow());
        Assert.False(_mic.IsBorrowed);
        Assert.Equal(["removed"], _window.CurrentGrammar);
        Assert.True(_window.WindowOpen);
        Assert.Null(_mic.ResetBorrow());

        using var next = _mic.Borrow("the next dialogue");
        stuck.Dispose();                                      // late: must not release the next borrow
        Assert.True(_mic.IsBorrowed);
    }

    // ---- borrow / restore ----

    [Fact]
    public void Borrow_SetsIsBorrowed_AndDisposeRestoresTheOpenWindow()
    {
        string[] idle = ["alpha checklist", "test phrase"];
        _window.OpenListeningWindow(idle);
        Assert.False(_mic.IsBorrowed);

        var borrow = _mic.Borrow("techlog:raise");
        Assert.True(_mic.IsBorrowed);

        // The dialogue swaps grammars freely while it owns the mic.
        _window.OpenListeningWindow(["affirm", "negative"]);
        _window.CloseListeningWindow();

        borrow.Dispose();
        Assert.False(_mic.IsBorrowed);
        Assert.True(_window.WindowOpen);
        Assert.Equal(idle, _window.CurrentGrammar);
    }

    [Fact]
    public void Borrow_WhenWindowWasClosed_DisposeRestoresClosed()
    {
        Assert.False(_window.WindowOpen);

        var borrow = _mic.Borrow("techlog:raise");
        _window.OpenListeningWindow(["affirm"]);
        borrow.Dispose();

        Assert.False(_window.WindowOpen);
    }

    [Fact]
    public void Borrow_Nested_Throws()
    {
        using var borrow = _mic.Borrow("first");
        var ex = Assert.Throws<InvalidOperationException>(() => _mic.Borrow("second"));
        Assert.Contains("first", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListenAsync_ExposesItsGrammarAsTheExpectedReplies()
    {
        // EGLL 2026-10-31 (issue #172): the minima confirm's answer "confirm, two seven niner
        // feet" was dropped as the FO's own echo — the borrowed listen's grammar is now what
        // the self-echo guard exempts while the listen runs, and nothing after it.
        var store = new ExpectedReplyStore();
        var mic = new MicOwnership(_window, NullLogger<MicOwnership>.Instance, store);
        Assert.Empty(store.ExpectedReplies);

        using var borrow = mic.Borrow("minimaCapture");
        var listen = mic.ListenAsync(["confirm", "negative"], TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Contains("confirm", store.ExpectedReplies);
        Assert.False(SelfEchoGuard.LooksLikeOwnSpeech(
            "confirm, two seven niner feet",
            [new SelfEchoGuard.SpokenLine("Decision altitude two seven niner feet, confirm?", DateTimeOffset.UtcNow, PlayedAloud: true)],
            DateTimeOffset.UtcNow, TimeSpan.FromSeconds(15), store.ExpectedReplies));

        _window.Hear("confirm, two seven niner feet");
        Assert.Equal("confirm, two seven niner feet", await listen);
        Assert.Empty(store.ExpectedReplies);
    }

    [Fact]
    public async Task IsListening_IsTrueOnlyInsideListenAsync()
    {
        // The dialogue-hold rule reads this: a dialogue speaking its own question (borrowed,
        // not yet listening) must never be held by its own borrow (EGLL 2026-11-01).
        using var scope = _mic.Borrow("confirmCommand");
        Assert.True(_mic.IsBorrowed);
        Assert.False(_mic.IsListening);

        var listen = _mic.ListenAsync(["yes", "no"], TimeSpan.FromSeconds(5), CancellationToken.None);
        await Task.Delay(50);
        Assert.True(_mic.IsListening);

        _window.Hear("yes");
        Assert.Equal("yes", await listen);
        Assert.False(_mic.IsListening);
    }

    [Fact]
    public void Borrow_DisposeIsIdempotent()
    {
        _window.OpenListeningWindow(["a"]);
        var borrow = _mic.Borrow("x");
        borrow.Dispose();
        var opensAfterFirstDispose = _window.Opened.Count;
        borrow.Dispose();
        Assert.Equal(opensAfterFirstDispose, _window.Opened.Count);

        using var next = _mic.Borrow("y"); // the mic is free again
        Assert.True(_mic.IsBorrowed);
    }

    [Fact]
    public void Borrow_RestoresOnException()
    {
        string[] idle = ["test phrase"];
        _window.OpenListeningWindow(idle);

        void ThrowingDialogue()
        {
            using var borrow = _mic.Borrow("techlog:raise");
            _window.OpenListeningWindow([]);
            throw new InvalidOperationException("dialogue blew up");
        }

        Assert.Throws<InvalidOperationException>(ThrowingDialogue);

        Assert.False(_mic.IsBorrowed);
        Assert.True(_window.WindowOpen);
        Assert.Equal(idle, _window.CurrentGrammar);
    }

    // ---- ListenAsync ----

    [Fact]
    public async Task ListenAsync_OpensGrammar_ResolvesOnFirstUtterance_Trimmed()
    {
        string[] grammar = ["affirm", "negative"];
        var listen = _mic.ListenAsync(grammar, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(grammar, _window.CurrentGrammar);
        Assert.True(_window.WindowOpen);

        _window.Hear("  affirm ");
        Assert.Equal("affirm", await listen);
        Assert.False(_window.WindowOpen); // its own window is closed afterwards
    }

    [Fact]
    public async Task ListenAsync_EmptyGrammar_PassesRawTranscriptionThrough()
    {
        var listen = _mic.ListenAsync([], TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Empty(_window.CurrentGrammar); // free-form: nothing for engines to snap onto

        _window.Hear("cabin door seal worn on door two left");
        Assert.Equal("cabin door seal worn on door two left", await listen);
    }

    [Fact]
    public async Task ListenAsync_Timeout_ReturnsNull()
    {
        var result = await _mic.ListenAsync(
            ["affirm"], TimeSpan.FromMilliseconds(50), CancellationToken.None);
        Assert.Null(result);
        Assert.False(_window.WindowOpen);
    }

    [Fact]
    public async Task ListenAsync_IgnoresBlankUtterances()
    {
        var listen = _mic.ListenAsync(["affirm"], TimeSpan.FromSeconds(5), CancellationToken.None);
        _window.Hear("   ");
        _window.Hear("affirm");
        Assert.Equal("affirm", await listen);
    }

    // ---- routing suppression (the actual seam in SpokenChecklistEngine) ----

    private sealed class ProbeFeature : IVoiceFeature
    {
        public int Handled { get; private set; }

        public bool Enabled => true;

        public IEnumerable<string> Phrases => ["test phrase"];

        public bool ValueParse => false;

        public VoiceFeatureDeclaration Declaration => FakeVoiceFeatureDeclaration.Plain;

        public bool TryHandle(string utterance)
        {
            if (!string.Equals(utterance, "test phrase", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            Handled++;
            return true;
        }
    }

    [Fact]
    public void Borrow_SuppressesUtteranceRouting_AndResumesAfterDispose()
    {
        var speechOptions = new SpeechOptions();
        var monitor = SpeechTestSupport.SpeechMonitor(speechOptions);
        var arbiter = new FakeArbiter();
        var dataRefs = Mock.Of<IProsimDataRefs>();
        var phases = new FakePhaseSource();
        var eventLog = SpeechTestSupport.TempEventLog();
        var probe = new ProbeFeature();

        using var checklists = new ChecklistService(
            dataRefs,
            SpeechTestSupport.ChecklistMonitor(new ChecklistOptions()),
            NullLogger<ChecklistService>.Instance);
        // Routing lives in the router (campaign #82); the engine attaches as its host.
        using var router = new UtteranceRouter(
            new UtteranceInterpreter(monitor),
            checklists,
            new FailureMonitor(arbiter, dataRefs, phases, eventLog, NullLogger<FailureMonitor>.Instance),
            new VoiceFeatureRoster([probe]),
            _window,
            _mic,
            arbiter,
            SpeechTestSupport.PhraseBank(),
            SpeechTestSupport.Persona(),
            new LlmHealthStore(),
            NullLogger<UtteranceRouter>.Instance);
        using var engine = new SpokenChecklistEngine(
            monitor,
            arbiter,
            _window,
            _mic,
            router,
            checklists,
            dataRefs,
            new ControlMonitor(dataRefs, NullLogger<ControlMonitor>.Instance),
            new ControlSweepService(dataRefs, NullLogger<ControlSweepService>.Instance),
            new SpeechStatusStore(),
            eventLog,
            NullLogger<SpokenChecklistEngine>.Instance,
            new ProsimCompanion.Speech.Briefings.MinimaCaptureDialogue(
                SpeechTestSupport.BriefingMonitor(new BriefingOptions()),
                _mic,
                new ArrivalMinimaStore(),
                arbiter,
                eventLog,
                NullLogger<ProsimCompanion.Speech.Briefings.MinimaCaptureDialogue>.Instance),
            SpeechTestSupport.PhraseBank(),
            SpeechTestSupport.Persona(),
            new ProsimCompanion.Speech.Commands.SpokenTokenSource(
                dataRefs,
                SpeechTestSupport.BriefingMonitor(new BriefingOptions()),
                NullLogger<ProsimCompanion.Speech.Commands.SpokenTokenSource>.Instance));
        engine.Start();

        _window.Hear("test phrase");
        Assert.Equal(1, probe.Handled);

        using (_mic.Borrow("techlog:test"))
        {
            _window.Hear("test phrase");
            _window.Reject("mumble");
            Assert.Equal(1, probe.Handled); // routing stands down while borrowed
        }

        _window.Hear("test phrase");
        Assert.Equal(2, probe.Handled); // and resumes after the borrow ends
    }

    // Issue #201: the listen window does not count time while the FO is talking. Driven by an
    // injected clock (review 2026-11-05: this used to be a wall-clock test with a 900 ms sleep).
    [Fact]
    public async Task Listen_DoesNotCountTime_WhileTheFoIsSpeaking()
    {
        var status = new ProsimCompanion.Core.State.SpeechStatusStore();
        var clock = new DateTimeOffset(2026, 11, 7, 10, 0, 0, TimeSpan.Zero);
        var start = clock;
        var speechStops = start.AddSeconds(9); // the FO talks for nine seconds
        var mic = new MicOwnership(_window, NullLogger<MicOwnership>.Instance, null, status)
        {
            Now = () => clock,
            Delay = (wait, _) =>
            {
                clock += wait;
                if (clock >= speechStops)
                {
                    status.Update(s => s with { NowPlaying = null });
                }

                return Task.CompletedTask;
            },
        };
        status.Update(s => s with { NowPlaying = "Seat belt signs, captain?" });

        Assert.Null(await mic.ListenAsync([], TimeSpan.FromSeconds(4), CancellationToken.None));

        // Nine seconds of FO speech did not count; the four-second window ran after it (the
        // slice in which the speech stopped is counted — one 250 ms slice of tolerance).
        Assert.InRange((clock - start).TotalSeconds, 12.5, 13.5);
    }

    [Fact]
    public async Task Listen_HardCap_EndsAWindowTheFoNeverStopsTalkingOver()
    {
        var status = new ProsimCompanion.Core.State.SpeechStatusStore();
        var clock = new DateTimeOffset(2026, 11, 7, 10, 0, 0, TimeSpan.Zero);
        var start = clock;
        var mic = new MicOwnership(_window, NullLogger<MicOwnership>.Instance, null, status)
        {
            Now = () => clock,
            Delay = (wait, _) => { clock += wait; return Task.CompletedTask; },
        };
        status.Update(s => s with { NowPlaying = "…" }); // never clears

        Assert.Null(await mic.ListenAsync([], TimeSpan.FromSeconds(4), CancellationToken.None));
        Assert.True((clock - start) >= TimeSpan.FromSeconds(4), "the cap holds at least the timeout");
        Assert.True((clock - start) <= TimeSpan.FromSeconds(4) + MicOwnership.MaxSpeechFreeze + TimeSpan.FromSeconds(1), "the cap ends the window");
    }

    [Fact]
    public async Task Listen_StillHears_WhileTheFoIsSpeaking()
    {
        var status = new ProsimCompanion.Core.State.SpeechStatusStore();
        var mic = new MicOwnership(_window, NullLogger<MicOwnership>.Instance, null, status);
        status.Update(s => s with { NowPlaying = "talking" });
        var listen = mic.ListenAsync([], TimeSpan.FromSeconds(5), CancellationToken.None);
        await Task.Delay(50);
        _window.Hear("confirmed");
        Assert.Equal("confirmed", await listen);
    }
}
