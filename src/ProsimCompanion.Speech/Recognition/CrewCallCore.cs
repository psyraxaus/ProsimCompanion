using System.Text.RegularExpressions;

namespace ProsimCompanion.Speech.Recognition;

/// <summary>The two kinds of small crew call the FO knows.</summary>
public enum CrewCallKind
{
    /// <summary>"Clear left side." — the lookout call before a turn on the ground.</summary>
    Lookout,

    /// <summary>"Welcome aboard.", "How you doing?" — a greeting to the FO.</summary>
    Greeting,

    /// <summary>"Are we clear on the right side?" — the captain asks the FO for a side
    /// (2026-12-12). The reply names the side asked, not the other one.</summary>
    LookoutQuery,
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

    // The lookout QUESTION (LGTS 2026-12-12 on rc.16, 01:18:32Z in the pushback: "Are we clear
    // on the right side?" went to the LLM as a flight question and got "Not fully clear,
    // Captain - we've got the right navigation light unserviceable, MEL category C ...").
    // "are we clear on the right side", "are we clear right", "is it clear on my left", "am i
    // clear to the left".
    [GeneratedRegex(@"^(?:and |okay |ok |so )?(?:are we|is it|am i) clear(?: (?:on|to))?(?: (?:the|my|your))? (?<side>left|right)(?: hand)?(?: side)?$", RegexOptions.CultureInvariant)]
    private static partial Regex QueryClearSide();

    // "is the right side clear", "is right clear", "are we right side clear".
    [GeneratedRegex(@"^(?:and |okay |ok |so )?(?:is|is it|are we)(?: on)?(?: (?:the|my|your))? (?<side>left|right)(?: hand)?(?: side)? clear$", RegexOptions.CultureInvariant)]
    private static partial Regex QuerySideClear();

    // "clear on your side", "are we clear on your side", "is your side clear", "your side
    // clear" - the FO's side is the right one.
    [GeneratedRegex(@"^(?:and |okay |ok |so )?(?:(?:are we|is it|am i) )?clear(?: on)? your side$|^(?:and |okay |ok |so )?(?:is )?your side clear$", RegexOptions.CultureInvariant)]
    private static partial Regex QueryYourSide();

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

    /// <summary>True for a lookout call or a lookout question, either side.</summary>
    public static bool IsLookoutCall(string normalized) => TryLookout(normalized, out _) || TryLookoutQuery(normalized, out _);

    /// <summary>True for a lookout QUESTION ("are we clear on the right side", "is the left
    /// side clear", "clear on your side"); <paramref name="left"/> is the side the captain
    /// asks about - "your side" is the FO's, the right. Whole utterance only, as
    /// <see cref="TryLookout"/>, whose results it does not change: the statement forms are
    /// tried first by <see cref="Decide"/>.</summary>
    public static bool TryLookoutQuery(string normalized, out bool left)
    {
        ArgumentNullException.ThrowIfNull(normalized);
        var text = normalized.Trim();
        left = false;
        if (QueryYourSide().IsMatch(text))
        {
            return true;
        }

        var match = QueryClearSide().Match(text);
        if (!match.Success)
        {
            match = QuerySideClear().Match(text);
        }

        left = match.Success && match.Groups["side"].Value == "left";
        return match.Success;
    }

    /// <summary>The answer to a lookout question: the side asked.</summary>
    public static string LookoutQueryReply(bool askedLeft) => askedLeft ? "Clear left side." : "Clear right side.";

    /// <summary>The FO's side of the lookout call: the other side.</summary>
    public static string LookoutReply(bool captainCalledLeft) => captainCalledLeft ? "Clear right side." : "Clear left side.";

    // What may follow a welcome form, and nothing else (2026-12-12): until then ANY one or two
    // words passed, and this step runs before the intent tier - "welcome aboard, gear down"
    // would have got "Thank you, Captain." and no gear. The FO's own name is added per call.
    private static readonly string[] WelcomeTails =
    [
        "captain", "mate", "my friend", "today", "again", "to the team", "with us", "thanks", "thank you",
    ];

    /// <summary>The reply for a greeting, or null when the words are not one. After a welcome
    /// form only courtesy words and the name of the FO on duty may follow ("welcome aboard
    /// Marcus", "welcome aboard again my friend") - a strict allow-list, the rule of
    /// <see cref="Monitoring.AdvisoryDecline"/>: "welcome aboard flaps one" is not a greeting
    /// and goes on to the router unchanged. The other forms are exact.</summary>
    /// <param name="foName">The name of the FO on duty ("Marcus", "Marcus Lind"); null when there is none.</param>
    public static string? GreetingReply(string normalized, int index, string? foName = null)
    {
        ArgumentNullException.ThrowIfNull(normalized);
        var text = normalized.Trim();
        var turn = Math.Abs(index);
        foreach (var form in WelcomeForms)
        {
            if (text == form
                || (text.StartsWith(form + " ", StringComparison.Ordinal) && IsWelcomeTail(text[(form.Length + 1)..], foName)))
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

    private static bool IsWelcomeTail(string tail, string? foName)
    {
        var nameWords = string.IsNullOrWhiteSpace(foName)
            ? []
            : CommandMatcher.Normalize(foName).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var rest = " " + string.Join(' ', tail.Split(' ', StringSplitOptions.RemoveEmptyEntries)) + " ";
        var taken = 0;
        while (rest.Length > 1)
        {
            string? hit = null;
            foreach (var allowed in WelcomeTails.Concat(nameWords))
            {
                if (rest.StartsWith(" " + allowed + " ", StringComparison.Ordinal))
                {
                    hit = allowed;
                    break;
                }
            }

            // Four items at most: "again my friend marcus thanks" is a greeting, a sentence is not.
            if (hit is null || ++taken > 4)
            {
                return false;
            }

            rest = rest[(hit.Length + 1)..];
        }

        return true;
    }

    /// <summary>Decides for one utterance.</summary>
    /// <param name="normalized">The heard text in <see cref="CommandMatcher.Normalize"/> form.</param>
    /// <param name="enabled"><c>speech.answerCrewCalls</c>.</param>
    /// <param name="onGround">The aircraft is on the ground (a lookout call is answered only there).</param>
    /// <param name="sterile">Takeoff roll, initial climb, rollout, or low on the approach.</param>
    /// <param name="foAway">The FO is not in the cockpit (the walkaround).</param>
    /// <param name="acousticConfidence">The engine's confidence, when it gives one.</param>
    /// <param name="index">Which wording of a greeting reply - the router counts.</param>
    /// <param name="foName">The name of the FO on duty, for "welcome aboard Marcus"; null when none.</param>
    public static CrewCallVerdict Decide(
        string normalized,
        bool enabled,
        bool onGround,
        bool sterile,
        bool foAway,
        double? acousticConfidence,
        int index,
        string? foName = null)
    {
        ArgumentNullException.ThrowIfNull(normalized);

        CrewCallKind kind;
        string reply;
        if (TryLookout(normalized, out var left))
        {
            kind = CrewCallKind.Lookout;
            reply = LookoutReply(left);
        }
        else if (TryLookoutQuery(normalized, out var askedLeft))
        {
            kind = CrewCallKind.LookoutQuery;
            reply = LookoutQueryReply(askedLeft);
        }
        else if (GreetingReply(normalized, index, foName) is { } greeting)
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

        if (kind is CrewCallKind.Lookout or CrewCallKind.LookoutQuery && !onGround)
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
