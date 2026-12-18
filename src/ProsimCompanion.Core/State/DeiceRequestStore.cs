namespace ProsimCompanion.Core.State;

/// <summary>What the de-icing policy concluded for this departure.</summary>
public enum DeicePolicyVerdict
{
    /// <summary>The policy has not run for this cycle yet (it runs when the DeIce step's turn
    /// comes, or at boarding complete — <c>gsx.deice.askWhen</c>).</summary>
    Pending,

    /// <summary><c>gsx.deice.autoRequest</c> is off — the policy never decides.</summary>
    Off,

    /// <summary>Not enough data: no outside air temperature, or precipitation required and
    /// no METAR for the departure airport.</summary>
    NoData,

    /// <summary>Conditions do not call for de-icing.</summary>
    NotRequired,

    /// <summary>Conditions call for de-icing and the captain is asked (mode <c>ask</c>).</summary>
    Ask,

    /// <summary>Conditions call for de-icing and the app requests it (mode <c>auto</c>).</summary>
    Request,
}

/// <summary>The de-icing decision for the current departure cycle.</summary>
/// <param name="Verdict">The policy's conclusion.</param>
/// <param name="Reason">One sentence saying why, as the decision log records it.</param>
/// <param name="OatC">The outside air temperature the verdict used (ProSim, else METAR).</param>
/// <param name="Precip">The departure METAR's precipitation word ("snow", "none", …).</param>
/// <param name="Icao">The departure airport the weather was read for.</param>
/// <param name="Asking">The captain's question and answer (the shared captain's-question
/// state): the open "request de-icing?" question, the captain's yes (de-icing goes on the
/// sequence) or no (the step is skipped with the reason for the rest of the cycle).</param>
/// <param name="DecidedAtUtc">When the verdict was published.</param>
/// <param name="StepNext">True once the departure sequencer reported the DeIce step's turn
/// has come (issue #166): the policy runs no earlier than this in <c>whenStepIsNext</c>
/// mode, and a question asked earlier (<c>afterBoardingComplete</c>) is re-asked once here.</param>
/// <param name="Completed">The last de-icing treatment GSX completed for this departure; null
/// when none was (see <see cref="DeiceCompletion"/>).</param>
public sealed record DeiceRequestSnapshot(
    DeicePolicyVerdict Verdict,
    string Reason,
    double? OatC,
    string Precip,
    string? Icao,
    CaptainsQuestionState Asking,
    DateTimeOffset? DecidedAtUtc,
    bool StepNext = false,
    DeiceCompletion? Completed = null,
    bool KeepOpenOnTimeout = false,
    bool KeptOpenAfterTimeout = false,
    string Reminded = "",
    bool AtPad = false,
    bool DeferredByCaptain = false) : ICaptainsQuestionSnapshot<DeiceRequestSnapshot>
{
    /// <summary>True when de-icing is to be called at the stand this cycle: requested, and
    /// not planned for the pad after the pushback (<see cref="AtPad"/>,
    /// <c>gsx.deice.location = remotePad</c>). The departure sequence places its DeIce step
    /// on this.</summary>
    public bool RequestAtStand => RequestThisCycle && !AtPad;

    /// <summary>True while the open question holds the departure sequence: it stands, its
    /// TTL has not passed, and it is not one kept open after its timeout
    /// (<see cref="KeptOpenAfterTimeout"/> — that one waits for the captain on the Status
    /// board and by voice, but the departure no longer waits for it).</summary>
    public bool HoldsDeparture(DateTimeOffset nowUtc) => QuestionOpen(nowUtc) && !KeptOpenAfterTimeout;

    public static DeiceRequestSnapshot Empty { get; } =
        new(DeicePolicyVerdict.Pending, "not evaluated yet", null, "unknown", null, CaptainsQuestionState.Empty, null);

    /// <summary>The default question TTL (<c>gsx.deice.questionTimeoutMinutes</c> overrides it
    /// per question): an unanswered question past it counts as declined, so a departure with
    /// nobody at the FO's mic or the web page never waits forever (degrade, not fail). The
    /// captain can still say "request de-icing" afterwards.</summary>
    public static TimeSpan QuestionTtl { get; } = CaptainsQuestionDefinition.StandardTtl;

    /// <summary>True once de-icing is to be placed on the departure sequence: an <c>auto</c>
    /// verdict, or the captain's "yes".</summary>
    public bool RequestThisCycle => Asking.Accepted;

    /// <summary>Set when the captain answered "no" (or nobody answered in time) — the step is
    /// skipped with this reason for the rest of the cycle.</summary>
    public string? Declined => Asking.Declined;

    /// <summary>The open question, null when none stands.</summary>
    public CaptainsQuestion? Question => Asking.Question;

    /// <summary>True while a question stands and its TTL has not passed.</summary>
    public bool QuestionOpen(DateTimeOffset nowUtc) => Asking.QuestionOpen(nowUtc);

    /// <summary>True while the policy has not decided and the sequencer has not yet reported
    /// the step's turn — the DeIce step is kept on the board (last, held) so the departure
    /// cannot complete under a verdict that has not been reached.</summary>
    public bool Undecided => Verdict == DeicePolicyVerdict.Pending && !RequestThisCycle && Declined is null && !StepNext;

    /// <inheritdoc />
    public DeiceRequestSnapshot WithAsking(CaptainsQuestionState asking)
    {
        ArgumentNullException.ThrowIfNull(asking);
        return this with { Asking = asking };
    }
}

/// <summary>
/// One completed de-icing treatment (EFHK 2026-12-11: de-icing completed at 02:40:08Z, GSX
/// raised its own "Ice warning" offer at pushback at 02:46:34Z, the app answered Yes because
/// de-icing was "requested this departure", and a second treatment ran - nothing said the
/// first was done). The holdover time counts from <see cref="AtUtc"/>.
/// </summary>
/// <param name="AtUtc">When GSX completed it: the de-ice LVAR's state 6, or the Remote API's
/// Completed edge, whichever came first.</param>
/// <param name="FluidType">1 = Type I … 4 = Type IV; 0 = not known.</param>
/// <param name="Concentration">The fluid concentration in percent as the app answered GSX's
/// menu; null when the app did not answer it.</param>
/// <param name="Source">Which witness completed it: "lvar" or "services".</param>
public sealed record DeiceCompletion(DateTimeOffset AtUtc, int FluidType, int? Concentration, string Source);

/// <summary>
/// Per-departure de-icing decision (2026-10-09). Written by the GSX pillar's policy service
/// (the verdict, the question) and by whoever answers the captain's question — the FO voice
/// dialogue, the Status board buttons, a voice command, or a direct de-ice call — and read
/// by the departure sequencer. Resets with the flight cycle. Kept in Core so Web and Speech
/// can read it without a pillar reference (feature projects never reference each other).
/// <para>Adapter over <see cref="CaptainsQuestionStore{TSnapshot}"/> (architecture review C2):
/// the verdict facts live here, the question rules in the base. This is the question that
/// taught the base its rules — issue #166 (EFHK 2026-10-10): the TTL as the only clock that
/// declines, the one re-ask when the step's turn comes, and "silence is not an answer".</para>
/// </summary>
public sealed class DeiceRequestStore : CaptainsQuestionStore<DeiceRequestSnapshot>
{
    /// <summary>Yes/no, final for the cycle, the 5-minute TTL (<c>gsx.deice.questionTimeoutMinutes</c>
    /// overrides it per question) and the one re-ask; the timeout reason names the setting
    /// (probe <c>gsx-deice-policy</c>: "no answer within N minutes").</summary>
    public static CaptainsQuestionDefinition QuestionDefinition { get; } = new(
        "deice",
        CaptainsQuestionShape.YesNo,
        CaptainsQuestionDefinition.StandardTtl,
        CaptainsQuestionExpiry.CountsAsNo,
        CaptainsQuestionDefinition.StandardMaxAsks,
        AnswerIsFinalForCycle: true,
        TimeoutReasonSuffix: " (gsx.deice.questionTimeoutMinutes)");

    public DeiceRequestStore(GroundOpsSignals signals)
        : base(QuestionDefinition, DeiceRequestSnapshot.Empty, signals)
    {
    }

    /// <summary>Raised once per cycle when the sequencer reports the DeIce step's turn has
    /// come (<see cref="MarkStepNext"/>) — the policy service evaluates on it.</summary>
    public event EventHandler? StepBecameNext;

    /// <summary>Publishes the policy's verdict. An <c>Ask</c> verdict raises the question
    /// (once — a re-evaluation with the same verdict keeps the open question); a
    /// <c>Request</c> verdict marks the cycle; anything else only records itself. A verdict
    /// never un-does an answer already given this cycle.</summary>
    /// <param name="questionTtl">How long the question stands (null = <see cref="DeiceRequestSnapshot.QuestionTtl"/>).</param>
    /// <param name="keepOpenOnTimeout">True: an unanswered question is not declined when its
    /// TTL passes (<see cref="ExpireOverdue"/>) — icing conditions with
    /// <c>gsx.deice.remindWhenUnanswered</c> on.</param>
    /// <param name="atPad">True: the treatment is planned for the pad after the pushback
    /// (<c>gsx.deice.location = remotePad</c>) — nothing is called at the stand.</param>
    public void Publish(
        DeicePolicyVerdict verdict,
        string reason,
        double? oatC,
        string precip,
        string? icao,
        string prompt,
        TimeSpan? questionTtl = null,
        bool keepOpenOnTimeout = false,
        bool atPad = false)
    {
        ArgumentNullException.ThrowIfNull(reason);
        ArgumentNullException.ThrowIfNull(precip);
        ArgumentNullException.ThrowIfNull(prompt);

        // The auto verdict is the policy's decision, not the captain's answer: recorded with
        // source "policy" and no Answered edge (the live event stream has no gsx-deice-policy
        // line for it, 2026-10-09).
        Commit(
            s =>
            {
                var now = DateTimeOffset.UtcNow;
                var next = s with
                {
                    Verdict = verdict,
                    Reason = reason,
                    OatC = oatC,
                    Precip = precip,
                    Icao = icao,
                    DecidedAtUtc = now,
                    AtPad = atPad,
                    KeepOpenOnTimeout = keepOpenOnTimeout && verdict == DeicePolicyVerdict.Ask,
                    KeptOpenAfterTimeout = s.KeptOpenAfterTimeout && verdict == DeicePolicyVerdict.Ask,
                    DeferredByCaptain = s.DeferredByCaptain && verdict == DeicePolicyVerdict.Ask,
                };

                if (s.Asking.Answer is not null)
                {
                    return next;
                }

                return verdict switch
                {
                    DeicePolicyVerdict.Request => next.WithAsking(CaptainsQuestionRules.Accept(next.Asking, "policy", now)),
                    DeicePolicyVerdict.Ask => next.WithAsking(CaptainsQuestionRules.Ask(next.Asking, Definition, prompt, [], null, questionTtl, now)),
                    // Conditions no longer call for it (or no data): withdraw an unanswered
                    // question rather than leave the departure holding on a stale one.
                    _ => next.WithAsking(CaptainsQuestionRules.Withdraw(next.Asking)),
                };
            },
            announceAnswer: false);
    }

    /// <summary>Raised when an unanswered question passed its TTL and was kept open instead of
    /// declined (rc.19, 2026-12-15) — the policy service logs it.</summary>
    public event EventHandler? KeptOpen;

    /// <summary>
    /// The TTL verdict for this question. 2026-12-14 EFRO: the question went unanswered for
    /// five minutes in freezing precipitation (the microphone was dead), was recorded
    /// "declined (timeout)", and the Before Start checklist completed with no word about it.
    /// With <see cref="DeiceRequestSnapshot.KeepOpenOnTimeout"/> the timeout does not decline:
    /// the question loses its TTL and stays on the Status board and answerable by voice, but
    /// it stops holding the departure sequence
    /// (<see cref="DeiceRequestSnapshot.HoldsDeparture"/>) — an unanswered question must
    /// never block the push. Without the flag the base rule applies, as before.
    /// </summary>
    public override CaptainsQuestionExpiry ExpireOverdue(DateTimeOffset nowUtc)
    {
        var kept = false;
        Update(s =>
        {
            if (!s.KeepOpenOnTimeout || s.KeptOpenAfterTimeout
                || s.Asking.Question is not { Ttl: not null } question || question.OpenAt(nowUtc))
            {
                return s;
            }

            // The same question object with no TTL: no QuestionRaised edge (it is not asked
            // again here — the reminders do that), only a Changed for the web card.
            kept = true;
            return s with
            {
                KeptOpenAfterTimeout = true,
                Asking = s.Asking with { Question = question with { Ttl = null } },
            };
        });

        if (kept)
        {
            KeptOpen?.Invoke(this, EventArgs.Empty);
            return CaptainsQuestionExpiry.Never;
        }

        return base.ExpireOverdue(nowUtc);
    }

    /// <summary>Raised when the captain put the open question off ("de-icing later").</summary>
    public event EventHandler? Deferred;

    /// <summary>
    /// The captain said "de-icing later" while the question was open (flight of 2026-12-15:
    /// "Request de-icing later, and no additional threats" was only stored as a threat line).
    /// Not an answer and not a decline: the question stays open with no TTL, on the Status
    /// board and answerable by voice, it stops holding the departure sequence, and the FO
    /// asks again at the reminder moments (<see cref="Remind"/>). False when no question is
    /// open; true also when it was put off before.
    /// </summary>
    public bool Defer(string source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        var open = false;
        var changed = false;
        Update(s =>
        {
            if (s.Asking.Answer is not null || s.Asking.Question is not { } question)
            {
                return s;
            }

            open = true;
            if (s.DeferredByCaptain && s.KeptOpenAfterTimeout && question.Ttl is null)
            {
                return s;
            }

            changed = true;
            return s with
            {
                KeptOpenAfterTimeout = true,
                DeferredByCaptain = true,
                Asking = s.Asking with { Question = question with { Ttl = null } },
            };
        });

        if (changed)
        {
            Deferred?.Invoke(this, EventArgs.Empty);
        }

        return open;
    }

    /// <summary>Asks the kept-open question once more at a named moment ("beforeStart",
    /// "pushback") — each moment at most once per departure. The question as re-raised (with
    /// <see cref="CaptainsQuestion.Reminder"/> set, so the FO words it as a reminder), or null
    /// when no kept-open question stands or this moment was used.</summary>
    public CaptainsQuestion? Remind(string moment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moment);
        return Commit(s =>
        {
            if (!s.KeptOpenAfterTimeout || s.Asking.Question is not { } question || HasMoment(s.Reminded, moment))
            {
                return s;
            }

            return s with
            {
                Reminded = AddMoment(s.Reminded, moment),
                Asking = s.Asking with
                {
                    Question = question with { AskedAtUtc = DateTimeOffset.UtcNow, Attempt = question.Attempt + 1, Reminder = true },
                },
            };
        }).Raised;
    }

    /// <summary>True once per departure when the question was declined by the clock (source
    /// <c>timeout</c>) — the caller then says "De-icing was not requested." at the pushback
    /// request. False for every other state and on every later call.</summary>
    public bool TakeTimeoutNote()
    {
        const string Moment = "timeoutNote";
        var due = false;
        Update(s =>
        {
            if (s.Asking.Answer is not { Accepted: false, Source: "timeout" } || HasMoment(s.Reminded, Moment))
            {
                return s;
            }

            due = true;
            return s with { Reminded = AddMoment(s.Reminded, Moment) };
        });
        return due;
    }

    private static bool HasMoment(string reminded, string moment)
        => reminded.Split(',', StringSplitOptions.RemoveEmptyEntries).Contains(moment, StringComparer.Ordinal);

    private static string AddMoment(string reminded, string moment)
        => reminded.Length == 0 ? moment : reminded + "," + moment;

    /// <summary>Puts back the answer of this departure after an app restart (issue #166, EGLL
    /// 2026-11-14 — see <see cref="DeiceVerdictMemory"/>). No <see cref="ICaptainsQuestionStore.Answered"/>
    /// edge: the answer was announced, logged and acted on in the session that received it —
    /// a second edge would write a second <c>gsx-deice-policy</c> answer and, for a "yes" after
    /// the sequence completed, call de-icing a second time. True when the answer was taken.</summary>
    public bool Restore(DeiceVerdictMemory saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        var taken = false;
        Update(s =>
        {
            var next = saved.ApplyTo(s);
            taken = !ReferenceEquals(next, s);
            return next;
        });
        return taken;
    }

    /// <summary>GSX completed a de-icing treatment (the relay reports it, once per treatment).
    /// A later treatment replaces the earlier one: the holdover time counts from the last.
    /// No question edge - the answer of the cycle stands as it was.</summary>
    public void MarkCompleted(DeiceCompletion completion)
    {
        ArgumentNullException.ThrowIfNull(completion);
        Update(s => s with { Completed = completion });
    }

    /// <summary>The departure sequencer reports the DeIce step's turn has come (every earlier
    /// service done or skipped, the plan gate passed). Idempotent per cycle. A question that
    /// was asked earlier and still stands is re-asked once, with a fresh TTL — the captain
    /// may have been busy at boarding complete; now it is the only thing left.</summary>
    public void MarkStepNext()
    {
        var first = false;
        Commit(s =>
        {
            if (s.StepNext)
            {
                return s;
            }

            first = true;
            return (s with { StepNext = true }).WithAsking(CaptainsQuestionRules.ReAsk(s.Asking, Definition, DateTimeOffset.UtcNow));
        });

        if (first)
        {
            StepBecameNext?.Invoke(this, EventArgs.Empty);
        }
    }
}
