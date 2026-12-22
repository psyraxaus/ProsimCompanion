using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.Cabin;

/// <summary>How one cruise query ended, for the shell and the tests.</summary>
public enum CruiseQueryOutcome
{
    /// <summary>The microphone was borrowed by another dialogue — nothing rang, the shell retries.</summary>
    MicBusy,

    /// <summary>The purser asked and the captain answered (the kind says what with).</summary>
    Replied,

    /// <summary>The purser asked and the window closed in silence.</summary>
    NoReply,

    /// <summary>Shutdown or the shell's cancel while the dialogue ran.</summary>
    Cancelled,

    /// <summary>The question was never spoken (it expired in the speech queue, or the cruise
    /// ended): no answer window was opened and nothing was acknowledged (2026-12-19).</summary>
    NotSpoken,
}

/// <summary>The purser's question after its window closed, for the utterance router: an
/// answer that comes late is still the answer (2026-12-12).</summary>
public interface ICabinLateAnswer
{
    /// <summary>True when <paramref name="heard"/> was taken as the late answer to the purser
    /// (acknowledged, or absorbed after the acknowledgement). False: route it as usual.</summary>
    bool TryTakeLateAnswer(string heard);
}

/// <summary>The dialogue's result: the outcome, what was heard and how it was read.</summary>
public sealed record CruiseQueryResult(CruiseQueryOutcome Outcome, string? Heard, CruiseReplyKind Kind);

/// <summary>
/// The purser's cruise query dialogue (Prosim2FO "Prompt F"): borrow the mic, ring and wait
/// for CAB (the shell's chime + latch-or-grace, handed in as a step so this class owns no
/// datarefs), ask in the purser voice, listen for the captain's free reply, acknowledge. The
/// mic is borrowed the way the hails borrow it (<see cref="IMicOwnership"/>): routing stands
/// down, a running checklist holds and resumes on release. With the LAN transcriber the
/// window is free-form (the raw sentence reaches the classifier untouched); on the offline
/// closed-grammar engine the window carries <see cref="CabinCruiseQueryCore.OfflineGrammar"/>
/// instead, so "on time" and "light chop" still work there. Speech and session events only —
/// the reply is never parsed into the aircraft, a radio or GSX.
/// </summary>
public sealed class CabinCruiseQueryDialogue : ICabinLateAnswer
{
    public const string QueryEvent = "cabin.cruise-query";
    public const string ReplyEvent = "cabin.cruise-reply";

    /// <summary>The question was not spoken, so no window was opened (2026-12-19).</summary>
    public const string UnspokenEvent = "cabin.cruise-query-unspoken";

    /// <summary>The call was not made because the speech queue was not quiet (rc.22, EE):
    /// no chime, the caller tries again later.</summary>
    public const string DeferredEvent = "cabin.cruise-query-deferred";

    /// <summary>How long the call waits for the speech queue to be quiet before it gives up
    /// for now. The chime rings only when the question can be spoken next (flight of
    /// 2026-12-22: the chime rang, the question waited 88 s behind a briefing and expired -
    /// a chime with no call).</summary>
    public TimeSpan QuietWait { get; set; } = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan QuietPoll = TimeSpan.FromMilliseconds(250);
    public const string Tag = "cabin.cruise-query";

    /// <summary>How long after a window that closed in silence an answer is still the answer
    /// (with <c>cabin.cruiseQueryLateAnswer</c> on).</summary>
    public static TimeSpan LateAnswerWindow { get; } = TimeSpan.FromSeconds(120);

    private readonly object _lateGate = new();
    private readonly TimeProvider _time;
    private DateTimeOffset? _lateFromUtc;   // the silent close; null = no late window
    private bool _lateAnswered;

    private readonly IMicOwnership _mic;
    private readonly ISpeechArbiter _arbiter;
    private readonly IOptionsMonitor<CabinOptions> _options;
    private readonly IFlightPhaseSource _flight;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<CabinCruiseQueryDialogue> _logger;
    private readonly IRecognitionWindow? _window;
    private readonly Checklists.ChecklistActivity? _checklist;
    private readonly Core.State.SpeechStatusStore? _speech;

    public CabinCruiseQueryDialogue(
        IMicOwnership mic,
        ISpeechArbiter arbiter,
        IOptionsMonitor<CabinOptions> options,
        IFlightPhaseSource flight,
        JsonlEventLog eventLog,
        ILogger<CabinCruiseQueryDialogue> logger,
        IRecognitionWindow? window = null,
        Checklists.ChecklistActivity? checklist = null,
        TimeProvider? time = null,
        Core.State.SpeechStatusStore? speech = null)
    {
        _checklist = checklist;
        _speech = speech;
        _time = time ?? TimeProvider.System;
        ArgumentNullException.ThrowIfNull(mic);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(flight);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _mic = mic;
        _arbiter = arbiter;
        _options = options;
        _flight = flight;
        _eventLog = eventLog;
        _logger = logger;
        _window = window;
    }

    /// <summary>Runs the whole exchange. <paramref name="ringAndWait"/> is the shell's chime +
    /// CAB wait, run only once the mic is ours — a busy mic must not ring the cabin.</summary>
    public async Task<CruiseQueryResult> RunAsync(Func<CancellationToken, Task> ringAndWait, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ringAndWait);

        // Never into a running spoken checklist (2026-12-12): the caller tries again later,
        // as for a busy microphone.
        if (_checklist?.Busy == true)
        {
            _logger.LogInformation("Purser cruise query deferred — a spoken checklist is running");
            return new CruiseQueryResult(CruiseQueryOutcome.MicBusy, null, CruiseReplyKind.Silence);
        }

        IDisposable borrow;
        try
        {
            borrow = _mic.Borrow("cabin-cruise-query");
        }
        catch (InvalidOperationException)
        {
            _logger.LogInformation("Purser cruise query deferred — another dialogue owns the microphone");
            return new CruiseQueryResult(CruiseQueryOutcome.MicBusy, null, CruiseReplyKind.Silence);
        }

        using (borrow)
        {
            try
            {
                return await RunDialogueAsync(ringAndWait, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new CruiseQueryResult(CruiseQueryOutcome.Cancelled, null, CruiseReplyKind.Silence);
            }
        }
    }

    private async Task<CruiseQueryResult> RunDialogueAsync(Func<CancellationToken, Task> ringAndWait, CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        var freeForm = _window?.FreeFormCapable ?? true;
        var window = TimeSpan.FromSeconds(Math.Max(3, options.CruiseQueryWindowSeconds));

        // The chime belongs to the question: it rings only when the question can be spoken
        // next. A briefing or another line that runs is waited for; when it does not end in
        // time there is no chime and no question now, and the caller tries again later.
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!SpeechIsQuiet())
        {
            if (waited.Elapsed >= QuietWait)
            {
                _eventLog.Record(DeferredEvent, new
                {
                    reason = "speech-busy",
                    waitedSeconds = Math.Round(waited.Elapsed.TotalSeconds, 1),
                    phase = _flight.CurrentPhase.ToString(),
                });
                _logger.LogInformation(
                    "Purser cruise query deferred - the speech queue was not quiet for {Seconds:F0} s (no chime)", waited.Elapsed.TotalSeconds);
                return new CruiseQueryResult(CruiseQueryOutcome.MicBusy, null, CruiseReplyKind.Silence);
            }

            await Task.Delay(QuietPoll, cancellationToken).ConfigureAwait(false);
        }

        await ringAndWait(cancellationToken).ConfigureAwait(false);

        _eventLog.Record(QueryEvent, new
        {
            text = options.CruiseQueryText,
            windowSeconds = (int)window.TotalSeconds,
            freeForm,
            phase = _flight.CurrentPhase.ToString(),
        });
        _logger.LogInformation("Purser cruise query: \"{Text}\" ({Window} s window, free-form {FreeForm})",
            options.CruiseQueryText, (int)window.TotalSeconds, freeForm);

        // Awaited to the terminal outcome so the window opens after the question, not under
        // it. Still valid only in the cruise: a descent that began in the queue drops it.
        // No shelf life (rc.22, EE): the chime rang, so the question is not thrown away
        // for its age - a line that started between the chime and the question is waited for.
        var said = await _arbiter.EnqueueAsync(new SpeechRequest(
            options.CruiseQueryText, SpeechPriority.Normal, Ttl: null,
            IsStillValid: () => _flight.CurrentPhase == FlightPhase.Cruise,
            Tag: Tag, Role: SpeechRole.Purser), cancellationToken).ConfigureAwait(false);

        // 2026-12-15: the question expired behind a 15-segment arrival briefing, the window
        // opened all the same, and the captain's next words (to the First Officer) were
        // taken as the answer to a question nobody heard. The window is for a question that
        // was spoken; an unspoken one ends here — no window, no acknowledgement, no late
        // window.
        if (said != SpeechOutcome.Spoken)
        {
            _eventLog.Record(UnspokenEvent, new { outcome = said.ToString(), phase = _flight.CurrentPhase.ToString() });
            _logger.LogInformation("Purser cruise query was not spoken ({Outcome}) - no answer window", said);
            lock (_lateGate)
            {
                _lateFromUtc = null;
                _lateAnswered = false;
            }

            return new CruiseQueryResult(CruiseQueryOutcome.NotSpoken, null, CruiseReplyKind.Silence);
        }

        var heard = await _mic.ListenAsync(
            freeForm ? [] : CabinCruiseQueryCore.OfflineGrammar, window, cancellationToken).ConfigureAwait(false);
        var kind = CabinCruiseQueryCore.Classify(heard);
        var ack = CabinCruiseQueryCore.Acknowledgement(kind, options);

        _eventLog.Record(ReplyEvent, new { heard, kind = CabinCruiseQueryCore.Name(kind), ack });
        _logger.LogInformation("Purser cruise reply: {Kind} (\"{Heard}\") -> \"{Ack}\"", kind, heard ?? "", ack);

        await _arbiter.EnqueueAsync(new SpeechRequest(
            ack, SpeechPriority.Normal, Ttl: TimeSpan.FromSeconds(45), Tag: Tag, Role: SpeechRole.Purser),
            cancellationToken).ConfigureAwait(false);

        lock (_lateGate)
        {
            // A silent close opens the late window; an answer in time needs none.
            _lateFromUtc = kind == CruiseReplyKind.Silence ? _time.GetUtcNow() : null;
            _lateAnswered = false;
        }

        return new CruiseQueryResult(
            kind == CruiseReplyKind.Silence ? CruiseQueryOutcome.NoReply : CruiseQueryOutcome.Replied, heard, kind);
    }

    /// <summary>Nothing is spoken and nothing waits to be spoken. With no status store (a
    /// test, a build with no speech) the queue counts as quiet.</summary>
    private bool SpeechIsQuiet()
        => _speech?.Snapshot() is not { } status || (string.IsNullOrEmpty(status.NowPlaying) && status.QueueDepth == 0);

    /// <inheritdoc />
    /// <remarks>Only what the reply parser reads as an arrival time or the ride ("Arrival.",
    /// "On time, smooth ahead.") - a "copied" or a command is not a late answer. The first one
    /// gets the purser's acknowledgement; another inside the same window is the rest of the
    /// answer and is absorbed in silence (the flight's answer came as two utterances).</remarks>
    public bool TryTakeLateAnswer(string heard)
    {
        if (!_options.CurrentValue.CruiseQueryLateAnswer || string.IsNullOrWhiteSpace(heard))
        {
            return false;
        }

        var kind = CabinCruiseQueryCore.Classify(heard);
        if (kind is not (CruiseReplyKind.Eta or CruiseReplyKind.Ride or CruiseReplyKind.Both))
        {
            return false;
        }

        bool first;
        int afterMs;
        lock (_lateGate)
        {
            var now = _time.GetUtcNow();
            if (_lateFromUtc is not { } from || now - from > LateAnswerWindow)
            {
                _lateFromUtc = null;
                return false;
            }

            first = !_lateAnswered;
            _lateAnswered = true;
            afterMs = (int)(now - from).TotalMilliseconds;
        }

        var ack = first ? CabinCruiseQueryCore.Acknowledgement(kind, _options.CurrentValue) : "";
        _eventLog.Record(ReplyEvent, new { heard, kind = CabinCruiseQueryCore.Name(kind), ack, late = true, afterWindowMs = afterMs });
        _logger.LogInformation("Purser cruise reply, late by {AfterMs} ms: {Kind} (\"{Heard}\") -> \"{Ack}\"", afterMs, kind, heard, ack);
        if (first)
        {
            _ = _arbiter.EnqueueAsync(new SpeechRequest(
                ack, SpeechPriority.Normal, Ttl: TimeSpan.FromSeconds(45), Tag: Tag, Role: SpeechRole.Purser));
        }

        return true;
    }
}
