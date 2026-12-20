using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Playback;
using ProsimCompanion.Speech.Tts;

namespace ProsimCompanion.Speech.Arbiter;

/// <summary>
/// The async shell around <see cref="SpeechArbiterCore"/>: one dedicated pump task renders
/// utterances end-to-end (synthesize → play), a semaphore wakes it on enqueue, and a 500 ms
/// poll re-judges deferred items so speech resumes promptly when sterile ends. All core access
/// is serialized under one lock; Critical pre-emption cancels the in-flight render's token.
/// Nothing here throws to callers or stalls the queue.
/// </summary>
public sealed class SpeechArbiterService : ISpeechArbiter, ISpeechControl, IDisposable
{
    // 100 ms since rc.21 (was 500 ms): a reply that waits 1.5 s for other traffic must not
    // wait up to half a second more for the next look.
    private static readonly TimeSpan DeferPoll = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(2);

    /// <summary>How often a streamed item that is waiting for its next segment looks for a
    /// High callout to speak in the gap (issue #147).</summary>
    private static readonly TimeSpan StreamPoll = TimeSpan.FromMilliseconds(150);
    private const int RecentUtterancesKept = 30;

    private readonly IOptionsMonitor<SpeechOptions> _options;
    private readonly IOptionsMonitor<VoicesOptions> _voices;
    private readonly TtsRouter _router;
    private readonly ISpeechPlayback _playback;
    private readonly IFlightPhaseSource _flight;
    private readonly SpeechStatusStore _store;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<SpeechArbiterService> _logger;
    private readonly Crew.AccentVoiceResolver? _accents;
    private readonly Core.Diagnostics.Metrics.VoiceTurnTracker? _turns;
    private readonly Core.Persona.IFoRosterService? _roster;
    private readonly Recognition.IMicOwnership? _mic;
    private readonly Cabin.ICabinChime? _cabinChime;

    private readonly SpeechArbiterCore _core;
    private volatile string? _lastRendered;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _pump;

    private CancellationTokenSource? _renderCts;
    private int _disposed;

    // Pump-thread only (RenderOneAsync is serialized): which roles have already logged their
    // blank-voice fallback, so the log line appears once per role, not per utterance.
    private readonly HashSet<SpeechRole> _roleFallbackLogged = [];

    public SpeechArbiterService(
        IOptionsMonitor<SpeechOptions> options,
        IOptionsMonitor<VoicesOptions> voices,
        TtsRouter router,
        ISpeechPlayback playback,
        IFlightPhaseSource flight,
        SpeechStatusStore store,
        JsonlEventLog eventLog,
        ILogger<SpeechArbiterService> logger,
        Persona.QuietState quietState,
        Crew.AccentVoiceResolver? accents = null,
        Core.Diagnostics.Metrics.VoiceTurnTracker? turns = null,
        Core.Persona.IFoRosterService? roster = null,
        Recognition.IMicOwnership? mic = null,
        SayIntentions.AtcRadioWatch? atcRadio = null,
        IOptionsMonitor<SayIntentionsOptions>? sayIntentions = null,
        Cabin.ICabinChime? cabinChime = null,
        SayIntentions.AtcAudibleGate? atcAudible = null)
    {
        _cabinChime = cabinChime;
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(voices);
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(playback);
        ArgumentNullException.ThrowIfNull(flight);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(quietState);

        _options = options;
        _voices = voices;
        _router = router;
        _playback = playback;
        _flight = flight;
        _store = store;
        _eventLog = eventLog;
        _logger = logger;
        _accents = accents;
        _turns = turns;
        _roster = roster;
        _mic = mic;

        _core = new SpeechArbiterCore(
        [
            new SterileCockpitRule(() => options.CurrentValue),
            // "quiet please": drops the Low band while the session latch is engaged.
            new Persona.QuietCockpitRule(quietState),
            // A dialogue waiting for the pilot's answer holds the other features' prompts
            // (issue #201); without a mic seam (tests) nothing is ever held.
            // Only while the dialogue listens: while it still speaks its own question the hold
            // would defer that very question (EGLL 2026-11-01 16:01, voice commands dead).
            new DialogueHoldRule(() => mic is { IsBorrowed: true, IsListening: true }),
            // Cockpit speech waits while ATC transmits (2026-12-19, off by default); without
            // the radio watch or the options (tests) nothing is ever held.
            new AtcTransmittingRule(
                () => atcRadio is not null && sayIntentions?.CurrentValue is { Enabled: true, WaitForAtcBeforeSpeaking: true },
                () => atcRadio?.JudgeTalk() ?? SayIntentions.AtcTalk.Unknown,
                OnAtcWaitReleased,
                lastAtcText: () => atcRadio?.LastAtcTextUtc,
                policy: () => AtcWaitPolicy.From(sayIntentions?.CurrentValue),
                // No line waits for ATC that the pilot cannot hear (rc.21, DB; off by default).
                audible: atcAudible is null ? null : atcAudible.Read),
        ]);
        _store.Update(s => s with { Enabled = options.CurrentValue.Enabled });
        _pump = Task.Run(PumpAsync);
    }

    public event Action<SpeechArbiterEvent>? Observed;

    /// <summary>A line that waited for ATC is let go: one <c>speech.atc-wait</c> event.</summary>
    private void OnAtcWaitReleased(AtcWaitRelease release)
    {
        var request = release.Request;
        // A reply that reaches its own short limit (3 s) is the rule at work, not a warning.
        if (release.Outcome == "max-wait" && release.LineKind != SpeechLineKind.Reply)
        {
            _logger.LogWarning(
                "Speech {Tag} waited {Seconds:0.0} s for ATC and the frequency is still busy — spoken anyway",
                request.Tag ?? "(untagged)", release.Waited.TotalSeconds);
        }

        _eventLog.Record("speech.atc-wait", new
        {
            priority = request.Priority.ToString(),
            tag = request.Tag,
            text = request.Text,
            waitedMs = (int)release.Waited.TotalMilliseconds,
            outcome = release.Outcome,
            basis = release.Basis,
            atcTextDuringWait = release.AtcTextDuringWait,
            // rc.21, DA: who the radio was busy with, and what kind of line waited.
            radioState = release.RadioState == SayIntentions.AtcRadioState.AtcToUs ? "atcToUs" : "otherTraffic",
            lineKind = SpeechLineKinds.EventName(release.LineKind),
            // rc.21, DB: could the pilot hear ATC, and how the app knows.
            atcAudible = release.AtcAudible,
            audibleBasis = release.AudibleBasis,
        });
    }

    public Task<SpeechOutcome> EnqueueAsync(SpeechRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Text))
        {
            return Task.FromResult(SpeechOutcome.Dropped);
        }

        if (_disposed == 1 || !_options.CurrentValue.Enabled)
        {
            Raise(SpeechEventKind.Dropped, request.Priority, request.Tag, request.Text,
                _disposed == 1 ? "shutdown" : "speech pillar disabled");
            return Task.FromResult(SpeechOutcome.Dropped);
        }

        ArbiterItem item;
        bool preempt;
        lock (_gate)
        {
            // Re-checked under the lock: Dispose drains the core under the same lock after
            // setting the flag, so an item admitted here is either processed or drained —
            // never stranded with an unresolved Completion.
            if (_disposed == 1)
            {
                Raise(SpeechEventKind.Dropped, request.Priority, request.Tag, request.Text, "shutdown");
                return Task.FromResult(SpeechOutcome.Dropped);
            }

            item = _core.Enqueue(request, DateTimeOffset.UtcNow, cancellationToken, out preempt);
            if (preempt)
            {
                _renderCts?.Cancel();
            }
        }

        Raise(SpeechEventKind.Enqueued, request.Priority, request.Tag, request.Text, null);
        try
        {
            _signal.Release();
        }
        catch (ObjectDisposedException)
        {
            // Shutdown raced the enqueue; the item was drained and resolved by Dispose.
        }
        PublishStatus();
        return item.Completion.Task;
    }

    public Task<SpeechOutcome> SpeakAsync(
        string text,
        SpeechPriority priority = SpeechPriority.Normal,
        CancellationToken cancellationToken = default)
        => EnqueueAsync(new SpeechRequest(text, priority), cancellationToken);

    /// <inheritdoc/>
    public void SpeakTest(string text)
        => _ = EnqueueAsync(new SpeechRequest(text, SpeechPriority.Normal, Tag: "test"));

    public void Dispose()
    {
        // Idempotent: shutdown may dispose explicitly (to silence audio early) and the host
        // container disposes again afterwards.
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _shutdown.Cancel();
        lock (_gate)
        {
            _renderCts?.Cancel();
        }

        _signal.Release();
        try
        {
            _pump.Wait(DisposeWait);
        }
        catch (AggregateException)
        {
            // Pump exceptions were already logged inside.
        }

        IReadOnlyList<ArbiterItem> drained;
        lock (_gate)
        {
            drained = _core.Drain();
        }

        foreach (var item in drained)
        {
            item.Request.Stream?.Close(aborted: true);
            item.Completion.TrySetResult(SpeechOutcome.Dropped);
        }

        _shutdown.Dispose();
        _signal.Dispose();
    }

    private async Task PumpAsync()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                TimeSpan wait;
                lock (_gate)
                {
                    wait = _core.DeferredCount > 0 ? DeferPoll : Timeout.InfiniteTimeSpan;
                }

                try
                {
                    await _signal.WaitAsync(wait, _shutdown.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                while (!_shutdown.IsCancellationRequested)
                {
                    ArbiterTakeResult take;
                    lock (_gate)
                    {
                        take = _core.TakeNext(BuildContext(), DateTimeOffset.UtcNow);
                    }

                    HandleDisposals(take.Disposals);
                    if (take.Next is null)
                    {
                        break;
                    }

                    await RenderOneAsync(take.Next).ConfigureAwait(false);
                }

                PublishStatus();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Speech pump crashed — speech is dead until restart");
        }
    }

    private async Task RenderOneAsync(ArbiterItem item)
    {
        var request = item.Request;
        CancellationTokenSource renderCts;
        lock (_gate)
        {
            var preemptedBeforeStart = _core.BeginRender(item);
            renderCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, item.CallerToken);
            _renderCts = renderCts;
            if (preemptedBeforeStart)
            {
                // A Critical arrived between dequeue and here — skip straight to the
                // cancellation path rather than starting a synth we'd immediately abandon.
                renderCts.Cancel();
            }
        }

        Raise(SpeechEventKind.Dequeued, request.Priority, request.Tag, request.Text, null);
        _lastRendered = request.Tag ?? "(untagged)";
        _store.Update(s => s with { NowPlaying = request.Text });

        SpeechOutcome? outcome;
        try
        {
            renderCts.Token.ThrowIfCancellationRequested();

            if (request.Stream is { } stream)
            {
                // A streamed item (issue #147): its segments are spoken one after another
                // inside this one slot, so nothing at its priority or below gets between them.
                var segments = await RenderStreamAsync(item, stream, renderCts.Token).ConfigureAwait(false);
                if (segments < 0)
                {
                    outcome = SpeechOutcome.Dropped;
                    Raise(SpeechEventKind.Dropped, request.Priority, request.Tag, request.Text, "no longer valid");
                }
                else
                {
                    outcome = SpeechOutcome.Spoken;
                    Raise(SpeechEventKind.Spoken, request.Priority, request.Tag, request.Text,
                        $"stream — {segments} segment(s)");
                }
            }
            else
            {
                var heard = await SynthesizeAndPlayAsync(
                    request, request.Text, cacheable: true, withChime: true, onAudioStart: null, renderCts.Token)
                    .ConfigureAwait(false);

                // Total synthesis failure means silence, not an error — the utterance is done
                // either way and the queue moves on (router already logged the loss).
                outcome = SpeechOutcome.Spoken;
                Raise(SpeechEventKind.Spoken, request.Priority, request.Tag, request.Text,
                    heard ? null : "silent — no TTS provider available");
            }
        }
        catch (OperationCanceledException)
        {
            CancelDisposition disposition;
            lock (_gate)
            {
                disposition = _core.HandleCancelled(item);
            }

            switch (disposition)
            {
                case CancelDisposition.Restarted:
                    Raise(SpeechEventKind.Preempted, request.Priority, request.Tag, request.Text, null);
                    Raise(SpeechEventKind.Requeued, request.Priority, request.Tag, request.Text,
                        "pre-empted (Normal) — restarting");
                    _signal.Release();
                    outcome = null; // Still pending — do not resolve the caller task.
                    break;

                case CancelDisposition.Superseded:
                    Raise(SpeechEventKind.Preempted, request.Priority, request.Tag, request.Text, null);
                    Raise(SpeechEventKind.Dropped, request.Priority, request.Tag, request.Text, "pre-empted");
                    outcome = SpeechOutcome.Superseded;
                    break;

                default:
                    Raise(SpeechEventKind.Dropped, request.Priority, request.Tag, request.Text, "cancelled");
                    outcome = SpeechOutcome.Dropped;
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Speech render failed");
            Raise(SpeechEventKind.Failed, request.Priority, request.Tag, request.Text, ex.Message);
            outcome = SpeechOutcome.Failed;
        }
        finally
        {
            lock (_gate)
            {
                _core.ClearCurrent();
                if (ReferenceEquals(_renderCts, renderCts))
                {
                    _renderCts = null;
                }
            }

            renderCts.Dispose();
        }

        // Before the caller's task resolves: a producer woken by the outcome must already
        // see whether its stream was cut short.
        request.Stream?.Close(aborted: outcome != SpeechOutcome.Spoken);

        if (outcome is { } terminal)
        {
            item.Completion.TrySetResult(terminal);
        }

        _store.Update(s => s with { NowPlaying = null });
    }

    /// <summary>The roster FO's voice for this utterance, or null (today's FO voice) when the
    /// roster is off, nobody is on duty, the FO has no voice, or the roster throws.</summary>
    private string? FirstOfficerVoiceOrNull()
    {
        try
        {
            return _roster?.Current?.Voice;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "FO roster voice lookup failed — using the configured First Officer voice");
            return null;
        }
    }

    /// <summary>Synthesizes and plays one text in the caller's slot. Returns false when no
    /// TTS provider produced audio (silence — not an error). <paramref name="cacheable"/>
    /// false keeps one-off text out of the TTS disk cache, read and write.</summary>
    private async Task<bool> SynthesizeAndPlayAsync(
        SpeechRequest request, string text, bool cacheable, bool withChime, Action? onAudioStart,
        CancellationToken token)
    {
        // Normalized BEFORE synthesis so the TTS cache key matches prewarmed phrases and
        // "FL350" is never read as "Florida 350".
        var spoken = Core.Speech.Phraseology.Normalize(text);

        // Speaker role → (voice, intercom decision). A role with no configured voice
        // falls back to the FO voice, announced once per role rather than per utterance.
        // The roster FO's own voice (issue #194) rides the same voice-override slot the role
        // voices use — a provider-prefixed id must promote its provider in the chain, which
        // only this slot does; the accent selector below stays the ground crew's.
        var roleVoice = RoleVoiceResolver.Resolve(request.Role, _voices.CurrentValue, FirstOfficerVoiceOrNull());
        if (roleVoice.FellBackToFoVoice && _roleFallbackLogged.Add(request.Role))
        {
            _logger.LogInformation(
                "No voice configured for role {Role} — using the First Officer voice",
                request.Role);
        }

        // Accent localization (issue #53): a per-provider selector so Google can carry a
        // Chirp locale voice while local providers keep a voice they actually have.
        var accentSelector = _accents?.ProviderVoiceSelector(request.Role);
        TtsAudio? audio;
        using (cacheable ? null : TtsDiskCache.Bypass())
        {
            audio = await _router
                .SynthesizeAsync(spoken, token, roleVoice.VoiceOverride, accentSelector)
                .ConfigureAwait(false);
        }

        if (audio is null)
        {
            return false;
        }

        // Chime then speech, back-to-back in this one slot — synthesized FIRST so the
        // chime never leads a synth stall, and skipped entirely when there is no voice
        // to follow it. A failed chime never blocks the utterance.
        if (withChime && !string.IsNullOrWhiteSpace(request.Chime))
        {
            try
            {
                // The cabin chime goes through its one seam (the synthesized chime, or
                // ProSim's own); this slot already waited for ATC, so the chime does not.
                if (_cabinChime is not null && string.Equals(request.Chime!.Trim(), "cabin", StringComparison.OrdinalIgnoreCase))
                {
                    await _cabinChime.RingAsync(request.Tag ?? "speech", token, waitForAtc: false).ConfigureAwait(false);
                }
                else
                {
                    await _playback.PlayChimeAsync(request.Chime!, token, request.Tag ?? "speech").ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Chime {Chime} failed", request.Chime);
            }
        }

        // The end-to-end turn clock closes here: this is the one place every FO line passes
        // right before the first audio reaches the device (streamed segments included).
        _turns?.AudioStarted(DateTimeOffset.UtcNow);
        onAudioStart?.Invoke();
        await _playback.PlayAsync(audio.WavBytes, token, roleVoice.IntercomOverride).ConfigureAwait(false);
        return true;
    }

    /// <summary>Speaks a streamed item's segments in order until the producer completes the
    /// stream. Returns the number spoken, or −1 when the item's validity predicate went false
    /// between segments. Cancellation (a Critical, shutdown, the caller) throws out to the
    /// normal cancellation path, where a stream always ends — it is never restarted.</summary>
    private async Task<int> RenderStreamAsync(ArbiterItem item, StreamedUtterance stream, CancellationToken token)
    {
        var request = item.Request;
        var spoken = 0;
        DateTimeOffset? heldSince = null;
        while (true)
        {
            // Owner decision D3: a High callout is spoken between two sentences (and while
            // the stream waits for its next one) instead of behind the whole narration.
            await RenderInterjectionsAsync(token).ConfigureAwait(false);

            // A dialogue listens for the captain's answer (2026-12-19). Flight of 2026-12-15:
            // the de-icing question was spoken between two sentences of a narration, the
            // narration went on, and the 12 s answer window - which does not count the time
            // the First Officer speaks - stayed open until the 60 s hard cap of the
            // microphone. The narration now waits between two sentences while the dialogue
            // listens, and the speech status is clear so the window counts. Only with a
            // sentence ready: a stream with nothing to say is not held (the narrator's
            // stall rule reads the starved time).
            if (_mic is { IsBorrowed: true, IsListening: true } && stream.Reader.CanPeek && stream.Reader.TryPeek(out _))
            {
                if (heldSince is null)
                {
                    heldSince = DateTimeOffset.UtcNow;
                    _store.Update(s => s with { NowPlaying = null });
                }

                await Task.Delay(StreamPoll, token).ConfigureAwait(false);
                continue;
            }

            if (heldSince is { } since)
            {
                heldSince = null;
                _eventLog.Record("speech.stream-held", new
                {
                    tag = request.Tag,
                    heldMs = (long)(DateTimeOffset.UtcNow - since).TotalMilliseconds,
                    by = "dialogue-listening",
                });
            }

            if (!stream.Reader.TryRead(out var segment))
            {
                // Nothing is audible while the stream waits for its next sentence.
                _store.Update(s => s.NowPlaying is null ? s : s with { NowPlaying = null });
                stream.MarkStarved(DateTimeOffset.UtcNow);
                using var poll = CancellationTokenSource.CreateLinkedTokenSource(token);
                poll.CancelAfter(StreamPoll);
                try
                {
                    if (!await stream.Reader.WaitToReadAsync(poll.Token).ConfigureAwait(false))
                    {
                        return spoken; // Completed and drained.
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    // Poll tick: look for a High callout, then wait again.
                }

                continue;
            }

            stream.MarkFed();
            token.ThrowIfCancellationRequested();
            if (item.IsInvalid())
            {
                return -1;
            }

            if (string.IsNullOrWhiteSpace(segment.Text))
            {
                continue;
            }

            _store.Update(s => s with { NowPlaying = segment.Text });
            var first = spoken == 0;
            await SynthesizeAndPlayAsync(
                request, segment.Text, segment.Cacheable, withChime: first,
                onAudioStart: first ? () => stream.MarkFirstAudio(DateTimeOffset.UtcNow) : null, token)
                .ConfigureAwait(false);
            spoken++;
            stream.MarkSpoken(segment.Text);
            Raise(SpeechEventKind.Segment, request.Priority, request.Tag, segment.Text,
                segment.Cacheable ? null : "llm");
        }
    }

    /// <summary>Speaks every queued High (or Critical) item, in priority order, inside the
    /// current streamed item's slot. If the stream itself is cut while one is playing, that
    /// callout goes with it and the cancellation propagates.</summary>
    private async Task RenderInterjectionsAsync(CancellationToken streamToken)
    {
        while (true)
        {
            ArbiterTakeResult take;
            lock (_gate)
            {
                // Checked under the lock: a Critical is enqueued and the stream is cancelled
                // in one locked step, so a Critical is never taken here as an "interjection"
                // (it would be cut with the stream it is pre-empting).
                streamToken.ThrowIfCancellationRequested();
                take = _core.TakeNext(BuildContext(), DateTimeOffset.UtcNow, SpeechPriority.High);
            }

            HandleDisposals(take.Disposals);
            if (take.Next is not { } item)
            {
                return;
            }

            var request = item.Request;
            Raise(SpeechEventKind.Dequeued, request.Priority, request.Tag, request.Text, "between stream segments");

            SpeechOutcome outcome;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(streamToken, item.CallerToken);
            try
            {
                if (request.Stream is not null)
                {
                    // A stream inside a stream is not supported; nothing produces one today.
                    request.Stream.Close(aborted: true);
                    outcome = SpeechOutcome.Dropped;
                    Raise(SpeechEventKind.Dropped, request.Priority, request.Tag, request.Text, "nested stream");
                }
                else
                {
                    var heard = await SynthesizeAndPlayAsync(
                        request, request.Text, cacheable: true, withChime: true, onAudioStart: null, cts.Token)
                        .ConfigureAwait(false);
                    outcome = SpeechOutcome.Spoken;
                    Raise(SpeechEventKind.Spoken, request.Priority, request.Tag, request.Text,
                        heard ? null : "silent — no TTS provider available");
                }
            }
            catch (OperationCanceledException) when (streamToken.IsCancellationRequested)
            {
                Raise(SpeechEventKind.Preempted, request.Priority, request.Tag, request.Text, null);
                Raise(SpeechEventKind.Dropped, request.Priority, request.Tag, request.Text, "pre-empted");
                item.Completion.TrySetResult(SpeechOutcome.Superseded);
                throw;
            }
            catch (OperationCanceledException)
            {
                outcome = SpeechOutcome.Dropped;
                Raise(SpeechEventKind.Dropped, request.Priority, request.Tag, request.Text, "cancelled");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Speech render failed");
                Raise(SpeechEventKind.Failed, request.Priority, request.Tag, request.Text, ex.Message);
                outcome = SpeechOutcome.Failed;
            }

            item.Completion.TrySetResult(outcome);
        }
    }

    private void HandleDisposals(IReadOnlyList<ArbiterDisposal> disposals)
    {
        foreach (var disposal in disposals)
        {
            var request = disposal.Item.Request;
            Raise(disposal.Kind, request.Priority, request.Tag, request.Text, disposal.Reason,
                disposal.Kind == SpeechEventKind.Expired ? disposal.Item : null);
            if (disposal.Outcome is { } outcome)
            {
                // A streamed item that never got to speak: tell its producer to stop.
                request.Stream?.Close(aborted: true);
                disposal.Item.Completion.TrySetResult(outcome);
            }
        }
    }

    private SpeechContext BuildContext()
    {
        var snapshot = _flight.Snapshot().Data;
        return new SpeechContext(
            _flight.CurrentPhase,
            snapshot?.AltitudeFt ?? 0,
            snapshot?.IsValid ?? false);
    }

    /// <summary>What kept an expired item waiting: the rule that deferred it, else the line
    /// that was being spoken before the queue reached it (2026-12-19, telemetry only).</summary>
    internal static string? HeldBy(ArbiterItem item, string? lastRendered)
        => item.DeferredBy is { } rule ? "rule:" + rule
            : lastRendered is not null ? "speech:" + lastRendered
            : null;

    private void Raise(SpeechEventKind kind, SpeechPriority priority, string? tag, string text, string? reason, ArbiterItem? expired = null)
    {
        var evt = new SpeechArbiterEvent(kind, priority, tag, text, reason);
        // The phraseology pass runs again here (cheap, idempotent) so a probe can read what
        // the voice was actually given — null when the line was spoken as written. A streamed
        // sentence (speech.segment) carries it too since 2026-11-14: the segment's text is the
        // model's own, and whether "taxiway L I closed" reached the voice as letters could not
        // be read from the session.
        var spoken = kind is SpeechEventKind.Spoken or SpeechEventKind.Segment ? Core.Speech.Phraseology.Normalize(text) : null;
        _eventLog.Record("speech." + kind.ToString().ToLowerInvariant(), new
        {
            priority = priority.ToString(),
            tag,
            text,
            reason,
            spoken = spoken is not null && !string.Equals(spoken, text, StringComparison.Ordinal) ? spoken : null,
            // speech.expired only (2026-12-19): how long it waited, behind what, and whether
            // it ever started. Null on every other speech event.
            queuedMs = expired is null ? (int?)null : (int)Math.Max(0, (DateTimeOffset.UtcNow - expired.EnqueuedAtUtc).TotalMilliseconds),
            heldBy = expired is null ? null : HeldBy(expired, _lastRendered),
            started = expired is null ? (bool?)null : expired.Starts > 0,
        });

        if (kind is SpeechEventKind.Spoken or SpeechEventKind.Segment or SpeechEventKind.Dropped or SpeechEventKind.Expired
            or SpeechEventKind.Suppressed or SpeechEventKind.Failed or SpeechEventKind.Deferred)
        {
            var view = new UtteranceView(
                DateTimeOffset.UtcNow, text, priority.ToString(), tag ?? "", kind.ToString());
            _store.Update(s => s with
            {
                RecentUtterances = [view, .. s.RecentUtterances.Take(RecentUtterancesKept - 1)],
            });
        }

        try
        {
            Observed?.Invoke(evt);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Speech observer threw");
        }
    }

    private void PublishStatus()
    {
        var options = _options.CurrentValue;
        int depth;
        lock (_gate)
        {
            depth = _core.QueueDepth + _core.DeferredCount;
        }

        var sterile = SterileCockpitRule.IsSterile(options, BuildContext());
        _store.Update(s => s with
        {
            Enabled = options.Enabled,
            QueueDepth = depth,
            SterileCockpit = sterile,
        });
    }
}
