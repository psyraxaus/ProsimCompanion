using System.Runtime.CompilerServices;

namespace ProsimCompanion.Speech.Arbiter;

/// <summary>One line that waited for ATC and was then let go (the <c>speech.atc-wait</c> event).</summary>
/// <param name="Outcome"><c>released</c> = ATC finished; <c>max-wait</c> = the longest wait
/// ran out and the line was spoken over a busy frequency.</param>
/// <param name="Basis">Why it first waited (<c>lvar</c>, <c>settle</c>, <c>rise-window</c>,
/// <c>text-estimate</c>).</param>
/// <param name="AtcTextDuringWait">rc.20, CJ: an ATC text for this aircraft arrived in the
/// wait (or in the 3 s before it). False = the frequency was busy with other traffic, as far
/// as the app can tell: SayIntentions gives the text late, on 2026-12-18 15.7 s after the
/// audio of a 21 s instruction started. Logging only; the rule does not use it.</param>
public sealed record AtcWaitRelease(SpeechRequest Request, TimeSpan Waited, string Outcome, string Basis, bool AtcTextDuringWait = false);

/// <summary>
/// While ATC transmits on COM1, cockpit speech waits (2026-12-19, option
/// <c>sayIntentions.waitForAtcBeforeSpeaking</c>, off by default). On the flight of 2026-12-18
/// "De-icing complete — packs on, ditching off", "Engine anti-ice off, checked" and the
/// checklist line "Descent Briefing" were spoken while the controller was talking: no speech
/// rule looked at the radio. Deferred, never dropped: the arbiter re-judges deferred items
/// and lets them go, in their order, when ATC has finished; an item's own TTL still counts.
/// No line waits longer than <see cref="MaxDefer"/> in all.
/// <para>What never waits: Critical lines; the flight-path and safety callouts
/// (<see cref="ExemptTags"/>, <see cref="ExemptPrefixes"/>), whatever their priority; and the
/// First Officer's own radio lines (<c>sayintentions.*</c>), which go through the
/// radio-clear gate.</para>
/// </summary>
public sealed class AtcTransmittingRule : ISpeechSuppressionRule
{
    /// <summary>The longest a line waits for ATC in all — the radio-clear gate's own cap.</summary>
    public static readonly TimeSpan MaxDefer = SayIntentions.RadioClearGate.MaxWait;

    /// <summary>Tags that never wait: flight-path and safety callouts. The callout tags are
    /// the ids <c>CalloutsEngine</c> fires with (a census of every High and Critical line,
    /// 2026-12-19).</summary>
    public static readonly IReadOnlyList<string> ExemptTags =
    [
        // Take-off and climb.
        "thrustSet", "hundredKnots", "v1", "rotate", "v2", "positiveClimb",
        // Altitude and approach.
        "oneThousandToGo", "oneThousand", "fiveHundred", "hundredAbove", "minimums",
        // Landing roll.
        "spoilers", "reverseGreen", "decelSpeed",
        // Placard speeds.
        "flapLimit", "flapApproach", "gearLimit",
        // Go-around, the ECAM dialogue, a wrong take-off figure.
        "missedApproach", "abnormal", "fo.gross-error-check",
        // Configuration warnings of the flow monitor.
        "gearStillDown", "flapsNotRetracted", "parkingBrakeWithThrust",
        // The gear call the captain asked for.
        "fo.gear",
        // The First Officer's radio lines without a suffix.
        "sayintentions",
    ];

    /// <summary>Tag prefixes that never wait: the configured altitude callouts, failures and
    /// drills, the engine-failure and rejected-take-off calls, the stabilised-approach calls,
    /// the control hand-over, and the First Officer's own radio lines (they go through the
    /// radio-clear gate).</summary>
    public static readonly IReadOnlyList<string> ExemptPrefixes =
    [
        "altitude:",
        "abnormal:",
        "drill:",
        "efato.",
        "rto.",
        "stabilized:",
        "roles.",
        "sayintentions.",
    ];

    private readonly Func<bool> _enabled;
    private readonly Func<(bool Hold, string Basis)> _atcTalking;
    private readonly Action<AtcWaitRelease>? _released;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<DateTimeOffset?>? _lastAtcText;
    private readonly ConditionalWeakTable<SpeechRequest, Wait> _waits = [];

    /// <param name="enabled">Live "the option is on" accessor.</param>
    /// <param name="atcTalking">Live "ATC is talking now, and why" accessor
    /// (<see cref="SayIntentions.AtcRadioWatch.Judge"/>).</param>
    /// <param name="released">Told once for each line that waited, when it is let go.</param>
    /// <param name="lastAtcText">When the last ATC text for this aircraft was seen
    /// (<see cref="SayIntentions.AtcRadioWatch.LastAtcTextUtc"/>), for the telemetry only.</param>
    public AtcTransmittingRule(
        Func<bool> enabled,
        Func<(bool Hold, string Basis)> atcTalking,
        Action<AtcWaitRelease>? released = null,
        Func<DateTimeOffset>? clock = null,
        Func<DateTimeOffset?>? lastAtcText = null)
    {
        ArgumentNullException.ThrowIfNull(enabled);
        ArgumentNullException.ThrowIfNull(atcTalking);
        _enabled = enabled;
        _atcTalking = atcTalking;
        _released = released;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _lastAtcText = lastAtcText;
    }

    public string Name => "atc-transmitting";

    public SpeechSuppressionVerdict Evaluate(SpeechRequest request, SpeechContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        if (!_enabled() || !Holds(request))
        {
            return SpeechSuppressionVerdict.Allow;
        }

        var now = _clock();
        var (hold, basis) = _atcTalking();
        _waits.TryGetValue(request, out var wait);
        if (hold)
        {
            if (wait is null)
            {
                wait = new Wait(now, basis);
                _waits.Add(request, wait);
            }

            if (now - wait.SinceUtc < MaxDefer)
            {
                return SpeechSuppressionVerdict.Defer;
            }

            Release(request, wait, now, "max-wait");
            return SpeechSuppressionVerdict.Allow;
        }

        if (wait is not null)
        {
            Release(request, wait, now, "released");
        }

        return SpeechSuppressionVerdict.Allow;
    }

    /// <summary>Whether a request is the kind that waits for ATC — pure, for the tests.</summary>
    public static bool Holds(SpeechRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Priority >= SpeechPriority.Critical)
        {
            return false;
        }

        var tag = request.Tag;
        if (string.IsNullOrEmpty(tag))
        {
            return true;
        }

        foreach (var prefix in ExemptPrefixes)
        {
            if (tag.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return !ExemptTags.Contains(tag, StringComparer.Ordinal);
    }

    private void Release(SpeechRequest request, Wait wait, DateTimeOffset now, string outcome)
    {
        if (wait.Reported)
        {
            return;
        }

        wait.Reported = true;
        try
        {
            var text = _lastAtcText?.Invoke();
            var during = text is { } seen && seen >= wait.SinceUtc - SayIntentions.AtcTalkJudge.RiseWindow && seen <= now;
            _released?.Invoke(new AtcWaitRelease(request, now - wait.SinceUtc, outcome, wait.Basis, during));
        }
        catch
        {
            // Telemetry never holds speech.
        }
    }

    private sealed class Wait(DateTimeOffset sinceUtc, string basis)
    {
        public DateTimeOffset SinceUtc { get; } = sinceUtc;
        public string Basis { get; } = basis;
        public bool Reported { get; set; }
    }
}
