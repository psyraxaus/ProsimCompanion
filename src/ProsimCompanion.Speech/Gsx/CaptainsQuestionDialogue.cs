using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Hosting;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.Gsx;

/// <summary>
/// The FO voices whatever captain's question is open (architecture review C2): one dialogue
/// over every Core <see cref="ICaptainsQuestionStore"/>, driven by one
/// <see cref="CaptainsQuestionPhrases"/> table per question. It borrows the mic, speaks the
/// table's prompt, listens twice (12 s each), hands each utterance to the table's
/// interpretation hook and writes the store — yes/no, a pick, or the table's own settle.
/// <para>Silence is not an answer (issue #166, EFHK 2026-10-10: 32 s of silence declined the
/// de-icing question, and GSX's own offer was then accepted against that decline). After two
/// listens — or "your call" — the FO hands the decision back with a word and LEAVES THE
/// QUESTION OPEN: the web card, the commands, GSX's own menu and the store's TTL settle it.
/// Before C2 that rule held for de-icing alone; the turnaround question declined itself on
/// silence and the pushback question withdrew itself. The store re-raises a question when
/// its raiser asks again (the de-icing step's turn, attempt 2); this dialogue voices that too.
/// Startup module: the host calls <see cref="Start"/>.</para>
/// </summary>
public sealed class CaptainsQuestionDialogue : IStartupModule, IDisposable
{
    /// <summary>One listening window.</summary>
    public static TimeSpan ListenTimeout { get; } = TimeSpan.FromSeconds(12);

    /// <summary>Listens per ask before the FO hands the decision back.</summary>
    public const int MaxListens = 2;

    private readonly IReadOnlyList<ICaptainsQuestionStore> _stores;
    private readonly Dictionary<string, (ICaptainsQuestionStore Store, CaptainsQuestionPhrases Table)> _questions;
    private readonly IMicOwnership _mic;
    private readonly ISpeechArbiter _arbiter;
    private readonly IOptionsMonitor<GsxOptions> _options;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<CaptainsQuestionDialogue> _logger;
    private readonly Checklists.ChecklistActivity? _checklist;
    private readonly Core.State.FoAvailabilityStore? _foAvailability;
    private readonly QuestionHearingNote? _hearingNote;
    private readonly CancellationTokenSource _stopping = new();
    private int _running;

    /// <summary>How often a waiting question looks again.</summary>
    internal static readonly TimeSpan WaitSlice = TimeSpan.FromMilliseconds(250);

    /// <summary>The wait between two looks - replaceable by tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    public CaptainsQuestionDialogue(
        IEnumerable<ICaptainsQuestionStore> stores,
        IEnumerable<CaptainsQuestionPhrases> tables,
        IMicOwnership mic,
        ISpeechArbiter arbiter,
        IOptionsMonitor<GsxOptions> options,
        JsonlEventLog eventLog,
        ILogger<CaptainsQuestionDialogue> logger,
        Checklists.ChecklistActivity? checklist = null,
        Core.State.FoAvailabilityStore? foAvailability = null,
        QuestionHearingNote? hearingNote = null)
    {
        _hearingNote = hearingNote;
        _checklist = checklist;
        _foAvailability = foAvailability;
        ArgumentNullException.ThrowIfNull(stores);
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(mic);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);
        _mic = mic;
        _arbiter = arbiter;
        _options = options;
        _eventLog = eventLog;
        _logger = logger;
        _stores = [.. stores];

        // Two tables for one topic is a wiring bug worth failing loudly on, not a
        // last-writer-wins.
        var tableByTopic = tables.ToDictionary(t => t.Topic, StringComparer.Ordinal);
        var questions = new Dictionary<string, (ICaptainsQuestionStore, CaptainsQuestionPhrases)>(StringComparer.Ordinal);
        foreach (var store in _stores)
        {
            if (tableByTopic.TryGetValue(store.Definition.Topic, out var table))
            {
                questions[store.Definition.Topic] = (store, table);
            }
        }

        _questions = questions;
    }

    public void Start()
    {
        foreach (var store in _stores)
        {
            if (_questions.ContainsKey(store.Definition.Topic))
            {
                store.QuestionRaised += OnQuestionRaised;
            }
            else
            {
                _logger.LogInformation(
                    "Captain's question {Topic} has no phrase table — answered on the web and by command only",
                    store.Definition.Topic);
            }
        }
    }

    public void Dispose()
    {
        foreach (var store in _stores)
        {
            store.QuestionRaised -= OnQuestionRaised;
        }

        _stopping.Cancel();
    }

    private void OnQuestionRaised(object? sender, CaptainsQuestion question) => _ = RunAsync(question, _stopping.Token);

    /// <summary>Why this question cannot be voiced right now; null when it can. A running
    /// spoken checklist comes first (LGTS 2026-12-12 on rc.16: the wrong-frequency question was
    /// voiced between two Cockpit Preparation items and recognition never came back) - no
    /// question interrupts one (owner decision 2026-12-12); a held checklist is not running.
    /// The walkaround is one more state (same flight, LGTS-EFHK: the wrong-frequency question
    /// was voiced at 00:38:26Z, the FO outside from 00:35:41Z to 00:43:28Z): the question is
    /// voiced after the walkaround report, if it still stands.</summary>
    private string? WaitReason()
        => _foAvailability?.IsAway == true ? "fo-away"
            : _checklist?.Busy == true ? "checklist"
            : _mic.IsBorrowed ? "microphone"
            : Volatile.Read(ref _running) == 1 ? "question"
            : null;

    /// <summary>Waits for this question's turn and takes the microphone. Until 2026-12-12 a
    /// question that could not borrow was skipped ("microphone already borrowed") and never
    /// voiced; now it waits - the web card shows it meanwhile - and is voiced once, later, if
    /// it still stands. Null when it was settled, replaced or timed out while it waited.</summary>
    private async Task<IDisposable?> TakeTurnAsync(
        ICaptainsQuestionStore store, CaptainsQuestionPhrases table, CaptainsQuestion question, CancellationToken cancellationToken)
    {
        string? firstReason = null;
        var waited = TimeSpan.Zero;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (firstReason is not null && !Equals(store.Asking.Question, question))
            {
                _logger.LogInformation("{Question} settled while it waited ({Reason}) - not voiced", table.LogName, firstReason);
                _eventLog.Record("voice.question-deferred", new { topic = question.Topic, reason = firstReason, waitedMs = (int)waited.TotalMilliseconds, outcome = "withdrawn" });
                return null;
            }

            var reason = WaitReason();
            if (reason is null)
            {
                if (Interlocked.Exchange(ref _running, 1) == 1)
                {
                    reason = "question";
                }
                else
                {
                    try
                    {
                        var scope = _mic.Borrow(table.MicOwner);
                        if (firstReason is not null)
                        {
                            _eventLog.Record("voice.question-deferred", new { topic = question.Topic, reason = firstReason, waitedMs = (int)waited.TotalMilliseconds, outcome = "voiced" });
                        }

                        return scope;
                    }
                    catch (InvalidOperationException)
                    {
                        Interlocked.Exchange(ref _running, 0);
                        reason = "microphone";
                    }
                }
            }

            if (firstReason is null)
            {
                firstReason = reason;
                _logger.LogInformation("{Question} waits - {Reason} first; the web card shows it meanwhile", table.LogName, reason);
            }

            await Delay(WaitSlice, cancellationToken).ConfigureAwait(false);
            waited += WaitSlice;
        }
    }

    /// <summary>Voices one question; public so tests can drive it directly.</summary>
    public async Task RunAsync(CaptainsQuestion question, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (!_questions.TryGetValue(question.Topic, out var entry))
        {
            _logger.LogDebug("Captain's question {Topic} raised with no phrase table — not voiced", question.Topic);
            return;
        }

        await RunAsync(entry.Store, entry.Table, question, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunAsync(ICaptainsQuestionStore store, CaptainsQuestionPhrases table, CaptainsQuestion question, CancellationToken cancellationToken)
    {
        if (!_options.CurrentValue.VoiceControlEnabled)
        {
            return; // the web card's buttons, the commands and the TTL answer it instead
        }

        IDisposable? scope;
        try
        {
            scope = await TakeTurnAsync(store, table, question, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return; // shutting down while it waited
        }

        if (scope is null)
        {
            return;
        }

        // From here _running is ours: the finally below gives it back.
        try
        {
            using (scope)
            {
                _eventLog.Record(table.EventName, table.RaisedPayload(question));
                await _arbiter.SpeakAsync(table.SpokenPrompt(question), SpeechPriority.High, cancellationToken).ConfigureAwait(false);

                // The FO cannot hear the answer (no microphone input): say so once after the
                // question (speech.questionHearingNote, off by default). With listening
                // paused the line comes 20 s later, if the toggle was not pressed (2026-12-19).
                if (_hearingNote?.Take(question.Topic) is { } unheard)
                {
                    await _arbiter.SpeakAsync(unheard, SpeechPriority.High, cancellationToken).ConfigureAwait(false);
                }
                var grammar = table.Grammar(question);
                var repeat = table.RepeatPrompt ?? table.SpokenPrompt;

                var handedBack = false;
                for (var listen = 0; listen < MaxListens && !handedBack; listen++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!store.Asking.QuestionStands)
                    {
                        return; // answered elsewhere (web button, command, direct call, GSX settled it)
                    }

                    var heard = await _mic.ListenAsync(grammar, ListenTimeout, cancellationToken).ConfigureAwait(false);
                    if (heard is null)
                    {
                        continue;
                    }

                    var text = CommandMatcher.Normalize(heard);
                    if (ConfirmVocabulary.SayAgain.Any(s => text.Contains(s, StringComparison.Ordinal)))
                    {
                        await _arbiter.SpeakAsync(repeat(question), SpeechPriority.High, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    var reply = table.Interpret(heard, question);
                    switch (reply?.Kind)
                    {
                        case QuestionReplyKind.Yes:
                            Record(table, table.AnsweredPayload(question, reply, heard));
                            store.Accept("voice");
                            await ReadBackAsync(table.YesLine(question), cancellationToken).ConfigureAwait(false);
                            return;

                        case QuestionReplyKind.No:
                            Record(table, table.AnsweredPayload(question, reply, heard));
                            store.Decline("voice", $"captain said '{heard}'");
                            await ReadBackAsync(table.NoReadback, cancellationToken).ConfigureAwait(false);
                            return;

                        case QuestionReplyKind.Pick:
                            if (store.Choose(reply.Choice!.Label, "voice"))
                            {
                                Record(table, table.AnsweredPayload(question, reply, heard));
                                await ReadBackAsync(table.PickReadback?.Invoke(reply.Choice), cancellationToken).ConfigureAwait(false);
                            }

                            return;

                        case QuestionReplyKind.Settled:
                            reply.Apply?.Invoke();
                            Record(table, table.AnsweredPayload(question, reply, heard));
                            return;

                        case QuestionReplyKind.HandBack:
                            handedBack = true;
                            break;

                        default:
                            // What was heard and not understood goes to the session (rc.20,
                            // CE: two answers to the pushback question left no trace).
                            Record(table, table.UnrecognisedPayload?.Invoke(question, heard, listen + 1));
                            await _arbiter.SpeakAsync(table.UnclearPrompt(question), SpeechPriority.High, cancellationToken).ConfigureAwait(false);
                            break;
                    }
                }

                // Nobody answered (or the captain handed it back): the question stays open on
                // the store — only the TTL, a button, a command or GSX's own menu settle it
                // (#166). The FO says so once and gives the mic back.
                var asking = store.Asking;
                _eventLog.Record(table.EventName, table.UnansweredPayload(question, asking));
                // A table may have nothing to say here (the tune offer, 2026-11-16: no answer = nothing).
                var unanswered = table.UnansweredPhrase(question, asking);
                if (!string.IsNullOrWhiteSpace(unanswered))
                {
                    await _arbiter.SpeakAsync(unanswered, SpeechPriority.Normal, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Question} dialogue failed", table.LogName);
        }
        finally
        {
            // The dialogue is over: no late "Listening is paused." for this question.
            _hearingNote?.Settle(question.Topic);
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private void Record(CaptainsQuestionPhrases table, object? payload)
    {
        if (payload is not null)
        {
            _eventLog.Record(table.EventName, payload);
        }
    }

    private Task ReadBackAsync(string? text, CancellationToken cancellationToken)
        => text is null ? Task.CompletedTask : _arbiter.SpeakAsync(text, SpeechPriority.High, cancellationToken);
}
