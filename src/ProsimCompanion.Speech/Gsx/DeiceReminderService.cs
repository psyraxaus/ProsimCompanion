using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Arbiter;

namespace ProsimCompanion.Speech.Gsx;

/// <summary>
/// The FO's reminders about an unanswered de-icing question (rc.19, 2026-12-15;
/// <c>gsx.deice.remindWhenUnanswered</c>, off by default). 2026-12-14 EFRO: the question went
/// unanswered in freezing precipitation, the timeout recorded "declined", and the Before
/// Start checklist and the pushback request passed without a word.
/// <list type="bullet">
/// <item>A question the store kept open after its timeout (icing conditions) is asked once
/// more when the Before Start checklist starts, and once more when pushback is requested.</item>
/// <item>A question the timeout DID decline gets one line at the pushback request:
/// "De-icing was not requested."</item>
/// </list>
/// Both wait for the FO's line gate first (checklist running, FO away, microphone borrowed,
/// ATC transmitting), so "at the Before Start checklist" is in practice right after it. Nothing
/// here holds the pushback: the sequence does not know this service exists.
/// </summary>
public sealed class DeiceReminderService : Core.Hosting.IStartupModule, IDisposable
{
    /// <summary>The one line after a question the timeout declined. Probed by
    /// <c>deice-reminder</c>; keep the wording stable.</summary>
    public const string NotRequestedLine = "De-icing was not requested.";

    public const string MomentBeforeStart = "beforeStart";
    public const string MomentPushback = "pushback";

    /// <summary>Longest a reminder waits for the line gate before it is dropped: a reminder
    /// ten minutes after its moment is noise.</summary>
    internal static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(10);

    private readonly DeiceRequestStore _deice;
    private readonly SpeechStatusStore _speechStatus;
    private readonly GroundOpsSignals _signals;
    private readonly ISpeechArbiter _arbiter;
    private readonly FoLineGate _gate;
    private readonly IOptionsMonitor<GsxOptions> _options;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<DeiceReminderService> _logger;
    private readonly CancellationTokenSource _stopping = new();
    private IDisposable? _watch;
    private string _lastChecklist = "";

    public DeiceReminderService(
        DeiceRequestStore deice,
        SpeechStatusStore speechStatus,
        GroundOpsSignals signals,
        ISpeechArbiter arbiter,
        FoLineGate gate,
        IOptionsMonitor<GsxOptions> options,
        JsonlEventLog eventLog,
        ILogger<DeiceReminderService> logger)
    {
        ArgumentNullException.ThrowIfNull(deice);
        ArgumentNullException.ThrowIfNull(speechStatus);
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _deice = deice;
        _speechStatus = speechStatus;
        _signals = signals;
        _arbiter = arbiter;
        _gate = gate;
        _options = options;
        _eventLog = eventLog;
        _logger = logger;
    }

    public void Start()
    {
        _watch = _speechStatus.Observe(OnSpeechStatus);
        _signals.PushbackRequested += OnPushbackRequested;
        _signals.DeicePadUnavailable += OnPadUnavailable;
    }

    public void Dispose()
    {
        _watch?.Dispose();
        _signals.PushbackRequested -= OnPushbackRequested;
        _signals.DeicePadUnavailable -= OnPadUnavailable;
        _stopping.Cancel();
    }

    /// <summary>True for the Before Start checklist's name ("Before Start"), not for
    /// "Before Start to the line" style names of other sets.</summary>
    internal static bool IsBeforeStart(string checklist)
        => string.Equals(checklist.Replace(" ", "", StringComparison.Ordinal), "BeforeStart", StringComparison.OrdinalIgnoreCase);

    private void OnSpeechStatus(SpeechStatusSnapshot snapshot)
    {
        var checklist = snapshot.SpokenChecklist ?? "";
        if (string.Equals(checklist, _lastChecklist, StringComparison.Ordinal))
        {
            return;
        }

        _lastChecklist = checklist;
        if (IsBeforeStart(checklist))
        {
            _ = RunAsync(MomentBeforeStart, _stopping.Token);
        }
    }

    private void OnPushbackRequested() => _ = RunAsync(MomentPushback, _stopping.Token);

    private void OnPadUnavailable(string icao) => _ = SayPadUnavailableAsync(_stopping.Token);

    /// <summary>GSX did not take the de-icing request after the pushback
    /// (<c>gsx.deice.location = remotePad</c>): one line, not behind the reminder option —
    /// the captain said yes and the aircraft is not de-iced. Internal for tests.</summary>
    internal async Task SayPadUnavailableAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _arbiter
                .EnqueueAsync(
                    new SpeechRequest(DeiceQuestionPhrases.PadUnavailableLine, SpeechPriority.Normal, Ttl: TimeSpan.FromSeconds(60), Tag: "deice.pad"),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "De-icing pad line failed");
        }
    }

    /// <summary>One moment. Internal for tests: awaited there, fire-and-forget live.</summary>
    internal async Task RunAsync(string moment, CancellationToken cancellationToken)
    {
        try
        {
            // A question the captain put off ("de-icing later") is asked again whatever the
            // option says: the captain asked for it (2026-12-19).
            var snapshot = _deice.Snapshot();
            if (!_options.CurrentValue.Deice.RemindWhenUnanswered && !snapshot.DeferredByCaptain)
            {
                return;
            }

            var questionKeptOpen = snapshot.KeptOpenAfterTimeout && snapshot.Question is not null;
            var timeoutDeclined = moment == MomentPushback
                && snapshot.Asking.Answer is { Accepted: false, Source: "timeout" };
            if (!questionKeptOpen && !timeoutDeclined)
            {
                return;
            }

            // The same deferral as every unprompted FO line: checklist, FO away, microphone,
            // ATC transmitting. A critical phase cannot occur at the stand; if it does, drop.
            var gate = await _gate.WaitAsync(MaxWait, dropWhenCritical: true, cancellationToken).ConfigureAwait(false);
            if (!gate.Clear)
            {
                Record(moment, "dropped", gate.Reason, gate.Waited);
                return;
            }

            // Re-read: the captain may have answered while the line waited.
            if (_deice.Remind(moment) is not null)
            {
                // The store re-raised the question; the shared dialogue voices it
                // (DeiceQuestionPhrases words a reminder as one).
                Record(moment, "question", gate.Reason, gate.Waited);
                return;
            }

            if (moment == MomentPushback && _deice.TakeTimeoutNote())
            {
                Record(moment, "note", gate.Reason, gate.Waited);
                await _arbiter
                    .EnqueueAsync(
                        new SpeechRequest(NotRequestedLine, SpeechPriority.Normal, Ttl: TimeSpan.FromSeconds(30), Tag: "deice.reminder"),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "De-icing reminder at {Moment} failed", moment);
        }
    }

    private void Record(string moment, string kind, string? waitedFor, TimeSpan waited)
    {
        _logger.LogInformation(
            "De-icing reminder at {Moment}: {ReminderKind} (waited {WaitedMs} ms for {WaitedFor})",
            moment, kind, (int)waited.TotalMilliseconds, waitedFor ?? "nothing");
        _eventLog.Record("deice.reminder", new
        {
            moment,
            kind,
            waitedFor,
            waitedMs = (int)waited.TotalMilliseconds,
        });
    }
}
