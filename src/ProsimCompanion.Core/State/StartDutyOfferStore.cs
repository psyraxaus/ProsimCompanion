namespace ProsimCompanion.Core.State;

/// <summary>
/// The First Officer's one-time "No duty day is open. Shall I start the duty day?"
/// (2026-12-19; 2026-12-18: a whole leg ran with no duty day and nothing went to the
/// logbook). Raised by the set-up warning service when an OFP is loaded or the boarding runs
/// with no duty day open and the option <c>prosim.warnMissingSetup</c> is on. Yes starts the
/// day; no, or the five-minute TTL, leaves it and the question is not asked again for that
/// plan. "Start duty day" and the web buttons work at any time.
/// <para>Adapter over <see cref="CaptainsQuestionStore{TSnapshot}"/>, the sibling of
/// <see cref="EndOfDutyOfferStore"/>.</para>
/// </summary>
public sealed class StartDutyOfferStore : CaptainsQuestionStore<CaptainsQuestionState>
{
    /// <summary>Yes/no, one ask, the standard TTL counting as no, final for the cycle.</summary>
    public static CaptainsQuestionDefinition QuestionDefinition { get; } = new(
        "startDuty",
        CaptainsQuestionShape.YesNo,
        CaptainsQuestionDefinition.StandardTtl,
        CaptainsQuestionExpiry.CountsAsNo,
        MaxAsks: 1,
        AnswerIsFinalForCycle: true);

    public StartDutyOfferStore(GroundOpsSignals signals)
        : base(QuestionDefinition, CaptainsQuestionState.Empty, signals)
    {
    }

    /// <summary>Raises the offer; false while one stands or after an answer this cycle.</summary>
    public bool Ask(string prompt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        return Raise(prompt) is not null;
    }
}
