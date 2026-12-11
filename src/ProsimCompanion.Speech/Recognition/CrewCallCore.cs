using System.Text.RegularExpressions;

namespace ProsimCompanion.Speech.Recognition;

/// <summary>The two kinds of small crew call the FO knows.</summary>
public enum CrewCallKind
{
    /// <summary>"Clear left side." — the lookout call before a turn on the ground.</summary>
    Lookout,

    /// <summary>"Welcome aboard.", "How you doing?" — a greeting to the FO.</summary>
    Greeting,
}

/// <summary>What the router does with a small crew call.</summary>
public enum CrewCallDecision
{
    /// <summary>The words are not a crew call — route them as usual.</summary>
    NotACrewCall,

    /// <summary>A crew call, but no reply: absorbed in silence (never a "say again", never a
    /// place answer).</summary>
    Absorb,

    /// <summary>Answer it.</summary>
    Reply,
}

/// <summary>The verdict for one utterance. <see cref="Reply"/> is set only for
/// <see cref="CrewCallDecision.Reply"/>.</summary>
public sealed record CrewCallVerdict(CrewCallDecision Decision, CrewCallKind? Kind, string Reason, string? Reply);

/// <summary>
/// The lookout call and the greetings (EFHK 2026-12-11 on rc.15: "Clear left side." in the
/// taxi got the place answer - "We're at Helsinki Vantaa, in southern Finland ..." - because
/// "left side" is a place phrase; "Welcome aboard." after the FO's introduction got "Repeat
/// please." and "How you doing?" got "Didn't catch that."). The routing is a fix and always
/// on: such a call is never a place question and never a "say again". The spoken reply is
/// behind <c>speech.answerCrewCalls</c> (off by default): "Clear right side." on the ground,
/// a short line for a greeting. Strict allow-list on the WHOLE utterance - the same rule as
/// <see cref="Monitoring.AdvisoryDecline"/> - so it can never swallow a command. Pure and
/// deterministic.
/// </summary>
public static partial class CrewCallCore
{
    /// <summary>Acoustic confidence floor for a spoken reply, as for the courtesy reply.</summary>
    public const double MinAcousticConfidence = CourtesyReplyCore.MinAcousticConfidence;

    // "clear left", "clear left side", "clear on the left", "clear to the right", "it's clear
    // on my left", "and clear right side" - CommandMatcher.Normalize form (no punctuation).
    [GeneratedRegex(@"^(?:and |okay |ok )?(?:(?:it s|it is|its|i m|i am|we re|we are) )?clear(?: (?:on|to))?(?: (?:the|my))? (?<side>left|right)(?: hand)?(?: side)?$", RegexOptions.CultureInvariant)]
    private static partial Regex ClearSide();

    // "left side clear", "left clear", "right side is clear".
    [GeneratedRegex(@"^(?:and |okay |ok )?(?<side>left|right)(?: hand)?(?: side)?(?: is)? clear$", RegexOptions.CultureInvariant)]
    private static partial Regex SideClear();

    private static readonly string[] WelcomeForms = ["welcome aboard", "welcome on board", "welcome onboard"];

    private static readonly string[] HowAreYouForms =
    [
        "how you doing", "how are you doing", "how re you doing", "how are you", "how re you",
        "how you doing today", "how are you doing today", "how are you today",
        "how is it going", "how s it going",
    ];

    private static readonly string[] MeetForms =
    [
        "nice to meet you", "good to meet you", "pleased to meet you", "nice to meet you too",
        "good to meet you too", "good to have you", "good to have you on board", "good to have you with us",
    ];

    private static readonly string[] WelcomeReplies = ["Thank you, Captain.", "Thanks, Captain. Good to be here."];

    private static readonly string[] HowAreYouReplies = ["Good, thanks, Captain.", "All good, thank you.", "Doing well, thanks, Captain."];

    private static readonly string[] MeetReplies = ["Likewise, Captain.", "Good to meet you too, Captain."];

    /// <summary>True for a lookout call; <paramref name="left"/> is the side the captain
    /// called clear. <paramref name="normalized"/> is in <see cref="CommandMatcher.Normalize"/> form.</summary>
    public static bool TryLookout(string normalized, out bool left)
    {
        ArgumentNullException.ThrowIfNull(normalized);
        var text = normalized.Trim();
        var match = ClearSide().Match(text);
        if (!match.Success)
        {
            match = SideClear().Match(text);
        }

        left = match.Success && match.Groups["side"].Value == "left";
        return match.Success;
    }

    /// <summary>True for a lookout call, either side.</summary>
    public static bool IsLookoutCall(string normalized) => TryLookout(normalized, out _);

    /// <summary>The FO's side of the lookout call: the other side.</summary>
    public static string LookoutReply(bool captainCalledLeft) => captainCalledLeft ? "Clear right side." : "Clear left side.";

    /// <summary>The reply for a greeting, or null when the words are not one. A welcome may
    /// carry one or two more words ("welcome aboard Marcus"); the other forms are exact.</summary>
    public static string? GreetingReply(string normalized, int index)
    {
        ArgumentNullException.ThrowIfNull(normalized);
        var text = normalized.Trim();
        var turn = Math.Abs(index);
        foreach (var form in WelcomeForms)
        {
            if (text == form
                || (text.StartsWith(form + " ", StringComparison.Ordinal)
                    && text[(form.Length + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 2))
            {
                return WelcomeReplies[turn % WelcomeReplies.Length];
            }
        }

        if (Array.IndexOf(HowAreYouForms, text) >= 0)
        {
            return HowAreYouReplies[turn % HowAreYouReplies.Length];
        }

        return Array.IndexOf(MeetForms, text) >= 0 ? MeetReplies[turn % MeetReplies.Length] : null;
    }

    /// <summary>Decides for one utterance.</summary>
    /// <param name="normalized">The heard text in <see cref="CommandMatcher.Normalize"/> form.</param>
    /// <param name="enabled"><c>speech.answerCrewCalls</c>.</param>
    /// <param name="onGround">The aircraft is on the ground (a lookout call is answered only there).</param>
    /// <param name="sterile">Takeoff roll, initial climb, rollout, or low on the approach.</param>
    /// <param name="foAway">The FO is not in the cockpit (the walkaround).</param>
    /// <param name="acousticConfidence">The engine's confidence, when it gives one.</param>
    /// <param name="index">Which wording of a greeting reply - the router counts.</param>
    public static CrewCallVerdict Decide(
        string normalized,
        bool enabled,
        bool onGround,
        bool sterile,
        bool foAway,
        double? acousticConfidence,
        int index)
    {
        ArgumentNullException.ThrowIfNull(normalized);

        CrewCallKind kind;
        string reply;
        if (TryLookout(normalized, out var left))
        {
            kind = CrewCallKind.Lookout;
            reply = LookoutReply(left);
        }
        else if (GreetingReply(normalized, index) is { } greeting)
        {
            kind = CrewCallKind.Greeting;
            reply = greeting;
        }
        else
        {
            return new CrewCallVerdict(CrewCallDecision.NotACrewCall, null, "not-a-crew-call", null);
        }

        if (!enabled)
        {
            return new CrewCallVerdict(CrewCallDecision.Absorb, kind, "switched-off", null);
        }

        if (sterile)
        {
            return new CrewCallVerdict(CrewCallDecision.Absorb, kind, "sterile", null);
        }

        if (foAway)
        {
            return new CrewCallVerdict(CrewCallDecision.Absorb, kind, "fo-away", null);
        }

        if (kind == CrewCallKind.Lookout && !onGround)
        {
            return new CrewCallVerdict(CrewCallDecision.Absorb, kind, "not-on-ground", null);
        }

        if (acousticConfidence is { } confidence && confidence < MinAcousticConfidence)
        {
            return new CrewCallVerdict(CrewCallDecision.Absorb, kind, "low-confidence", null);
        }

        return new CrewCallVerdict(CrewCallDecision.Reply, kind, "replied", reply);
    }
}
