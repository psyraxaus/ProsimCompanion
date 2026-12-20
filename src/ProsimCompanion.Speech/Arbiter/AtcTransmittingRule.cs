using System.Runtime.CompilerServices;

namespace ProsimCompanion.Speech.Arbiter;

/// <summary>One line that waited for ATC and was then let go (the <c>speech.atc-wait</c> event).</summary>
/// <param name="Outcome"><c>released</c> = ATC finished; <c>max-wait</c> = the longest wait
/// of the line ran out and it was spoken over a busy frequency; <c>short-wait</c> (rc.21) = a
/// reply waited the short time for other traffic and was then spoken; <c>not-audible</c>
/// (rc.21) = the pilot switched VHF1 off or down in the wait, so the line had no reason to wait.</param>
/// <param name="Basis">Why it first waited (<c>lvar</c>, <c>settle</c>, <c>rise-window</c>,
/// <c>text-estimate</c>).</param>
/// <param name="AtcTextDuringWait">rc.20, CJ: an ATC text for this aircraft arrived in the
/// wait (or in the 3 s before it). False = the frequency was busy with other traffic, as far
/// as the app can tell: SayIntentions gives the text late, on 2026-12-18 15.7 s after the
/// audio of a 21 s instruction started. Logging only; the rule does not use it.</param>
/// <param name="RadioState">rc.21, DA: who the radio was busy with in the wait; "to us" as
/// soon as the app knew it at any moment of the wait.</param>
/// <param name="LineKind">rc.21, DA: the kind of the line (<see cref="SpeechLineKinds.Of"/>).</param>
public sealed record AtcWaitRelease(
    SpeechRequest Request,
    TimeSpan Waited,
    string Outcome,
    string Basis,
    bool AtcTextDuringWait = false,
    SayIntentions.AtcRadioState RadioState = SayIntentions.AtcRadioState.OtherTraffic,
    SpeechLineKind LineKind = SpeechLineKind.OwnInitiative)
{
    /// <summary>rc.21, DB: could the pilot hear ATC when the line was let go? False only with
    /// the outcome <c>not-audible</c>.</summary>
    public bool AtcAudible { get; init; } = true;

    /// <summary>rc.21, DB: the basis of <see cref="AtcAudible"/>
    /// (<see cref="Core.Radios.AtcAudibility.Basis"/>).</summary>
    public string AudibleBasis { get; init; } = Core.Radios.AtcAudibility.OptionOff;
}

/// <summary>The two settings of the rule "replies do not wait for other traffic" (rc.21, DA).</summary>
/// <param name="RepliesSkipOtherTraffic">The option is on. Off = every line that waits, waits
/// for any transmission, as before rc.21.</param>
/// <param name="OtherTrafficShortWait">With the option on: a reply does not start in the
/// first seconds of a transmission that is not known to be for this aircraft. Zero = a reply
/// never waits for such a transmission.</param>
public readonly record struct AtcWaitPolicy(bool RepliesSkipOtherTraffic, TimeSpan OtherTrafficShortWait)
{
    /// <summary>The largest short wait the settings allow.</summary>
    public static readonly TimeSpan LongestShortWait = TimeSpan.FromSeconds(5);

    /// <summary>The rule of before rc.21.</summary>
    public static AtcWaitPolicy Off => new(false, TimeSpan.Zero);

    /// <summary>From the settings; a value out of range is brought into it.</summary>
    public static AtcWaitPolicy From(Core.Configuration.SayIntentionsOptions? options)
        => options is null
            ? Off
            : new(
                options.RepliesDoNotWaitForOtherTraffic,
                double.IsFinite(options.OtherTrafficShortWaitSeconds)
                    ? TimeSpan.FromSeconds(Math.Clamp(options.OtherTrafficShortWaitSeconds, 0, LongestShortWait.TotalSeconds))
                    : TimeSpan.Zero);
}

/// <summary>How long one line waits in one radio state.</summary>
/// <param name="Cap">The longest wait; zero = the line does not wait.</param>
/// <param name="OnlyWhileJustStarted">True: the line waits only while the transmission is
/// younger than <paramref name="Cap"/> ("do not step on a transmission that just started").</param>
public readonly record struct AtcWaitDecision(TimeSpan Cap, bool OnlyWhileJustStarted)
{
    public static AtcWaitDecision None => new(TimeSpan.Zero, false);

    public bool Waits => Cap > TimeSpan.Zero;
}

/// <summary>
/// While ATC transmits on COM1, cockpit speech waits (2026-12-19, option
/// <c>sayIntentions.waitForAtcBeforeSpeaking</c>, off by default). On the flight of 2026-12-18
/// "De-icing complete — packs on, ditching off", "Engine anti-ice off, checked" and the
/// checklist line "Descent Briefing" were spoken while the controller was talking: no speech
/// rule looked at the radio. Deferred, never dropped: the arbiter re-judges deferred items
/// and lets them go, in their order, when ATC has finished; an item's own TTL still counts.
/// No line waits longer than <see cref="MaxDefer"/> in all.
/// <para>rc.21, DA (option <c>sayIntentions.repliesDoNotWaitForOtherTraffic</c>, off by
/// default): on the flight of 2026-12-19 30 of 33 waits were for other traffic. With the
/// option on a reply to the pilot (<see cref="SpeechLineKind.Reply"/>) waits for ATC only
/// when ATC talks to this aircraft, <see cref="ReplyCap"/> at most; for other traffic it
/// waits only while that transmission is younger than the short wait of the settings. The
/// First Officer's own lines wait as before. Known limit: a call from ATC that the crew
/// did not ask for looks like other traffic until SayIntentions gives its text, which can be
/// seconds after the audio started; a reply can go over the start of such a call.</para>
/// <para>What never waits: Critical lines; the flight-path and safety callouts
/// (<see cref="ExemptTags"/>, <see cref="ExemptPrefixes"/>), whatever their priority; and the
/// First Officer's own radio lines (<c>sayintentions.*</c>), which go through the
/// radio-clear gate.</para>
/// </summary>
public sealed class AtcTransmittingRule : ISpeechSuppressionRule
{
    /// <summary>The longest a line waits for ATC in all — the radio-clear gate's own cap.</summary>
    public static readonly TimeSpan MaxDefer = SayIntentions.RadioClearGate.MaxWait;

    /// <summary>The longest a reply waits for ATC talking to this aircraft, with the option
    /// "replies do not wait for other traffic" on.</summary>
    public static readonly TimeSpan ReplyCap = TimeSpan.FromSeconds(3);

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
    private readonly Func<SayIntentions.AtcTalk> _atcTalking;
    private readonly Func<AtcWaitPolicy>? _policy;
    private readonly Func<Core.Radios.AtcAudibility>? _audible;
    private readonly Action<AtcWaitRelease>? _released;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<DateTimeOffset?>? _lastAtcText;
    private readonly ConditionalWeakTable<SpeechRequest, Wait> _waits = [];

    /// <param name="enabled">Live "the option is on" accessor.</param>
    /// <param name="atcTalking">Live "ATC is talking now, why, and to whom" accessor
    /// (<see cref="SayIntentions.AtcRadioWatch.JudgeTalk"/>).</param>
    /// <param name="released">Told once for each line that waited, when it is let go.</param>
    /// <param name="lastAtcText">When the last ATC text for this aircraft was seen
    /// (<see cref="SayIntentions.AtcRadioWatch.LastAtcTextUtc"/>), for the telemetry only.</param>
    /// <param name="policy">Live settings of "replies do not wait for other traffic"; null =
    /// the rule of before rc.21.</param>
    /// <param name="audible">Live "can the pilot hear ATC?" accessor
    /// (<see cref="SayIntentions.AtcAudibleGate.Read"/>, rc.21, DB); null = always audible.</param>
    public AtcTransmittingRule(
        Func<bool> enabled,
        Func<SayIntentions.AtcTalk> atcTalking,
        Action<AtcWaitRelease>? released = null,
        Func<DateTimeOffset>? clock = null,
        Func<DateTimeOffset?>? lastAtcText = null,
        Func<AtcWaitPolicy>? policy = null,
        Func<Core.Radios.AtcAudibility>? audible = null)
    {
        ArgumentNullException.ThrowIfNull(enabled);
        ArgumentNullException.ThrowIfNull(atcTalking);
        _enabled = enabled;
        _atcTalking = atcTalking;
        _released = released;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _lastAtcText = lastAtcText;
        _policy = policy;
        _audible = audible;
    }

    /// <summary>The table of the rule: how long a line of <paramref name="kind"/> waits while
    /// the radio is in <paramref name="state"/>. Pure, for the tests.</summary>
    public static AtcWaitDecision Decide(SpeechLineKind kind, SayIntentions.AtcRadioState state, AtcWaitPolicy policy)
        => kind switch
        {
            SpeechLineKind.SafetyCallout => AtcWaitDecision.None,
            SpeechLineKind.Reply when policy.RepliesSkipOtherTraffic
                => state == SayIntentions.AtcRadioState.AtcToUs
                    ? new AtcWaitDecision(ReplyCap, OnlyWhileJustStarted: false)
                    : new AtcWaitDecision(policy.OtherTrafficShortWait, OnlyWhileJustStarted: true),
            _ => new AtcWaitDecision(MaxDefer, OnlyWhileJustStarted: false),
        };

    public string Name => "atc-transmitting";

    public SpeechSuppressionVerdict Evaluate(SpeechRequest request, SpeechContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        if (!_enabled())
        {
            return SpeechSuppressionVerdict.Allow;
        }

        var kind = SpeechLineKinds.Of(request);
        if (kind == SpeechLineKind.SafetyCallout)
        {
            return SpeechSuppressionVerdict.Allow;
        }

        _waits.TryGetValue(request, out var wait);
        if (wait is { Reported: true })
        {
            // It waited and was let go: one wait and one event for each line.
            return SpeechSuppressionVerdict.Allow;
        }

        var now = _clock();
        var talk = _atcTalking();
        if (!talk.Hold)
        {
            if (wait is not null)
            {
                Release(request, wait, now, "released");
            }

            return SpeechSuppressionVerdict.Allow;
        }

        // ATC talks. A pilot who cannot hear it loses nothing when the line is spoken now
        // (rc.21, DB). Asked only here: with a quiet radio nothing reads the audio panel.
        var audible = Audible();
        if (!audible.Audible)
        {
            if (wait is not null)
            {
                Release(request, wait, now, "not-audible", audible);
            }

            return SpeechSuppressionVerdict.Allow;
        }

        var decision = Decide(kind, talk.State, _policy?.Invoke() ?? AtcWaitPolicy.Off);
        var waits = decision.Waits
            && (!decision.OnlyWhileJustStarted || (talk.TransmissionAge is { } age && age < decision.Cap));
        if (!waits)
        {
            if (wait is not null)
            {
                // The radio is still busy with other traffic; the reply has waited its short time.
                Release(request, wait, now, "short-wait");
            }

            return SpeechSuppressionVerdict.Allow;
        }

        if (wait is null)
        {
            wait = new Wait(now, talk.Basis, kind);
            _waits.Add(request, wait);
        }

        wait.Audible = audible;
        if (talk.State == SayIntentions.AtcRadioState.AtcToUs)
        {
            wait.ToUs = true;
        }

        if (now - wait.SinceUtc < decision.Cap)
        {
            return SpeechSuppressionVerdict.Defer;
        }

        Release(request, wait, now, "max-wait");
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

    private Core.Radios.AtcAudibility Audible()
    {
        try
        {
            return _audible?.Invoke() ?? Core.Radios.AtcAudibility.Assumed(Core.Radios.AtcAudibility.OptionOff);
        }
        catch
        {
            return Core.Radios.AtcAudibility.Assumed(Core.Radios.AtcAudibility.Unknown);
        }
    }

    private void Release(SpeechRequest request, Wait wait, DateTimeOffset now, string outcome, Core.Radios.AtcAudibility? audible = null)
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
            _released?.Invoke(new AtcWaitRelease(
                request, now - wait.SinceUtc, outcome, wait.Basis, during,
                wait.ToUs ? SayIntentions.AtcRadioState.AtcToUs : SayIntentions.AtcRadioState.OtherTraffic,
                wait.Kind)
            {
                AtcAudible = (audible ?? wait.Audible).Audible,
                AudibleBasis = (audible ?? wait.Audible).Basis,
            });
        }
        catch
        {
            // Telemetry never holds speech.
        }
    }

    private sealed class Wait(DateTimeOffset sinceUtc, string basis, SpeechLineKind kind)
    {
        public DateTimeOffset SinceUtc { get; } = sinceUtc;
        public string Basis { get; } = basis;
        public SpeechLineKind Kind { get; } = kind;

        /// <summary>The radio was busy with a call to this aircraft at some moment of the wait.</summary>
        public bool ToUs { get; set; }

        /// <summary>The last "can the pilot hear ATC?" answer while the line waited.</summary>
        public Core.Radios.AtcAudibility Audible { get; set; } = Core.Radios.AtcAudibility.Assumed(Core.Radios.AtcAudibility.OptionOff);
        public bool Reported { get; set; }
    }
}
