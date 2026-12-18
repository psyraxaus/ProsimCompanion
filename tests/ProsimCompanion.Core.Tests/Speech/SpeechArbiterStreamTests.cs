using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Persona;
using ProsimCompanion.Speech.Playback;
using ProsimCompanion.Speech.Tts;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// Issue #147: a streamed item through the real arbiter core and shell — one slot for all
/// its sentences, a High callout between them (D3), a Critical ending it for good (D2), and
/// the TTS cache bypass for the model's sentences.
/// </summary>
public sealed class SpeechArbiterStreamTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    /// <summary>Hands the text back as the "audio" and notes whether the cache was bypassed.</summary>
    private sealed class EchoProvider : ITtsProvider
    {
        public string Name => "echo";
        public bool IsConfigured => true;
        public bool IsNetworkProvider => false;
        public List<(string Text, bool CacheBypassed)> Calls { get; } = [];

        public Task<TtsAudio> SynthesizeAsync(string text, CancellationToken cancellationToken, string? voiceOverride = null)
        {
            lock (Calls)
            {
                Calls.Add((text, TtsDiskCache.IsBypassed));
            }

            return Task.FromResult(new TtsAudio(Encoding.UTF8.GetBytes(text), Name));
        }
    }

    /// <summary>Plays each clip for a fixed time and records what was played, in order.</summary>
    private sealed class RecordingPlayback : ISpeechPlayback
    {
        public TimeSpan ClipDuration { get; set; } = TimeSpan.FromMilliseconds(80);
        public List<string> Played { get; } = [];
        public List<string> Cut { get; } = [];

        public async Task PlayAsync(byte[] wavBytes, CancellationToken cancellationToken, bool? overrideIntercomFilter = null)
        {
            var text = Encoding.UTF8.GetString(wavBytes);
            try
            {
                await Task.Delay(ClipDuration, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                lock (Played)
                {
                    Cut.Add(text);
                }

                throw;
            }

            lock (Played)
            {
                Played.Add(text);
            }
        }

        public Task PlayChimeAsync(string chimeId, CancellationToken cancellationToken, string? reason = null) => Task.CompletedTask;

        public string[] Snapshot()
        {
            lock (Played)
            {
                return [.. Played];
            }
        }
    }

    // ---- ProSim's own cabin chime (2026-12-19): a line with the "cabin" chime goes through the seam ----

    private SpeechArbiterService ArbiterWith(ISpeechPlayback playback, ProsimCompanion.Speech.Cabin.ICabinChime? chime)
    {
        var speech = SpeechTestSupport.SpeechMonitor(new SpeechOptions());
        var voices = new Moq.Mock<Microsoft.Extensions.Options.IOptionsMonitor<VoicesOptions>>();
        voices.SetupGet(m => m.CurrentValue).Returns(new VoicesOptions());
        var store = new SpeechStatusStore();
        return new SpeechArbiterService(
            speech, voices.Object,
            new TtsRouter([_provider], speech, store, NullLogger<TtsRouter>.Instance),
            playback, _phases, store, SpeechTestSupport.TempEventLog(),
            NullLogger<SpeechArbiterService>.Instance, new QuietState(), cabinChime: chime);
    }

    [Fact]
    public async Task ALineWithTheCabinChime_RingsThroughTheSeam_WithoutASecondWaitForAtc_BeforeTheVoice()
    {
        var order = new List<string>();
        var playback = new Moq.Mock<ISpeechPlayback>();
        playback.Setup(p => p.PlayAsync(Moq.It.IsAny<byte[]>(), Moq.It.IsAny<CancellationToken>(), Moq.It.IsAny<bool?>()))
            .Callback(() => order.Add("voice")).Returns(Task.CompletedTask);
        var chime = new Moq.Mock<ProsimCompanion.Speech.Cabin.ICabinChime>();
        chime.Setup(c => c.RingAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<CancellationToken>(), Moq.It.IsAny<bool>()))
            .Callback(() => order.Add("chime")).Returns(Task.CompletedTask);
        using var arbiter = ArbiterWith(playback.Object, chime.Object);

        await arbiter.EnqueueAsync(new SpeechRequest("Boarding complete.", Tag: "gsx.boarding-complete", Chime: "cabin", Role: SpeechRole.Purser));

        chime.Verify(c => c.RingAsync("gsx.boarding-complete", Moq.It.IsAny<CancellationToken>(), false), Moq.Times.Once);
        playback.Verify(p => p.PlayChimeAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<CancellationToken>(), Moq.It.IsAny<string?>()), Moq.Times.Never);
        Assert.Equal(["chime", "voice"], order);
    }

    [Fact]
    public async Task TheCompanyChime_StaysSynthesized_AndWithNoSeamTheCabinChimeDoesToo()
    {
        var playback = new Moq.Mock<ISpeechPlayback>();
        playback.Setup(p => p.PlayAsync(Moq.It.IsAny<byte[]>(), Moq.It.IsAny<CancellationToken>(), Moq.It.IsAny<bool?>())).Returns(Task.CompletedTask);
        playback.Setup(p => p.PlayChimeAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<CancellationToken>(), Moq.It.IsAny<string?>())).Returns(Task.CompletedTask);
        var chime = new Moq.Mock<ProsimCompanion.Speech.Cabin.ICabinChime>();
        using (var arbiter = ArbiterWith(playback.Object, chime.Object))
        {
            await arbiter.EnqueueAsync(new SpeechRequest("Company message.", Tag: "company.message", Chime: "company"));
        }

        playback.Verify(p => p.PlayChimeAsync("company", Moq.It.IsAny<CancellationToken>(), "company.message"), Moq.Times.Once);
        chime.Verify(c => c.RingAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<CancellationToken>(), Moq.It.IsAny<bool>()), Moq.Times.Never);

        using (var arbiter = ArbiterWith(playback.Object, chime: null))
        {
            await arbiter.EnqueueAsync(new SpeechRequest("Boarding complete.", Tag: "gsx.boarding-complete", Chime: "cabin"));
        }

        playback.Verify(p => p.PlayChimeAsync("cabin", Moq.It.IsAny<CancellationToken>(), "gsx.boarding-complete"), Moq.Times.Once);
    }

    private readonly EchoProvider _provider = new();
    private readonly RecordingPlayback _playback = new();
    private readonly FakePhaseSource _phases = new();
    private readonly List<SpeechArbiterEvent> _events = [];
    private readonly SpeechArbiterService _arbiter;

    public SpeechArbiterStreamTests()
    {
        var speech = SpeechTestSupport.SpeechMonitor(new SpeechOptions());
        var voices = new Moq.Mock<Microsoft.Extensions.Options.IOptionsMonitor<VoicesOptions>>();
        voices.SetupGet(m => m.CurrentValue).Returns(new VoicesOptions());
        var store = new SpeechStatusStore();
        _arbiter = new SpeechArbiterService(
            speech, voices.Object,
            new TtsRouter([_provider], speech, store, NullLogger<TtsRouter>.Instance),
            _playback, _phases, store, SpeechTestSupport.TempEventLog(),
            NullLogger<SpeechArbiterService>.Instance, new QuietState());
        _arbiter.Observed += e =>
        {
            lock (_events)
            {
                _events.Add(e);
            }
        };
    }

    public void Dispose() => _arbiter.Dispose();

    private static SpeechRequest StreamRequest(StreamedUtterance stream, SpeechPriority priority = SpeechPriority.Normal, Func<bool>? valid = null)
        => new("Streamed briefing", priority, IsStillValid: valid, Tag: "briefing.departure", Stream: stream);

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTimeOffset.UtcNow + Wait;
        while (!condition())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "timed out waiting for " + what);
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Segments_AreSpokenInOrder_InOneSlot_AndANormalRequestWaitsForTheWholeStream()
    {
        using var stream = new StreamedUtterance();
        stream.TryWrite(new SpeechSegment("Sentence one.", Cacheable: false));
        var speaking = _arbiter.EnqueueAsync(StreamRequest(stream));

        await WaitUntil(() => _playback.Snapshot().Length >= 1, "the first segment");
        // Enqueued mid-stream at the same priority: must not get between the sentences.
        var other = _arbiter.EnqueueAsync(new SpeechRequest("Another Normal item.", SpeechPriority.Normal));
        stream.TryWrite(new SpeechSegment("Sentence two.", Cacheable: false));
        stream.TryWrite(new SpeechSegment("Template line.", Cacheable: true));
        stream.Complete();

        Assert.Equal(SpeechOutcome.Spoken, await speaking.WaitAsync(Wait));
        Assert.Equal(SpeechOutcome.Spoken, await other.WaitAsync(Wait));
        Assert.Equal(["Sentence one.", "Sentence two.", "Template line.", "Another Normal item."], _playback.Snapshot());
        Assert.Equal(["Sentence one.", "Sentence two.", "Template line."], stream.Spoken);
        Assert.True(stream.FirstAudio.IsCompletedSuccessfully);
        Assert.False(stream.Aborted.IsCancellationRequested);

        // The model's sentences never touch the TTS disk cache; the template line does.
        Assert.Equal(
            [("Sentence one.", true), ("Sentence two.", true), ("Template line.", false), ("Another Normal item.", false)],
            _provider.Calls);

        lock (_events)
        {
            Assert.Equal(3, _events.Count(e => e.Kind == SpeechEventKind.Segment));
            var spoken = _events.Single(e => e.Kind == SpeechEventKind.Spoken && e.Tag == "briefing.departure");
            Assert.Equal("Streamed briefing", spoken.Text);
            Assert.Contains("3 segment(s)", spoken.Reason, StringComparison.Ordinal);
        }
    }

    // ---- 2026-12-19: a narration waits between two sentences while a dialogue listens ----

    [Fact]
    public async Task WhileADialogueListens_TheStreamWaitsBetweenTwoSentences_AndTheSpeechStatusIsClear()
    {
        // Flight of 2026-12-15, 00:52:43Z: the de-icing question was spoken between two
        // sentences, the narration went on, and the 12 s answer window (which does not count
        // time while NowPlaying is set) was closed by the 60 s hard cap.
        var listening = false;
        var mic = new Moq.Mock<ProsimCompanion.Speech.Recognition.IMicOwnership>();
        mic.SetupGet(m => m.IsBorrowed).Returns(() => listening);
        mic.SetupGet(m => m.IsListening).Returns(() => listening);
        var speech = SpeechTestSupport.SpeechMonitor(new SpeechOptions());
        var voices = new Moq.Mock<Microsoft.Extensions.Options.IOptionsMonitor<VoicesOptions>>();
        voices.SetupGet(m => m.CurrentValue).Returns(new VoicesOptions());
        var store = new SpeechStatusStore();
        var playback = new RecordingPlayback();
        using var arbiter = new SpeechArbiterService(
            speech, voices.Object,
            new TtsRouter([_provider], speech, store, NullLogger<TtsRouter>.Instance),
            playback, _phases, store, SpeechTestSupport.TempEventLog(),
            NullLogger<SpeechArbiterService>.Instance, new QuietState(), mic: mic.Object);

        using var stream = new StreamedUtterance();
        stream.TryWrite(new SpeechSegment("Sentence one.", Cacheable: false));
        var speaking = arbiter.EnqueueAsync(StreamRequest(stream));
        await WaitUntil(() => playback.Snapshot().Length >= 1, "the first segment");

        listening = true; // the question was asked; the dialogue listens
        stream.TryWrite(new SpeechSegment("Sentence two.", Cacheable: false));
        await WaitUntil(() => store.Snapshot().NowPlaying is null, "the clear speech status");
        await Task.Delay(400);
        Assert.Equal(["Sentence one."], playback.Snapshot());
        Assert.Null(store.Snapshot().NowPlaying);
        Assert.False(stream.Aborted.IsCancellationRequested);

        listening = false; // answered, or the window closed
        stream.Complete();
        Assert.Equal(SpeechOutcome.Spoken, await speaking.WaitAsync(Wait));
        Assert.Equal(["Sentence one.", "Sentence two."], playback.Snapshot());
    }

    [Fact]
    public async Task AStreamThatWaitsForItsNextSentence_LeavesTheSpeechStatusClear()
    {
        var speech = SpeechTestSupport.SpeechMonitor(new SpeechOptions());
        var voices = new Moq.Mock<Microsoft.Extensions.Options.IOptionsMonitor<VoicesOptions>>();
        voices.SetupGet(m => m.CurrentValue).Returns(new VoicesOptions());
        var store = new SpeechStatusStore();
        var playback = new RecordingPlayback();
        using var arbiter = new SpeechArbiterService(
            speech, voices.Object,
            new TtsRouter([_provider], speech, store, NullLogger<TtsRouter>.Instance),
            playback, _phases, store, SpeechTestSupport.TempEventLog(),
            NullLogger<SpeechArbiterService>.Instance, new QuietState());

        using var stream = new StreamedUtterance();
        stream.TryWrite(new SpeechSegment("Sentence one.", Cacheable: false));
        var speaking = arbiter.EnqueueAsync(StreamRequest(stream));
        await WaitUntil(() => playback.Snapshot().Length >= 1, "the first segment");

        await WaitUntil(() => store.Snapshot().NowPlaying is null, "the clear speech status");
        stream.Complete();
        Assert.Equal(SpeechOutcome.Spoken, await speaking.WaitAsync(Wait));
    }

    // ---- 2026-12-19: "Stand by." is High with a validity check ----

    [Fact]
    public async Task AHighFiller_GoesBeforeAnAnswerThatWasQueuedFirst_AndIsDroppedOnceTheAnswerPlays()
    {
        // 2026-12-17 04:57:40Z: a ground-crew line held the slot, the Low "Stand by." lost
        // to the Normal answer when the slot was free and expired unspoken.
        _playback.ClipDuration = TimeSpan.FromMilliseconds(300);
        var busy = _arbiter.EnqueueAsync(new SpeechRequest("Cockpit, ground. Fuelling in progress.", SpeechPriority.Normal, Tag: "ground.upcall.refuelStarted"));
        await WaitUntil(() => _provider.Calls.Count >= 1, "the ground-crew line");

        using var stream = new StreamedUtterance();
        stream.TryWrite(new SpeechSegment("Arlanda reports wind three zero zero at six.", Cacheable: false));
        var answerStarted = false;
        var answer = _arbiter.EnqueueAsync(new SpeechRequest("FO answer", SpeechPriority.Normal, Tag: "fo.answer", Stream: stream));
        var filler = _arbiter.EnqueueAsync(new SpeechRequest(
            "Stand by.", SpeechPriority.High, Ttl: TimeSpan.FromSeconds(30), IsStillValid: () => !answerStarted, Tag: "fo.standby"));
        stream.Complete();

        Assert.Equal(SpeechOutcome.Spoken, await busy.WaitAsync(Wait));
        Assert.Equal(SpeechOutcome.Spoken, await filler.WaitAsync(Wait));
        Assert.Equal(SpeechOutcome.Spoken, await answer.WaitAsync(Wait));
        Assert.Equal(
            ["Cockpit, ground. Fuelling in progress.", "Stand by.", "Arlanda reports wind three zero zero at six."],
            _playback.Snapshot());

        // After the answer has started the filler is not a line any more.
        answerStarted = true;
        var late = _arbiter.EnqueueAsync(new SpeechRequest(
            "Stand by.", SpeechPriority.High, Ttl: TimeSpan.FromSeconds(30), IsStillValid: () => !answerStarted, Tag: "fo.standby"));
        Assert.Equal(SpeechOutcome.Dropped, await late.WaitAsync(Wait));
    }

    [Fact]
    public async Task AHighCallout_IsSpokenBetweenTwoSegments_AndTheStreamGoesOn()
    {
        using var stream = new StreamedUtterance();
        stream.TryWrite(new SpeechSegment("Sentence one.", Cacheable: false));
        var speaking = _arbiter.EnqueueAsync(StreamRequest(stream));

        await WaitUntil(() => _playback.Snapshot().Length >= 1, "the first segment");
        var callout = _arbiter.EnqueueAsync(new SpeechRequest("Positive climb.", SpeechPriority.High, Tag: "callout"));
        await WaitUntil(() => _playback.Snapshot().Length >= 2, "the callout");
        stream.TryWrite(new SpeechSegment("Sentence two.", Cacheable: false));
        stream.Complete();

        Assert.Equal(SpeechOutcome.Spoken, await callout.WaitAsync(Wait));
        Assert.Equal(SpeechOutcome.Spoken, await speaking.WaitAsync(Wait));
        Assert.Equal(["Sentence one.", "Positive climb.", "Sentence two."], _playback.Snapshot());
        Assert.False(stream.Aborted.IsCancellationRequested);
    }

    [Fact]
    public async Task ACritical_CutsTheStream_WhichEndsForGood_AndIsNeverRestarted()
    {
        _playback.ClipDuration = TimeSpan.FromMilliseconds(400);
        using var stream = new StreamedUtterance();
        stream.TryWrite(new SpeechSegment("A long first sentence.", Cacheable: false));
        stream.TryWrite(new SpeechSegment("Sentence two.", Cacheable: false));
        var speaking = _arbiter.EnqueueAsync(StreamRequest(stream));

        await WaitUntil(() => _provider.Calls.Count >= 1, "synthesis of the first segment");
        await Task.Delay(50);
        var critical = _arbiter.EnqueueAsync(new SpeechRequest("Minimums.", SpeechPriority.Critical, Tag: "minimums"));

        Assert.Equal(SpeechOutcome.Superseded, await speaking.WaitAsync(Wait));
        Assert.Equal(SpeechOutcome.Spoken, await critical.WaitAsync(Wait));
        Assert.True(stream.Aborted.IsCancellationRequested);
        Assert.Contains("A long first sentence.", _playback.Cut);
        Assert.Equal(["Minimums."], _playback.Snapshot());
        // Still queued when the cut came, and never spoken: a cut stream does not resume.
        stream.TryWrite(new SpeechSegment("Sentence three.", Cacheable: false));
        stream.Complete();
        await Task.Delay(200);
        Assert.Equal(["Minimums."], _playback.Snapshot());
        lock (_events)
        {
            Assert.DoesNotContain(_events, e => e.Kind == SpeechEventKind.Requeued);
        }
    }

    [Fact]
    public async Task ValidityGoingFalseBetweenSegments_DropsTheRest_AndTellsTheProducer()
    {
        var valid = true;
        using var stream = new StreamedUtterance();
        stream.TryWrite(new SpeechSegment("Sentence one.", Cacheable: false));
        var speaking = _arbiter.EnqueueAsync(StreamRequest(stream, valid: () => valid));

        await WaitUntil(() => _playback.Snapshot().Length >= 1, "the first segment");
        valid = false;
        stream.TryWrite(new SpeechSegment("Sentence two.", Cacheable: false));

        Assert.Equal(SpeechOutcome.Dropped, await speaking.WaitAsync(Wait));
        Assert.True(stream.Aborted.IsCancellationRequested);
        Assert.Equal(["Sentence one."], _playback.Snapshot());
    }

    [Fact]
    public async Task AStreamDroppedAtDequeue_TellsItsProducer()
    {
        using var cts = new CancellationTokenSource();
        using var stream = new StreamedUtterance();
        stream.TryWrite(new SpeechSegment("Never spoken.", Cacheable: false));
        cts.Cancel();

        var outcome = await _arbiter.EnqueueAsync(StreamRequest(stream), cts.Token).WaitAsync(Wait);

        Assert.Equal(SpeechOutcome.Dropped, outcome);
        Assert.True(stream.Aborted.IsCancellationRequested);
        Assert.Empty(_playback.Snapshot());
    }

    // ---- core rules ----

    [Fact]
    public void Core_APreemptedStreamedNormal_IsSuperseded_NotRestarted()
    {
        var core = new SpeechArbiterCore([]);
        var now = DateTimeOffset.UtcNow;
        using var stream = new StreamedUtterance();
        var streamed = core.Enqueue(StreamRequest(stream), now, CancellationToken.None, out _);
        var plain = core.Enqueue(new SpeechRequest("Plain.", SpeechPriority.Normal), now, CancellationToken.None, out _);

        Assert.Same(streamed, core.TakeNext(SpeechContext.Unknown, now).Next);
        core.BeginRender(streamed);
        core.Enqueue(new SpeechRequest("Go around.", SpeechPriority.Critical), now, CancellationToken.None, out var preempt);
        Assert.True(preempt);
        Assert.Equal(CancelDisposition.Superseded, core.HandleCancelled(streamed));

        // The same situation with an ordinary Normal item restarts it (unchanged behaviour).
        Assert.Equal(SpeechPriority.Critical, core.TakeNext(SpeechContext.Unknown, now).Next!.Request.Priority);
        Assert.Same(plain, core.TakeNext(SpeechContext.Unknown, now).Next);
        core.BeginRender(plain);
        core.Enqueue(new SpeechRequest("Minimums.", SpeechPriority.Critical), now, CancellationToken.None, out _);
        Assert.Equal(CancelDisposition.Restarted, core.HandleCancelled(plain));
    }

    [Fact]
    public void Core_TakeNextWithAFloor_LeavesTheLowerBandsQueued()
    {
        var core = new SpeechArbiterCore([]);
        var now = DateTimeOffset.UtcNow;
        core.Enqueue(new SpeechRequest("low", SpeechPriority.Low), now, CancellationToken.None, out _);
        core.Enqueue(new SpeechRequest("normal", SpeechPriority.Normal), now, CancellationToken.None, out _);
        core.Enqueue(new SpeechRequest("high", SpeechPriority.High), now, CancellationToken.None, out _);

        Assert.Equal("high", core.TakeNext(SpeechContext.Unknown, now, SpeechPriority.High).Next?.Request.Text);
        Assert.Null(core.TakeNext(SpeechContext.Unknown, now, SpeechPriority.High).Next);
        Assert.Equal(2, core.QueueDepth);
        Assert.Equal("normal", core.TakeNext(SpeechContext.Unknown, now).Next?.Request.Text);
    }

    [Fact]
    public async Task TtsDiskCache_Bypass_IsScopedToTheCallingFlow()
    {
        var cache = new TtsDiskCache(NullLogger<TtsDiskCache>.Instance);
        var root = Directory.CreateTempSubdirectory("pc-tts-bypass-").FullName;
        try
        {
            Assert.False(TtsDiskCache.IsBypassed);
            using (TtsDiskCache.Bypass())
            {
                Assert.True(TtsDiskCache.IsBypassed);
                await cache.PutAsync(root, "p", "v", "one-off text", [1, 2, 3], maxMbPerVoice: 0);
                Assert.Null(await cache.GetAsync(root, "p", "v", "one-off text"));
            }

            Assert.False(TtsDiskCache.IsBypassed);
            Assert.Null(await cache.GetAsync(root, "p", "v", "one-off text"));     // was never written
            await cache.PutAsync(root, "p", "v", "kept text", [4, 5], maxMbPerVoice: 0);
            Assert.Equal([4, 5], await cache.GetAsync(root, "p", "v", "kept text"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
