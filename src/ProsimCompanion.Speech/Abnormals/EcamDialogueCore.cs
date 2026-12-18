using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.Abnormals;

/// <summary>
/// The speak/listen/verify surface the ECAM dialogue core drives — production adapts it onto
/// the arbiter, <see cref="IMicOwnership"/> and the dataref cache; tests script it. SpeakAsync
/// must resolve only at the prompt's terminal outcome, because the core opens each listen
/// window strictly after the preceding prompt finishes.
/// </summary>
public interface IEcamDialogueIo
{
    /// <summary>Speaks a prompt, resolving at its terminal outcome (spoken/dropped/…).</summary>
    Task SpeakAsync(string text, CancellationToken cancellationToken);

    /// <summary>Listens with the given grammar and resolves with the recognized utterance
    /// (trimmed), or null on timeout.</summary>
    Task<string?> ListenAsync(IReadOnlyList<string> grammar, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>Evaluates a dataref condition against the live aircraft; null when the
    /// condition cannot be read right now (disconnected/stale/no value yet) — the dialogue
    /// then asks the pilot instead of pretending to know.</summary>
    bool? TryEvaluate(VerifyCondition condition);
}

/// <summary>
/// The interactive ECAM abnormal dialogue state machine (Prosim2FO
/// <c>AbnormalProcedureEngine</c> semantics, re-implemented): each action line is spoken and
/// then <b>gated on the pilot</b> — the line's own <c>confirm</c> phrases (or any
/// <see cref="ConfirmVocabulary.Affirm"/> word) advance it; "standby" pauses until a continue
/// phrase; "say again" repeats; "skip" abandons the line. Lines with a <c>verify</c> dataref
/// are checked after the pilot confirms, re-prompting a discrepancy before offering
/// continue-unverified/standby; lines with a branch <c>condition</c> are skipped when it reads
/// false and referred to the pilot when it cannot be read. Status lines and the closing call
/// are read straight through. Pure over the injected speak/listen/verify seam so the whole
/// sequencing is testable with scripted answers — no recognizers, timers or audio. Mic
/// ownership, announcement, serialization and skip-if-cleared live in
/// <see cref="FailureMonitor"/>. Detect-and-report only: the FO never actuates anything.
/// </summary>
public sealed class EcamDialogueCore
{
    /// <summary>Default pilot-response window per prompt — Prosim2FO's
    /// <c>abnormals.confirmTimeoutSeconds</c> default (20 s, clamped ≥ 3). Live value from
    /// <see cref="AbnormalsOptions.ConfirmTimeoutSeconds"/> since 2026-10-08.</summary>
    public static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Re-poll window while standing by — the FO listens silently in these slices
    /// (no re-prompt between them) until a continue phrase arrives.</summary>
    public static readonly TimeSpan StandbyPollTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Default verification mismatches tolerated before offering continue/standby
    /// (Prosim2FO's <c>abnormals.maxVerifyRetries</c> default).</summary>
    public const int MaxVerifyRetries = 1;

    /// <summary>Default consecutive unanswered line windows before the FO stops re-prompting
    /// and stands by on its own. Deliberate deviation from Prosim2FO, which re-prompted "Say
    /// again, or say standby." forever: a busy (or recognizer-less) flight deck gets three
    /// nudges, then a quiet resumable standby instead of a nag loop. 0 = forever.</summary>
    public const int MaxSilentPrompts = 3;

    private readonly Func<AbnormalsOptions> _options;

    private TimeSpan ConfirmWindow
        => TimeSpan.FromSeconds(Math.Max(3, _options().ConfirmTimeoutSeconds));

    private int VerifyRetries => Math.Max(0, _options().MaxVerifyRetries);

    /// <summary>0 in the options means "never give up" — mapped to int.MaxValue so the
    /// comparison below never trips.</summary>
    private int SilentPromptLimit
        => _options().MaxSilentPrompts <= 0 ? int.MaxValue : _options().MaxSilentPrompts;

    // Global dialogue vocabulary — carried verbatim from Prosim2FO AbnormalProcedureEngine.
    internal static readonly string[] StandbyPhrases = ["standby", "stand by"];
    internal static readonly string[] ContinuePhrases = ["continue", "continue ecam", "continue checklist", "proceed"];
    internal static readonly string[] SayAgainPhrases = ["say again", "repeat"];
    internal static readonly string[] SkipPhrases = ["skip", "skip this", "skip line"];

    /// <summary>Whole-procedure escape (issue #56 — the 2026-08-15 flight had NO way out of a
    /// stuck dialogue short of killing the app). Recognized in every dialogue window,
    /// including standby.</summary>
    internal static readonly string[] AbortPhrases =
        ["cancel ecam", "abort ecam", "stop ecam", "cancel the ecam"];

    /// <summary>The corrective action did not work and the pilot is accepting that (issue
    /// #103 — the 2026-08-23 GEN fault run had no way to say "the reset failed, we carry
    /// the fault"): the line closes without its verify, and the dialogue moves on to the
    /// condition-matching fallback actions and the STATUS review.</summary>
    internal static readonly string[] FaultRemainsPhrases =
        ["fault remains", "the fault remains", "no change", "fault persists", "still failed"];

    /// <summary>Give up on all remaining actions and go straight to STATUS — for when the
    /// pilot cannot work the drill at all right now but still wants the summary.</summary>
    internal static readonly string[] UnablePhrases = ["unable"];

    private enum LineInput
    {
        None,
        Confirm,
        Standby,
        SayAgain,
        Skip,
        Abort,
        FaultRemains,
        Unable,
    }

    private enum LineOutcome
    {
        Completed,
        Skipped,
        Aborted,
        Unable,
    }

    /// <summary>The topic of the hearing note for an ECAM confirm.</summary>
    public const string HearingTopic = "ecam.confirm";

    private readonly IEcamDialogueIo _io;
    private readonly JsonlEventLog _eventLog;
    private readonly Func<string, string?>? _hearingNote;

    internal async Task SayHearingNoteAsync(CancellationToken cancellationToken)
    {
        if (_hearingNote?.Invoke(HearingTopic) is { } unheard)
        {
            await _io.SpeakAsync(unheard, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Optional <paramref name="options"/>: the live <c>abnormals</c> section; null
    /// (tests, degraded wiring) keeps the documented defaults above.</summary>
    /// <paramref name="hearingNote"/>: the "FO cannot hear you" line for a topic
    /// (<c>QuestionHearingNote.Take</c>, 2026-12-19); null = none.
    public EcamDialogueCore(
        IEcamDialogueIo io, JsonlEventLog eventLog, Func<AbnormalsOptions>? options = null,
        Func<string, string?>? hearingNote = null)
    {
        _hearingNote = hearingNote;
        ArgumentNullException.ThrowIfNull(io);
        ArgumentNullException.ThrowIfNull(eventLog);

        _io = io;
        _eventLog = eventLog;
        _options = options ?? (() => DefaultOptions);
    }

    private static readonly AbnormalsOptions DefaultOptions = new()
    {
        ConfirmTimeoutSeconds = (int)ConfirmTimeout.TotalSeconds,
        MaxVerifyRetries = MaxVerifyRetries,
        MaxSilentPrompts = MaxSilentPrompts,
    };

    /// <summary>
    /// Runs the full dialogue for an already-announced ECAM procedure: branch-gated action
    /// lines one at a time (each confirm-gated), then the status review straight through, then
    /// the closing call. Cancellation (shutdown) simply stops mid-line.
    /// </summary>
    public async Task RunAsync(AbnormalDefinition definition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);

        _eventLog.Record("abnormal.started", new { id = definition.Id, title = definition.Title });

        foreach (var line in definition.Actions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await ShouldApplyLineAsync(definition, line, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var outcome = await RunLineAsync(definition, line, cancellationToken).ConfigureAwait(false);
            if (outcome == LineOutcome.Aborted)
            {
                _eventLog.Record("abnormal.cancelled", new { id = definition.Id, reason = "voice" });
                await _io.SpeakAsync("ECAM cancelled. Resuming normal duties.", cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (outcome == LineOutcome.Unable)
            {
                // Straight to the STATUS review — the pilot cannot work the remaining
                // lines, but still gets the operational summary (issue #103).
                break;
            }
        }

        // The STATUS review is informational — read straight through, no confirmation.
        foreach (var status in definition.Status)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _io.SpeakAsync(status, cancellationToken).ConfigureAwait(false);
        }

        await _io.SpeakAsync("ECAM actions complete. Resuming normal duties.", cancellationToken)
            .ConfigureAwait(false);

        // Optional sanity check that the actions actually addressed the failure — reported,
        // never re-litigated with the pilot.
        var cleared = definition.ClearedWhen is null
            || _io.TryEvaluate(definition.ClearedWhen) == true;
        _eventLog.Record("abnormal.completed", new { id = definition.Id, title = definition.Title, cleared });
    }

    /// <summary>One action line: speak, wait for the pilot, and only leave on confirm
    /// (verified when authored), skip, abort, or a continue-past-unverified decision. A line
    /// whose verify condition already reads true is acknowledged without demanding a readback
    /// (issue #57 — the aircraft may have satisfied the line, or the whole fault self-cleared,
    /// while the dialogue was queued or nagging).</summary>
    private async Task<LineOutcome> RunLineAsync(
        AbnormalDefinition definition, AbnormalAction line, CancellationToken cancellationToken)
    {
        var grammar = BuildLineGrammar(line);
        var discrepancies = 0;
        var silentPrompts = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (line.Verify is not null && _io.TryEvaluate(line.Verify) == true)
            {
                // Also rescues a pilot whose phrasing never matches the grammar: performing
                // the action flips the dataref and the next pass lands here.
                await _io.SpeakAsync(line.Say, cancellationToken).ConfigureAwait(false);
                await AckAsync(line, cancellationToken).ConfigureAwait(false);
                _eventLog.Record("abnormal.line",
                    new { id = definition.Id, say = line.Say, outcome = "already-satisfied" });
                return LineOutcome.Completed;
            }

            await _io.SpeakAsync(line.Say, cancellationToken).ConfigureAwait(false);
            await SayHearingNoteAsync(cancellationToken).ConfigureAwait(false);

            var said = await _io.ListenAsync(grammar, ConfirmWindow, cancellationToken).ConfigureAwait(false);
            switch (Classify(said, line))
            {
                case LineInput.Abort:
                    return LineOutcome.Aborted;

                case LineInput.Standby:
                    silentPrompts = 0;
                    if (!await StandbyAsync(definition, "standby", cancellationToken).ConfigureAwait(false))
                    {
                        return LineOutcome.Aborted;
                    }

                    continue; // re-speak the line once resumed

                case LineInput.SayAgain:
                    silentPrompts = 0;
                    continue;

                case LineInput.Skip:
                    _eventLog.Record("abnormal.line", new { id = definition.Id, say = line.Say, outcome = "skipped" });
                    return LineOutcome.Skipped;

                case LineInput.FaultRemains:
                    // The pilot performed (or attempted) the action and reports it did not
                    // help — accept, never demand the verify, move to the next line (whose
                    // branch condition typically selects the carry-the-fault path).
                    _eventLog.Record("abnormal.line",
                        new { id = definition.Id, say = line.Say, outcome = "fault-remains" });
                    await _io.SpeakAsync("Understood — the fault remains.", cancellationToken)
                        .ConfigureAwait(false);
                    return LineOutcome.Completed;

                case LineInput.Unable:
                    _eventLog.Record("abnormal.line",
                        new { id = definition.Id, say = line.Say, outcome = "unable" });
                    await _io.SpeakAsync("Understood.", cancellationToken).ConfigureAwait(false);
                    return LineOutcome.Unable;

                case LineInput.None:
                    silentPrompts++;
                    if (silentPrompts >= SilentPromptLimit)
                    {
                        silentPrompts = 0;
                        if (!await StandbyAsync(definition, "silence", cancellationToken).ConfigureAwait(false))
                        {
                            return LineOutcome.Aborted;
                        }

                        continue;
                    }

                    await _io.SpeakAsync("Say again, or say standby.", cancellationToken).ConfigureAwait(false);
                    continue;

                case LineInput.Confirm:
                    silentPrompts = 0;
                    if (line.Verify is null)
                    {
                        await AckAsync(line, cancellationToken).ConfigureAwait(false);
                        _eventLog.Record("abnormal.line",
                            new { id = definition.Id, say = line.Say, confirmed = true, verified = (bool?)null });
                        return LineOutcome.Completed;
                    }

                    // Unreadable (null) counts as unverified — the FO never claims to have
                    // checked what it could not read.
                    var verified = _io.TryEvaluate(line.Verify) == true;
                    _eventLog.Record("abnormal.line",
                        new { id = definition.Id, say = line.Say, confirmed = true, verified });
                    if (verified)
                    {
                        await AckAsync(line, cancellationToken).ConfigureAwait(false);
                        return LineOutcome.Completed;
                    }

                    await _io.SpeakAsync(
                        line.Discrepancy ?? $"I don't yet have {line.Say} confirmed.", cancellationToken)
                        .ConfigureAwait(false);
                    discrepancies++;
                    if (discrepancies > VerifyRetries)
                    {
                        switch (await OfferStandbyAsync(cancellationToken).ConfigureAwait(false))
                        {
                            case LineInput.Abort:
                                return LineOutcome.Aborted;

                            case LineInput.Standby:
                                if (!await StandbyAsync(definition, "standby", cancellationToken).ConfigureAwait(false))
                                {
                                    return LineOutcome.Aborted;
                                }

                                discrepancies = 0;
                                continue;
                        }

                        // Continue, or no answer → proceed despite the unverified state (logged).
                        _eventLog.Record("abnormal.line",
                            new { id = definition.Id, say = line.Say, outcome = "continued-unverified" });
                        return LineOutcome.Completed;
                    }

                    continue; // re-speak and retry
            }
        }
    }

    /// <summary>Branch gate: a line with a <c>condition</c> is presented only when it reads
    /// true; an unreadable gate is referred to the pilot rather than guessed (timeout or a
    /// negative both skip).</summary>
    private async Task<bool> ShouldApplyLineAsync(AbnormalDefinition definition, AbnormalAction line, CancellationToken cancellationToken)
    {
        if (line.Condition is null)
        {
            return true;
        }

        var byDataref = _io.TryEvaluate(line.Condition);
        if (byDataref is bool decided)
        {
            _eventLog.Record("abnormal.branch",
                new { id = definition.Id, say = line.Say, apply = decided, by = "dataref" });
            return decided;
        }

        await _io.SpeakAsync($"Regarding: {line.Say}. Does this apply? Affirm or negative.", cancellationToken)
            .ConfigureAwait(false);
        await SayHearingNoteAsync(cancellationToken).ConfigureAwait(false);
        var said = await _io.ListenAsync(ConfirmVocabulary.All, ConfirmWindow, cancellationToken)
            .ConfigureAwait(false);
        var apply = said is not null
            && MatchesAny(CommandMatcher.Normalize(said), ConfirmVocabulary.Affirm);
        _eventLog.Record("abnormal.branch",
            new { id = definition.Id, say = line.Say, apply, by = "pilot" });
        return apply;
    }

    /// <summary>Pauses until the pilot says a continue phrase, listening silently in
    /// <see cref="StandbyPollTimeout"/> slices — the FO speaks once going in and once coming
    /// out, never in between. Only a MATCHED continue phrase resumes: the 2026-08-15 flight
    /// showed that resuming on any recognition (the previous behaviour) turns cockpit chatter
    /// and ATC calls into an endless resume/nag cycle (issue #56). Returns false when the
    /// pilot aborted the whole procedure instead of resuming.</summary>
    private async Task<bool> StandbyAsync(AbnormalDefinition definition, string reason, CancellationToken cancellationToken)
    {
        _eventLog.Record("abnormal.paused", new { id = definition.Id, reason });
        await _io.SpeakAsync("Standing by. Say continue ECAM when ready.", cancellationToken).ConfigureAwait(false);

        var grammar = ContinuePhrases.Concat(AbortPhrases).ToList();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var said = await _io.ListenAsync(grammar, StandbyPollTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (said is null)
            {
                continue; // silence — keep holding
            }

            var normalized = CommandMatcher.Normalize(said);
            if (MatchesAny(normalized, AbortPhrases))
            {
                return false;
            }

            if (MatchesAny(normalized, ContinuePhrases))
            {
                break;
            }

            // Recognized but unmatched speech (chatter, an ATC readback) holds the standby.
        }

        _eventLog.Record("abnormal.resumed", new { id = definition.Id });
        await _io.SpeakAsync("Continuing.", cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>After repeated verification mismatches: continue past the line, stand by, or
    /// abort? A continue phrase, unmatched speech <b>or a timeout</b> proceeds unverified —
    /// the dialogue never wedges on a line the aircraft disagrees with.</summary>
    private async Task<LineInput> OfferStandbyAsync(CancellationToken cancellationToken)
    {
        await _io.SpeakAsync("Say continue to proceed, or standby.", cancellationToken).ConfigureAwait(false);
        var grammar = ContinuePhrases.Concat(StandbyPhrases).Concat(AbortPhrases).ToList();
        var said = await _io.ListenAsync(grammar, ConfirmWindow, cancellationToken).ConfigureAwait(false);
        if (said is null)
        {
            return LineInput.None;
        }

        var normalized = CommandMatcher.Normalize(said);
        if (MatchesAny(normalized, AbortPhrases))
        {
            return LineInput.Abort;
        }

        return MatchesAny(normalized, StandbyPhrases) ? LineInput.Standby : LineInput.None;
    }

    private Task AckAsync(AbnormalAction line, CancellationToken cancellationToken)
        => string.IsNullOrWhiteSpace(line.Ack)
            ? Task.CompletedTask
            : _io.SpeakAsync(line.Ack, cancellationToken);

    /// <summary>Per-line grammar: the line's own confirm phrases, the generic affirmatives,
    /// and the global dialogue words (abort included — an escape must exist in EVERY window).</summary>
    internal static List<string> BuildLineGrammar(AbnormalAction line)
        => line.Confirm
            .Concat(ConfirmVocabulary.Affirm)
            .Concat(StandbyPhrases)
            .Concat(SayAgainPhrases)
            .Concat(SkipPhrases)
            .Concat(AbortPhrases)
            .Concat(FaultRemainsPhrases)
            .Concat(UnablePhrases)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Global words win over confirm phrases (so a JSON author cannot shadow
    /// "standby"); anything else — including a timeout — is <see cref="LineInput.None"/>.
    /// Matching is normalized whole-word containment, the checklist engine's rule (issue #56:
    /// the previous exact-equality match meant "okay, generator reset" answered nothing and
    /// the dialogue nagged forever).</summary>
    private static LineInput Classify(string? said, AbnormalAction line)
    {
        if (string.IsNullOrWhiteSpace(said))
        {
            return LineInput.None;
        }

        var normalized = CommandMatcher.Normalize(said);
        if (MatchesAny(normalized, AbortPhrases))
        {
            return LineInput.Abort;
        }

        if (MatchesAny(normalized, StandbyPhrases))
        {
            return LineInput.Standby;
        }

        if (MatchesAny(normalized, SayAgainPhrases))
        {
            return LineInput.SayAgain;
        }

        if (MatchesAny(normalized, SkipPhrases))
        {
            return LineInput.Skip;
        }

        // Before the confirm pools: "no change" and friends must never read as a generic
        // acknowledgement of the line (issue #103).
        if (MatchesAny(normalized, FaultRemainsPhrases))
        {
            return LineInput.FaultRemains;
        }

        if (MatchesAny(normalized, UnablePhrases))
        {
            return LineInput.Unable;
        }

        if (MatchesAny(normalized, line.Confirm) || MatchesAny(normalized, ConfirmVocabulary.Affirm))
        {
            return LineInput.Confirm;
        }

        return LineInput.None;
    }

    /// <summary>Normalized whole-word containment ("QNH set thanks" matches "set"; "reset"
    /// does not) against every phrase in the pool. <paramref name="normalizedText"/> must
    /// already be <see cref="CommandMatcher.Normalize"/>d.</summary>
    private static bool MatchesAny(string normalizedText, IEnumerable<string> phrases)
    {
        foreach (var phrase in phrases)
        {
            var normalizedPhrase = CommandMatcher.Normalize(phrase);
            if (normalizedPhrase.Length == 0)
            {
                continue;
            }

            if (normalizedText.Equals(normalizedPhrase, StringComparison.Ordinal)
                || $" {normalizedText} ".Contains($" {normalizedPhrase} ", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
