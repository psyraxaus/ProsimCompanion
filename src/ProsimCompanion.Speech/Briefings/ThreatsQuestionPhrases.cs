using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Gsx;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.Briefings;

/// <summary>
/// The FO's "any other threats, captain?" after the emergency half of the takeoff briefing
/// (issue #180), voiced by the shared <see cref="CaptainsQuestionDialogue"/> from this table.
/// The answer is free text: an EMPTY grammar hands the raw LAN transcription to the table (the
/// closed-grammar offline engine cannot listen without phrases and times out, which the
/// dialogue reads as "no further threats"). "No" / "nothing else" declines; anything else is
/// the captain's threat — noted on the <see cref="ThreatsQuestionStore"/>, read back as
/// "Noted, …" and recorded on the <c>briefing.threats</c> session event. A bare "yes" is not a
/// threat: the FO asks what it is.
/// </summary>
public static class ThreatsQuestionPhrases
{
    /// <summary>The "nothing else" vocabulary, matched as a whole utterance or a lead-in.</summary>
    public static readonly IReadOnlyList<string> NonePhrases =
    [
        "no", "nope", "negative", "none", "nothing", "nothing else", "nothing further", "no further threats",
        "no further", "no other threats", "no others", "no threats", "nil", "that's all", "that is all",
        "thats all", "that's it", "that is it", "we're good", "we are good", "all good",
        "no additional threats", "no additional", "no more threats", "no more",
    ];

    /// <summary>What the FO says when the captain puts an open de-icing question off.</summary>
    public const string DeiceLaterLine = "Noted — de-icing later.";

    // "de-icing later", "request de-icing later", "we'll request the de-ice later" — with the
    // joining word after it ("…, and no additional threats").
    private static readonly System.Text.RegularExpressions.Regex DeiceLater = new(
        @"\b(?:please\s+)?(?:(?:we(?:'ll|\s+will)\s+)?request\s+)?(?:the\s+)?de[\s-]?ic(?:e|ing)\s+later\b[\s,.;!]*(?:and\s+|but\s+)?",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(200));

    /// <summary>Builds the table over the store and the arbiter (the read-back of a noted
    /// threat is spoken here because the dialogue's Settled path has no read-back of its own).</summary>
    /// <param name="deice">The de-icing question, so that "de-icing later" inside the answer
    /// puts an open de-icing question off (2026-12-19); null = that part is a threat line
    /// like any other.</param>
    public static CaptainsQuestionPhrases Create(ThreatsQuestionStore store, ISpeechArbiter arbiter, DeiceRequestStore? deice = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(arbiter);
        Func<bool>? deferDeice = deice is null
            ? null
            : () =>
            {
                if (!deice.Defer("voice"))
                {
                    return false;
                }

                arbiter.SpeakAsync(DeiceLaterLine, SpeechPriority.High).ContinueWith(
                    static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return true;
            };
        return new(
            Topic: ThreatsQuestionStore.QuestionDefinition.Topic,
            LogName: "Threats question",
            MicOwner: "briefingThreats",
            EventName: "briefing.threats",
            Grammar: _ => [],
            SpokenPrompt: question => question.Prompt,
            Interpret: (heard, question) => Interpret(heard, threat =>
            {
                store.Note(threat, "voice");
                arbiter.SpeakAsync($"Noted, {threat}.", SpeechPriority.High).ContinueWith(
                    static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }, deferDeice),
            UnclearPrompt: _ => "Say again, captain — any other threats, or nothing further?",
            UnansweredPhrase: (_, _) => "No further threats noted.",
            RaisedPayload: question => new { prompt = question.Prompt, attempt = question.Attempt },
            // deiceLater (2026-12-19): the answer also put an open de-icing question off.
            AnsweredPayload: (_, reply, heard) => reply.Kind == QuestionReplyKind.No
                ? new { outcome = "none", heard, deiceLater = SaidDeiceLater(heard, deice) }
                : new { outcome = "noted", captainSaid = heard, deiceLater = SaidDeiceLater(heard, deice) },
            UnansweredPayload: (_, asking) => new { outcome = "unanswered", open = asking.QuestionStands },
            NoReadback: "No further threats, copied.");
    }

    /// <summary>Classifies one utterance: <see cref="QuestionReply.No"/> for the "nothing else"
    /// vocabulary, null for a bare affirmation or an empty line (the FO asks what the threat
    /// is), otherwise a settled reply whose action hands the captain's words to
    /// <paramref name="note"/>. Pure apart from that callback, for tests.</summary>
    public static QuestionReply? Interpret(string heard, Action<string> note)
        => Interpret(heard, note, deferDeice: null);

    /// <summary>As <see cref="Interpret(string, Action{string})"/>, and "de-icing later" in
    /// the answer goes to <paramref name="deferDeice"/> first. When that answers true (a
    /// de-icing question was open and is now put off) those words are not a threat: the rest
    /// of the answer is classified on its own, and an answer with nothing else is not an
    /// answer to the threats question (the FO asks it again). When it answers false the
    /// whole answer is classified as before.</summary>
    public static QuestionReply? Interpret(string heard, Action<string> note, Func<bool>? deferDeice)
    {
        ArgumentNullException.ThrowIfNull(heard);
        ArgumentNullException.ThrowIfNull(note);
        if (deferDeice is not null && SaysDeiceLater(heard) && deferDeice())
        {
            heard = DeiceLater.Replace(heard, " ").Trim();
        }

        var text = CommandMatcher.Normalize(heard);
        if (text.Length == 0)
        {
            return null;
        }

        // The table is normalised the same way as the utterance ("that's all" → "that s all").
        if (NonePhrases.Select(CommandMatcher.Normalize).Any(p => text == p || text.StartsWith(p + " ", StringComparison.Ordinal)))
        {
            return QuestionReply.No;
        }

        if (ConfirmVocabulary.Affirm.Any(a => text == a))
        {
            return null;
        }

        var threat = heard.Trim().TrimEnd('.', '!', ',');
        return QuestionReply.Settled(() => note(threat));
    }

    /// <summary>True when the words put de-icing off ("de-icing later", "request de-icing
    /// later"). Pure, for tests.</summary>
    public static bool SaysDeiceLater(string heard)
    {
        ArgumentNullException.ThrowIfNull(heard);
        try
        {
            return DeiceLater.IsMatch(heard);
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool? SaidDeiceLater(string heard, DeiceRequestStore? deice)
        => deice is not null && SaysDeiceLater(heard) && deice.Snapshot().DeferredByCaptain ? true : null;
}
