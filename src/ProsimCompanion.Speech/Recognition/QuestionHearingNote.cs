using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Speech.Recognition;

/// <summary>
/// "Can the FO hear the answer to the question just asked?" (rc.19, 2026-12-15;
/// <c>speech.questionHearingNote</c>, off by default). 2026-12-14: the de-icing question was
/// asked at 20:51:39Z with listening paused since 20:40:39Z, and the walkaround "Confirm?"
/// one second after a pause; both went unanswered with no word why.
/// <para>Every FO question asks <see cref="Take"/> after its prompt and says the line it
/// returns: <see cref="NoInputLine"/> while the microphone gives no input (the
/// <c>asr.no-input</c> episode of the LAN recognizer, mirrored on
/// <see cref="SpeechStatusSnapshot.MicNoInput"/>) - once per episode; else nothing.</para>
/// <para><see cref="PausedLine"/> is not said with the question since 2026-12-19. A captain
/// who uses the listening toggle as push-to-talk (<c>speech.toggleListening</c> on a Stream
/// Deck button) has listening paused all the time, so the line followed every question
/// (flights of 2026-12-15). Now the question starts a wait of <see cref="PausedDelay"/>:
/// the line is said once, alone, when listening was paused for the whole of that time —
/// no press of the toggle since the question — and the question was not settled
/// (<see cref="Settle"/>).</para>
/// </summary>
public sealed class QuestionHearingNote : IDisposable
{
    public const string PausedLine = "Listening is paused.";
    public const string NoInputLine = "I can't hear you — check the microphone.";

    /// <summary>The speech tag of the late <see cref="PausedLine"/>.</summary>
    public const string Tag = "fo.hearing-note";

    /// <summary>How long a question waits, with listening paused and no press of the toggle,
    /// before the First Officer says <see cref="PausedLine"/>.</summary>
    public static readonly TimeSpan PausedDelay = TimeSpan.FromSeconds(20);

    private readonly Arbiter.ISpeechArbiter? _arbiter;
    private readonly object _gate = new();
    private CancellationTokenSource? _pending;
    private string? _pendingTopic;

    /// <summary>The wait; a test seam.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <summary>The last wait started; internal for tests (awaited there).</summary>
    internal Task LastWait { get; private set; } = Task.CompletedTask;

    private readonly SpeechStatusStore _status;
    private readonly IOptionsMonitor<SpeechOptions> _options;
    private readonly JsonlEventLog _eventLog;
    private readonly IDisposable _watch;
    private int _saidThisEpisode;

    public QuestionHearingNote(
        SpeechStatusStore status, IOptionsMonitor<SpeechOptions> options, JsonlEventLog eventLog,
        Arbiter.ISpeechArbiter? arbiter = null)
    {
        _arbiter = arbiter;
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(eventLog);
        _status = status;
        _options = options;
        _eventLog = eventLog;

        // The episode ends when the input is back: the next episode gets its own line.
        _watch = status.Observe(s =>
        {
            if (!s.MicNoInput)
            {
                Volatile.Write(ref _saidThisEpisode, 0);
            }

            // A press of the toggle: the captain is answering (or can) — no late line.
            if (!s.ListeningPaused)
            {
                CancelPending(topic: null);
            }
        });
    }

    public void Dispose()
    {
        CancelPending(topic: null);
        _watch.Dispose();
    }

    /// <summary>The question with this topic was answered, withdrawn or given up: its late
    /// <see cref="PausedLine"/> is not said.</summary>
    public void Settle(string topic)
    {
        ArgumentNullException.ThrowIfNull(topic);
        CancelPending(topic);
    }

    private void CancelPending(string? topic)
    {
        CancellationTokenSource? cancel;
        lock (_gate)
        {
            if (_pending is null || (topic is not null && !string.Equals(topic, _pendingTopic, StringComparison.Ordinal)))
            {
                return;
            }

            cancel = _pending;
            _pending = null;
            _pendingTopic = null;
        }

        cancel.Cancel();
        cancel.Dispose();
    }

    private void StartPausedWait(string topic)
    {
        if (_arbiter is null)
        {
            return;
        }

        var cancel = new CancellationTokenSource();
        CancellationTokenSource? previous;
        lock (_gate)
        {
            previous = _pending;
            _pending = cancel;
            _pendingTopic = topic;
        }

        previous?.Cancel();
        previous?.Dispose();
        LastWait = PausedWaitAsync(topic, cancel);
    }

    private async Task PausedWaitAsync(string topic, CancellationTokenSource cancel)
    {
        try
        {
            await Delay(PausedDelay, cancel.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        lock (_gate)
        {
            if (!ReferenceEquals(_pending, cancel))
            {
                return; // settled, pressed or replaced in the same instant
            }

            _pending = null;
            _pendingTopic = null;
        }

        cancel.Dispose();
        if (!_options.CurrentValue.QuestionHearingNote || !_status.Snapshot().ListeningPaused)
        {
            return;
        }

        _eventLog.Record("voice.question-unheard", new
        {
            topic,
            reason = "paused",
            said = PausedLine,
            delayed = true,
            waitedMs = (int)PausedDelay.TotalMilliseconds,
        });
        _ = _arbiter!.EnqueueAsync(new Arbiter.SpeechRequest(
            PausedLine, Arbiter.SpeechPriority.High, Ttl: TimeSpan.FromSeconds(15),
            IsStillValid: () => _status.Snapshot().ListeningPaused, Tag: Tag));
    }

    /// <summary>Why the FO cannot hear right now: "no-input", "paused", or null. Pure over
    /// the snapshot; the web card reads the same rule.</summary>
    public static string? Reason(SpeechStatusSnapshot status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return status.MicNoInput ? "no-input" : status.ListeningPaused ? "paused" : null;
    }

    /// <summary>The line to say after the question with this topic, or null. Records one
    /// <c>voice.question-unheard</c> event per question asked while the FO cannot hear.
    /// While listening is paused it returns no line and starts the wait for the late
    /// <see cref="PausedLine"/> (<c>noteDeferred</c> on the event).</summary>
    public string? Take(string topic)
    {
        if (!_options.CurrentValue.QuestionHearingNote)
        {
            return null;
        }

        var status = _status.Snapshot();
        var reason = Reason(status);
        if (reason is null)
        {
            return null;
        }

        string? line;
        if (reason == "no-input")
        {
            // Once per episode; a later question in the same episode still gets the paused
            // line when listening is paused too, else nothing more.
            line = Interlocked.Exchange(ref _saidThisEpisode, 1) == 0 ? NoInputLine : null;
        }
        else
        {
            line = null;
        }

        // The paused line comes late, and only when nothing was said now.
        var deferred = line is null && status.ListeningPaused && _arbiter is not null;
        _eventLog.Record("voice.question-unheard", new { topic, reason, said = line, noteDeferred = deferred ? (bool?)true : null });
        if (deferred)
        {
            StartPausedWait(topic);
        }

        return line;
    }
}
