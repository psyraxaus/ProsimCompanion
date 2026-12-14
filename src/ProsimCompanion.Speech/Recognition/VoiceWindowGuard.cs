using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Speech.Recognition;

/// <summary>One repair by the watchdog.</summary>
/// <param name="Awaiting">What wanted the window ("checklist: Fuel Quantity", "dialogue", "idle").</param>
/// <param name="ClosedForMs">How long it had been without one.</param>
/// <param name="Reason">"window-closed" or "engine-not-listening".</param>
/// <param name="Reopened">What was opened ("checklist", "dialogue", "idle"); null for the engine.</param>
public sealed record VoiceWindowRecovery(string Awaiting, int ClosedForMs, string Reason, string? Reopened);

/// <summary>
/// The way back when voice recognition is stuck (LGTS 2026-12-12 on rc.16: the listening
/// window was closed while the Cockpit Preparation checklist waited on "Fuel Quantity";
/// pause and resume could not help, and only an app restart brought voice back). Three
/// things, all over <see cref="UtteranceRouter.ReestablishWindow"/> - the one answer to
/// "which window should be open now":
/// <list type="bullet">
/// <item>a watchdog: something wants a window (a checklist item, a borrowed listen, the idle
/// grammar) and none has been open for <see cref="RecoverAfter"/> - it is opened again,
/// <c>voice.window-recovered {awaiting, closedForMs, reason}</c>. It must never fire in
/// normal running: between two checklist items, while a dialogue speaks, while the FO
/// speaks, while the pilot paused voice or holds the ATC PTT, nothing is wanted;</item>
/// <item>"resume voice" always puts the right window back, not only the engine state;</item>
/// <item>"Reset voice" (web button, <c>speech.resetListening</c>): drops a stuck borrow,
/// clears the pause, opens the right window, <c>voice.reset {by}</c>.</item>
/// </list>
/// </summary>
public sealed class VoiceWindowGuard : Core.Hosting.IStartupModule, IVoiceResetControl, IDisposable
{
    /// <summary>How long a wanted window may be missing before the watchdog opens it.</summary>
    public static TimeSpan RecoverAfter { get; } = TimeSpan.FromSeconds(3);

    /// <summary>Longest the FO's own speech holds the watchdog back - a "now playing" that
    /// never clears must not disarm it (the rule of <see cref="MicOwnership.MaxSpeechFreeze"/>).</summary>
    public static TimeSpan MaxSpeechHold { get; } = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(1);

    private readonly UtteranceRouter _router;
    private readonly IRecognitionWindow _window;
    private readonly IMicOwnership _mic;
    private readonly SpeechStatusStore _speech;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<VoiceWindowGuard> _logger;
    private readonly IVoiceListeningControl? _listening;
    private readonly RecognitionController? _controller;
    private readonly PushToTalkService? _ptt;
    private readonly object _gate = new();
    private Timer? _timer;
    private DateTimeOffset? _closedSince;
    private DateTimeOffset? _speakingSince;
    private DateTimeOffset? _stalledSince;
    private bool _stallReported;

    public VoiceWindowGuard(
        UtteranceRouter router,
        IRecognitionWindow window,
        IMicOwnership mic,
        SpeechStatusStore speech,
        JsonlEventLog eventLog,
        ILogger<VoiceWindowGuard> logger,
        IVoiceListeningControl? listening = null,
        RecognitionController? controller = null,
        PushToTalkService? ptt = null)
    {
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(mic);
        ArgumentNullException.ThrowIfNull(speech);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _router = router;
        _window = window;
        _mic = mic;
        _speech = speech;
        _eventLog = eventLog;
        _logger = logger;
        _listening = listening;
        _controller = controller;
        _ptt = ptt;
    }

    public void Start()
    {
        if (_controller is not null)
        {
            _controller.Resumed += OnResumed;
        }

        lock (_gate)
        {
            _timer ??= new Timer(_ => Tick(), null, TickEvery, TickEvery);
        }
    }

    public void Dispose()
    {
        if (_controller is not null)
        {
            _controller.Resumed -= OnResumed;
        }

        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void Tick()
    {
        try
        {
            ProcessTick(DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Voice window watchdog tick failed");
        }
    }

    /// <summary>"Resume voice": the right window, whatever state the pause was left in.</summary>
    public void OnResumed()
    {
        try
        {
            var opened = _router.ReestablishWindow();
            _logger.LogInformation("Voice resumed: listening window {Window}", opened ?? "not wanted now");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Restoring the listening window at resume failed");
        }
    }

    /// <summary>The watchdog's rule, one sample - pure but for the repair itself, so tests
    /// drive it with their own clock. Returns the repair it made; null in every normal tick.</summary>
    public VoiceWindowRecovery? ProcessTick(DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            var speaking = _speech.Snapshot().NowPlaying is not null;
            _speakingSince = speaking ? _speakingSince ?? nowUtc : null;
            var heldBySpeech = speaking && nowUtc - _speakingSince!.Value < MaxSpeechHold;
            var standDown = _listening?.Paused == true || _ptt?.AtcPttPressed == true || heldBySpeech;

            var awaiting = _router.WindowWantedFor();
            if (awaiting is null || _window.WindowOpen || standDown)
            {
                _closedSince = null;
            }
            else
            {
                _closedSince ??= nowUtc;
                var closedFor = nowUtc - _closedSince.Value;
                if (closedFor >= RecoverAfter)
                {
                    _closedSince = null;
                    var reopened = _router.ReestablishWindow();
                    return Report(new VoiceWindowRecovery(awaiting, (int)closedFor.TotalMilliseconds, "window-closed", reopened));
                }

                return null;
            }

            // The window is open and wanted, but the engine is not listening: the controller
            // has its own start retry (issue #61); one more reconcile, once per episode.
            if (_controller is { EngineStalled: true } controller && !standDown)
            {
                _stalledSince ??= nowUtc;
                var stalledFor = nowUtc - _stalledSince.Value;
                if (!_stallReported && stalledFor >= RecoverAfter)
                {
                    _stallReported = true;
                    controller.Reevaluate();
                    return Report(new VoiceWindowRecovery(awaiting ?? "none", (int)stalledFor.TotalMilliseconds, "engine-not-listening", null));
                }
            }
            else
            {
                _stalledSince = null;
                _stallReported = false;
            }

            return null;
        }
    }

    private VoiceWindowRecovery Report(VoiceWindowRecovery recovery)
    {
        _logger.LogWarning(
            "Voice window recovered: {Awaiting} had no listening window for {ClosedForMs} ms ({Reason}) - reopened {Reopened}",
            recovery.Awaiting, recovery.ClosedForMs, recovery.Reason, recovery.Reopened ?? "nothing");
        _eventLog.Record("voice.window-recovered", new
        {
            awaiting = recovery.Awaiting,
            closedForMs = recovery.ClosedForMs,
            reason = recovery.Reason,
            reopened = recovery.Reopened,
        });
        return recovery;
    }

    /// <inheritdoc />
    public string Reset(string by)
    {
        var source = string.IsNullOrWhiteSpace(by) ? "unknown" : by.Trim().ReplaceLineEndings(" ");
        string? dropped;
        bool wasPaused;
        string? opened;
        lock (_gate)
        {
            _closedSince = null;
            _stalledSince = null;
            _stallReported = false;
            dropped = (_mic as MicOwnership)?.ResetBorrow();
            wasPaused = _listening?.Paused == true;
        }

        // Outside the gate: clearing the pause raises Resumed, which comes back in here.
        if (wasPaused)
        {
            _listening!.SetPaused(false, "voice-reset");
        }

        opened = _router.ReestablishWindow();
        _controller?.Reevaluate();

        _logger.LogInformation(
            "Voice reset by {By}: window {Window}, dropped borrow {Dropped}, was paused {WasPaused}",
            source, opened ?? "not wanted now", dropped ?? "none", wasPaused);
        _eventLog.Record("voice.reset", new { by = source, window = opened, droppedBorrow = dropped, wasPaused });
        return opened switch
        {
            "checklist" => "Voice reset. Listening for the checklist answer.",
            "idle" => "Voice reset. Listening.",
            "dialogue" => "Voice reset. Listening for the answer.",
            _ => "Voice reset.",
        };
    }
}
