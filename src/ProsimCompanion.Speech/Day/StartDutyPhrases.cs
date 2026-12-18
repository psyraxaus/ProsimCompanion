using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Gsx;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.Day;

/// <summary>
/// The First Officer's "No duty day is open. Shall I start the duty day?" (2026-12-19): the
/// set-up warning service raises the <see cref="StartDutyOfferStore"/> question, the shared
/// <see cref="CaptainsQuestionDialogue"/> voices it from this table. Yes starts the day
/// through the store's answer; no (or nobody answering, or the TTL) leaves it.
/// </summary>
public static class StartDutyPhrases
{
    /// <summary>The session event the dialogue records for the offer and its answer.</summary>
    public const string EventName = "day.start-offer";

    public const string Prompt = "Captain, no duty day is open. Shall I start the duty day?";

    private static readonly string[] YesPhrases = ["start duty day", "start the duty day", "begin duty day", "start it", "go ahead"];

    private static readonly string[] NoPhrases = ["not now", "not yet", "no duty day", "leave it", "later"];

    private static readonly IReadOnlyList<string> Grammar =
    [
        .. ConfirmVocabulary.Affirm, .. ConfirmVocabulary.Negative, .. ConfirmVocabulary.SayAgain,
        .. YesPhrases, .. NoPhrases,
    ];

    /// <summary>The table the shared dialogue voices the offer from.</summary>
    public static CaptainsQuestionPhrases Table { get; } = new(
        Topic: StartDutyOfferStore.QuestionDefinition.Topic,
        LogName: "Start-of-duty offer",
        MicOwner: "startDuty",
        EventName: EventName,
        Grammar: _ => Grammar,
        SpokenPrompt: question => question.Prompt,
        Interpret: (heard, _) => Interpret(heard) switch
        {
            true => QuestionReply.Yes,
            false => QuestionReply.No,
            null => null,
        },
        UnclearPrompt: _ => "Say again — shall I start the duty day?",
        UnansweredPhrase: (_, _) => "Your call — say start duty day when you want it.",
        RaisedPayload: question => new { prompt = question.Prompt },
        AnsweredPayload: (_, reply, heard) => new { outcome = reply.Kind == QuestionReplyKind.Yes ? "accepted" : "declined", heard },
        UnansweredPayload: (_, _) => new { outcome = "unanswered" },
        YesReadback: "Copied — starting the duty day.",
        NoReadback: "Copied — no duty day.");

    /// <summary>Classifies one heard utterance: true = start the day, false = leave it, null =
    /// not an answer (a command stays a command). Pure, for tests.</summary>
    public static bool? Interpret(string heard)
    {
        ArgumentNullException.ThrowIfNull(heard);
        var text = CommandMatcher.Normalize(heard);
        if (NoPhrases.Any(p => text.Contains(p, StringComparison.Ordinal)))
        {
            return false;
        }

        if (YesPhrases.Any(p => text.Contains(p, StringComparison.Ordinal)))
        {
            return true;
        }

        if (ConfirmVocabulary.Negative.Any(n => text == n || text.StartsWith(n + " ", StringComparison.Ordinal)))
        {
            return false;
        }

        if (ConfirmVocabulary.Affirm.Any(a => text == a || text.StartsWith(a + " ", StringComparison.Ordinal)))
        {
            return true;
        }

        return null;
    }
}
