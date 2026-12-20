using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Checklists;

namespace ProsimCompanion.Speech.Recognition;

/// <summary>How the router resolved an utterance that belongs to the checklist run loop.</summary>
public enum RoutedResponseKind
{
    /// <summary>A phrase for the awaiting item (or the hold loop) to judge.</summary>
    Phrase,

    /// <summary>"skip" with no control monitor owning it.</summary>
    Skip,

    SayAgain,

    /// <summary>Rejected/uncaught while a response was pending — the item's flow answers.</summary>
    NotCaught,

    Hold,

    /// <summary>The pilot named the checklist that is on hold (2026-12-10): it goes on at the
    /// held line, it does not start again.</summary>
    ResumeNamed,

    /// <summary>The answer to the line a hold is parked on: the hold ends and the line takes it.</summary>
    HeldAnswer,
}

/// <summary>The checklist run loop's surface as the router sees it — the narrow seam
/// (campaign #82) that lets routing be tested without standing up a checklist engine.</summary>
public interface IChecklistRoutingHost
{
    /// <summary>The item currently awaiting its answer, if any.</summary>
    ChecklistItemDefinition? AwaitingItem { get; }

    /// <summary>True while any response source (item window or hold loop) is pending.</summary>
    bool ResponsePending { get; }

    /// <summary>True when fully idle — no run, no awaiting item, no pending response.</summary>
    bool IsIdle { get; }

    /// <summary>True while a checklist run is in progress (reading, awaiting, between two
    /// items, held). Unlike <see cref="IsIdle"/> it is false again when the run has ended.</summary>
    bool RunActive => !IsIdle;

    /// <summary>What the run wants a listening window for right now (the item's name, the held
    /// line's, "control check"); null between items and with no run.</summary>
    string? WindowWantedFor => AwaitingItem?.Say ?? HeldItem?.Say;

    /// <summary>Opens the window the run wants right now, again. False when it wants none.</summary>
    bool ReassertWindow() => false;

    /// <summary>True while the awaiting item's challenge carried a tech-log note ("- note, open
    /// tech log item: ...") in this run.</summary>
    bool NoteSpokenOnAwaitingItem => false;

    /// <summary>A fuel figure the captain said to the awaiting "Fuel Quantity" line, compared
    /// with the fuel on board; null when the option is off, the line is another one, the
    /// words hold no figure or the fuel on board is not known (2026-12-12).</summary>
    Checklists.FuelFigureVerdict? CheckFuelFigure(ChecklistItemDefinition item, string heard) => null;

    /// <summary>The fuel on board as the checklist says it ("nine thousand six hundred kilograms").</summary>
    string SpokenFuelOnBoard => "";

    /// <summary>The line a hold is parked on while the checklist is on hold ("hold the
    /// checklist" / "standby"); null otherwise.</summary>
    ChecklistItemDefinition? HeldItem => null;

    /// <summary>The name of the checklist that is running (or on hold); null when none is.</summary>
    string? ActiveChecklist => null;

    /// <summary>Cancels a control-monitor skip when one owns "skip"; false otherwise.</summary>
    bool TryCancelMonitorSkip();

    /// <summary>Whether the text is an accepted answer for the item (never the display-only
    /// ExpectedResponse).</summary>
    bool IsAcceptedAnswer(ChecklistItemDefinition item, string text);

    /// <summary>Delivers a routed response to the pending source (no-op when none).</summary>
    void Complete(RoutedResponseKind kind, string text);

    void CancelChecklist();

    void RestartActive();

    void StartChecklist(string name);
}

/// <summary>
/// The utterance router (CONTEXT.md): decides what a recognized utterance means right now —
/// value-parse feature, checklist answer, global command, voice feature, memory drill,
/// checklist start, gray-band confirmation, free-form question (#149), or idle miss — by the fixed precedence order the
/// predecessor established. Extracted from <see cref="SpokenChecklistEngine"/> (campaign #82):
/// the engine keeps the checklist run loop and exposes it through
/// <see cref="IChecklistRoutingHost"/>; the router owns interpretation, the closed grammar
/// (disabled features excluded), and the idle listening window.
/// </summary>
public sealed class UtteranceRouter : IDisposable
{
    private readonly UtteranceInterpreter _interpreter;
    private readonly ICommandIntentResolver? _intent;
    private readonly ChecklistService _checklists;
    private readonly Abnormals.FailureMonitor _failures;
    private readonly VoiceFeatureRoster _roster;
    private readonly IRecognitionWindow _recognition;
    private IStandingWindow? _standing;
    private readonly IMicOwnership _micOwnership;
    private readonly ISpeechArbiter _arbiter;

    // The FO out of the cockpit (issue #196): features that are not declared available while
    // the FO is away are skipped, and the idle miss answers with the one away line instead.
    private readonly Core.State.FoAvailabilityStore? _foAvailability;
    private readonly SpeechStatusStore? _speechStatus;
    private bool _skippedWhileAway;
    private readonly Persona.PhraseBank _phrases;
    private readonly Persona.PersonaService _persona;
    private readonly LlmHealthStore _llmHealth;
    private readonly ILogger<UtteranceRouter> _logger;

    // Optional (tests construct the router bare): phase-aware reject suppression, issue #67.
    private readonly Core.Flight.IFlightPhaseSource? _flightPhase;
    // Optional: the free-form question handler (issue #149), consulted last.
    private readonly IFreeFormQuestionHandler? _questions;
    // Optional: the heard-but-not-understood bookkeeping (issue #112).
    private readonly UnmatchedUtteranceTracker? _unmatched;
    // Optional: the live speech options — the clarifier's altitude floor (issue #177).
    private readonly IOptionsMonitor<SpeechOptions>? _options;
    // Optional: what the FO is waiting to hear, for the self-echo guard (issue #172).
    private readonly ExpectedReplyStore? _expectedReplies;

    /// <summary>Clock for the courtesy window (owner request 2026-10-25) — injectable for tests.</summary>
    private readonly TimeProvider _time;
    private readonly VoiceSignalStore? _signals;
    // Optional: the flow advisories, for a decline right after one (2026-12-10).
    private readonly Monitoring.IFlowAdvisoryDecline? _advisoryDecline;
    // Optional: the purser's cruise query, for an answer after its window closed (2026-12-12).
    private readonly Cabin.ICabinLateAnswer? _cabinLateAnswer;
    private readonly Cabin.ISeatbeltAnswer? _seatbeltAnswer;
    private readonly Core.EventLog.JsonlEventLog? _eventLog;

    /// <summary>Test seam: the checklist definitions instead of the ones the checklist
    /// service loaded from the user's config folder.</summary>
    internal Func<IReadOnlyList<ChecklistDefinition>>? DefinitionSource { get; set; }

    /// <summary>When the FO last spoke or acted on a command — a "thank you" inside
    /// <see cref="CourtesyReplyCore.ReplyWindow"/> of it is about that, anything later is a breath.</summary>
    private DateTimeOffset? _lastFoActivityUtc;
    private int _courtesyReplies;
    private int _crewCallReplies;
    private IChecklistRoutingHost? _host;
    private bool _started;
    private bool _llmOfflineAdvisoryGiven; // once per session (issue #66)

    public UtteranceRouter(
        UtteranceInterpreter interpreter,
        ChecklistService checklists,
        Abnormals.FailureMonitor failures,
        VoiceFeatureRoster roster,
        IRecognitionWindow recognition,
        IMicOwnership micOwnership,
        ISpeechArbiter arbiter,
        Persona.PhraseBank phrases,
        Persona.PersonaService persona,
        LlmHealthStore llmHealth,
        ILogger<UtteranceRouter> logger,
        Core.Flight.IFlightPhaseSource? flightPhase = null,
        IFreeFormQuestionHandler? questions = null,
        UnmatchedUtteranceTracker? unmatched = null,
        IOptionsMonitor<SpeechOptions>? options = null,
        ExpectedReplyStore? expectedReplies = null,
        TimeProvider? time = null,
        VoiceSignalStore? signals = null,
        Core.State.FoAvailabilityStore? foAvailability = null,
        ICommandIntentResolver? intent = null,
        Monitoring.IFlowAdvisoryDecline? advisoryDecline = null,
        Core.EventLog.JsonlEventLog? eventLog = null,
        Cabin.ICabinLateAnswer? cabinLateAnswer = null,
        Cabin.ISeatbeltAnswer? seatbeltAnswer = null,
        SpeechStatusStore? speechStatus = null)
    {
        _speechStatus = speechStatus;
        _seatbeltAnswer = seatbeltAnswer;
        _cabinLateAnswer = cabinLateAnswer;
        _advisoryDecline = advisoryDecline;
        _eventLog = eventLog;
        _foAvailability = foAvailability;
        _intent = intent;
        ArgumentNullException.ThrowIfNull(interpreter);
        ArgumentNullException.ThrowIfNull(checklists);
        ArgumentNullException.ThrowIfNull(failures);
        ArgumentNullException.ThrowIfNull(roster);
        ArgumentNullException.ThrowIfNull(recognition);
        ArgumentNullException.ThrowIfNull(micOwnership);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(phrases);
        ArgumentNullException.ThrowIfNull(persona);
        ArgumentNullException.ThrowIfNull(llmHealth);
        ArgumentNullException.ThrowIfNull(logger);

        _interpreter = interpreter;
        _checklists = checklists;
        _failures = failures;
        _roster = roster;
        _recognition = recognition;
        _micOwnership = micOwnership;
        _arbiter = arbiter;
        _phrases = phrases;
        _persona = persona;
        _llmHealth = llmHealth;
        _logger = logger;
        _flightPhase = flightPhase;
        _questions = questions;
        _unmatched = unmatched;
        _options = options;
        _expectedReplies = expectedReplies;
        _time = time ?? TimeProvider.System;
        _signals = signals;
    }

    /// <summary>Attaches the checklist run loop; called by the engine before Start. The open
    /// item's accepted phrases and expected response become expected replies for the
    /// self-echo guard (issue #172) — read lazily, so always the item open at that instant.</summary>
    public void Attach(IChecklistRoutingHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
        _expectedReplies?.RegisterAwaitingSource(() =>
        {
            var item = host.AwaitingItem;
            if (item is null)
            {
                return [];
            }

            return item.ExpectedResponse is { Length: > 0 } expected
                ? [.. item.AcceptedPhrases, expected]
                : item.AcceptedPhrases;
        });
    }

    /// <summary>Subscribes recognition + mic events and opens the idle window. Driven by the
    /// checklist engine's Start so bootstrap ordering stays exactly as before (#61).</summary>
    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _recognition.Accepted += OnRecognized;
        _recognition.Rejected += OnRejected;
        _arbiter.Observed += OnArbiterEvent;
        // A dialogue that borrowed the mic BEFORE this Start (bootstrap ordering — the
        // dialogue services start earlier) captured window-closed and would close our idle
        // window on release; re-assert it after every release instead (issue #61).
        _micOwnership.Released += OnMicReleased;
        OpenIdleWindow();
    }

    public void Dispose()
    {
        if (!_started)
        {
            return;
        }

        _recognition.Accepted -= OnRecognized;
        _recognition.Rejected -= OnRejected;
        _arbiter.Observed -= OnArbiterEvent;
        _micOwnership.Released -= OnMicReleased;
    }

    /// <summary>Idle grammar: every checklist's start phrases, drill phrases and the enabled
    /// features' phrases — always listening for a start.</summary>
    public void OpenIdleWindow()
        => (_standing ??= StandingWindow.For(_micOwnership, _recognition)).OpenStandingWindow(BuildRouteVocabulary(null));

    /// <summary>What a listening window is wanted for right now: "dialogue" while a borrowed
    /// listen runs, "checklist: Fuel Quantity" while an item (or a hold, or a control check)
    /// waits, "idle" with no run at all; null when none is wanted - the mic is borrowed and
    /// the dialogue is speaking, or the FO is between two checklist items.</summary>
    public string? WindowWantedFor()
    {
        if (!_started)
        {
            return null;
        }

        if (_micOwnership.IsBorrowed)
        {
            return _micOwnership.IsListening ? "dialogue" : null;
        }

        if (_host is not { } host)
        {
            return "idle";
        }

        return host.WindowWantedFor is { } wanted ? "checklist: " + wanted : host.RunActive ? null : "idle";
    }

    /// <summary>Puts the right window in place (2026-12-12): the borrowed listen's own, else
    /// the checklist's (an awaiting item, a hold, a control check), else the idle grammar when
    /// no checklist runs. Between two items of a running checklist nothing is opened - the run
    /// opens its next window itself. The one answer to "which window should be open now", for
    /// the mic release, "resume voice", "reset voice" and the watchdog. Returns what it opened.</summary>
    public string? ReestablishWindow()
    {
        if (!_started)
        {
            return null;
        }

        if (_micOwnership.IsBorrowed)
        {
            return _micOwnership is MicOwnership mic && mic.ReassertListenWindow() ? "dialogue" : null;
        }

        if (_host is { } host)
        {
            if (host.ReassertWindow())
            {
                return "checklist";
            }

            if (host.RunActive)
            {
                return null;
            }
        }

        OpenIdleWindow();
        return "idle";
    }

    /// <summary>Global commands + enabled feature phrases — the control-monitor window's
    /// grammar (skip/cancel and mid-check handovers keep working).</summary>
    public List<string> CommandAndFeaturePhrases()
    {
        var grammar = new List<string>(VoiceCommands.All);
        foreach (var feature in _roster.Enabled())
        {
            grammar.AddRange(feature.Phrases);
        }

        return grammar;
    }

    private void OnRecognized(object? sender, RecognizedEventArgs e)
    {
        // A borrowed mic means a guided dialogue (tech-log raise/rectify, shutdown offer) owns
        // recognition: normal routing — feature dispatch AND checklist answers — stands down.
        // A pending item's response source stays pending, so the checklist holds and resumes
        // when the borrow's disposal replays this router's window.
        if (_micOwnership.IsBorrowed || _host is not { } host)
        {
            return;
        }

        try
        {
            RouteUtterance(host, e);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Utterance routing failed");
        }
    }

    /// <summary>"Noted." / "Okay." after the tech-log note on a checklist line (LGTS 2026-12-12:
    /// both got "Didn't catch that."): the note is acknowledged, the FO says the challenge
    /// again and the line goes on waiting - it is never completed by such a word. Only when
    /// the line's challenge carried a note, and never a word the line itself accepts.</summary>
    private bool TryAcknowledgeNote(IChecklistRoutingHost host, ChecklistItemDefinition awaiting, string heard)
    {
        if (!host.NoteSpokenOnAwaitingItem
            || !ChecklistNoteAcknowledgement.IsAcknowledgement(CommandMatcher.Normalize(heard))
            || host.IsAcceptedAnswer(awaiting, heard))
        {
            return false;
        }

        _eventLog?.Record("checklist.note-acknowledged", new { item = awaiting.Say, heard });
        _logger.LogInformation("Tech-log note on \"{Item}\" acknowledged - the challenge again", awaiting.Say);
        host.Complete(RoutedResponseKind.SayAgain, "");
        return true;
    }

    /// <summary>A fuel figure as the answer to "Fuel Quantity" (LGTS 2026-12-12 on rc.16:
    /// "Nine thousand six hundred kilograms loaded." was refused twice at Before Start, FOB
    /// 9,600 kg). The host decides (option, line, fuel on board); this only completes or
    /// speaks. A figure that agrees completes the line with its own accepted word; one that
    /// does not gets "I see ... on board." and the challenge again - the line stays open and
    /// nothing goes to the unmatched list.</summary>
    private bool TryFuelFigure(IChecklistRoutingHost host, ChecklistItemDefinition awaiting, string heard)
    {
        if (host.CheckFuelFigure(awaiting, heard) is not { } verdict)
        {
            return false;
        }

        _eventLog?.Record("checklist.fuel-figure", new
        {
            item = awaiting.Say,
            heard,
            saidKg = (int)Math.Round(verdict.SaidKg),
            fuelOnBoardKg = (int)Math.Round(verdict.FuelOnBoardKg),
            toleranceKg = (int)Checklists.FuelQuantityAnswer.ToleranceKg,
            outcome = verdict.Agrees ? "accepted" : "disagrees",
        });
        if (verdict.Agrees && awaiting.AcceptedPhrases.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)) is { } accepted)
        {
            _logger.LogInformation("Fuel figure \"{Heard}\" agrees with the fuel on board - \"{Item}\" checked", heard, awaiting.Say);
            host.Complete(RoutedResponseKind.Phrase, accepted);
            return true;
        }

        if (verdict.Agrees)
        {
            return false; // a line with no accepted word of its own: nothing to complete it with
        }

        _logger.LogInformation("Fuel figure \"{Heard}\" does not agree with the fuel on board ({Fob:F0} kg)", heard, verdict.FuelOnBoardKg);
        _ = _arbiter.EnqueueAsync(new SpeechRequest(
            Checklists.FuelQuantityAnswer.DisagreeText(host.SpokenFuelOnBoard), SpeechPriority.Normal,
            Ttl: TimeSpan.FromSeconds(20), Tag: "checklist.fuel-figure"));
        host.Complete(RoutedResponseKind.SayAgain, "");
        return true;
    }

    /// <summary>After any mic borrow releases: the right window, whatever the release put back.
    /// The release restores the standing owner's last request, which is right when everybody
    /// used the gate - this is the second line: an awaiting item gets ITS window, and with no
    /// run the idle grammar is opened afresh (the captured one may pre-date Start, issue #61).
    /// Until 2026-12-12 this reopened the idle grammar only when the host was idle and trusted
    /// that "an awaiting item's window was captured correctly" - the lock-out of that day.</summary>
    private void OnMicReleased() => ReestablishWindow();

    private void OnRejected(object? sender, RecognizedEventArgs e)
    {
        if (_micOwnership.IsBorrowed || _host is not { } host)
        {
            return; // a dialogue owns the mic — its own listens handle rejection by timeout
        }

        // Empty-text rejections (silent PTT tap, timeout) are swallowed by design.
        if (!string.IsNullOrWhiteSpace(e.Text))
        {
            // "Okay." after a tech-log note is outside the line's grammar, so the offline
            // engine rejects it itself (2026-12-12): still the acknowledgement of the note.
            if (host.AwaitingItem is { } noted && TryAcknowledgeNote(host, noted, e.Text))
            {
                return;
            }

            if (host.AwaitingItem is { } fuelLine && TryFuelFigure(host, fuelLine, e.Text))
            {
                return;
            }

            // The engine heard words and threw them away itself (issue #112): still a miss
            // worth listing — a phrase the offline engine keeps rejecting is a grammar gap.
            _unmatched?.Record(e.Text, e.Confidence, ContextOf(host), UnmatchedReason.EngineReject);
            host.Complete(RoutedResponseKind.NotCaught, "");
        }
    }

    /// <summary>Where the pilot's words landed, for the unmatched list (issue #112): the
    /// awaiting checklist line, the hold loop, or idle.</summary>
    private static string ContextOf(IChecklistRoutingHost host)
        => host.AwaitingItem is { } item ? $"checklist: {item.Say}"
            : host.ResponsePending ? "checklist-hold"
            : "idle";

    private void RouteUtterance(IChecklistRoutingHost host, RecognizedEventArgs e)
    {
        var awaiting = host.AwaitingItem;
        var responsePending = host.ResponsePending;

        // Value-parsing features (FCU, radios) get the RAW transcription first so numbers
        // survive — skipped while an item is awaiting an answer, and skipped when the text IS
        // an exact phrase somebody else owns (issue #137; the rule is the roster's
        // OwnsExactPhrase, a rank comparison, not a router special case).
        _skippedWhileAway = false;
        var normalizedHeard = CommandMatcher.Normalize(e.Text);

        // A decline right after a flow advisory is the answer to it (EGLL→EFHK on rc.13,
        // 2026-12-10: "No anti-ice." nine seconds after the icing advisory got "Repeat
        // please."). Idle only — while a line waits, "negative" may be that line's answer —
        // and never a phrase somebody owns. Only a plain refusal, or one that names the
        // advisory's own subject, is an answer; and what follows the "no" is never a command
        // ("negative, gear down" goes to the command, 2026-12-11).
        if (awaiting is null && !responsePending && _advisoryDecline is { } advisories
            && advisories.PendingAdvisory is { } pendingAdvisory
            && Monitoring.AdvisoryDecline.Rest(normalizedHeard, pendingAdvisory) is { } afterRefusal
            && !IsExactKnownPhrase(e.Text)
            && !IsCommand(afterRefusal)
            && advisories.TryAcknowledge(e.Text))
        {
            _logger.LogInformation("\"{Heard}\" taken as the answer to a flow advisory", e.Text);
            _signals?.Decided("AdvisoryDecline", e.Text);
            _lastFoActivityUtc = _time.GetUtcNow();
            return;
        }

        // The captain's seat-belt words (2026-12-14: "Not yet." to "Seat belt signs,
        // captain?" got "Repeat please"; the statement "Seat belts on." got "Say again?").
        // Idle only - while a line waits, "on" may be that line's answer - never a phrase
        // somebody owns, never a command; whole utterances only (SeatbeltWords).
        if (awaiting is null && !responsePending && _seatbeltAnswer is { } seatbelts
            && Cabin.SeatbeltWords.Classify(normalizedHeard) != Cabin.SeatbeltWordsKind.None
            && !IsExactKnownPhrase(e.Text)
            && !IsCommand(normalizedHeard)
            && seatbelts.TryTake(e.Text))
        {
            _signals?.Decided("SeatbeltAnswer", e.Text);
            _lastFoActivityUtc = _time.GetUtcNow();
            return;
        }

        // An answer to the purser's cruise query after its window closed (LGTS-EFHK
        // 2026-12-12: "Arrival." / "On time, smooth ahead." 45 s late got "Repeat please.").
        // Idle only, never a phrase somebody owns, never a command; the dialogue decides.
        if (awaiting is null && !responsePending && _cabinLateAnswer is { } cabin
            && !IsExactKnownPhrase(e.Text)
            && !IsCommand(normalizedHeard)
            && cabin.TryTakeLateAnswer(e.Text))
        {
            _signals?.Decided("CabinLateAnswer", e.Text);
            return;
        }

        // A checklist on hold has its own words (2026-12-10), read before anything is snapped.
        if (awaiting is null && host.HeldItem is { } held && TryRouteHeld(host, held, e.Text, normalizedHeard))
        {
            return;
        }

        if (awaiting is null && !IsExactKnownPhrase(e.Text))
        {
            foreach (var feature in _roster.EnabledValueParsers())
            {
                if (SkipWhileFoAway(feature))
                {
                    continue;
                }

                if (feature.TryHandle(e.Text))
                {
                    return;
                }
            }
        }

        // The pending line's answer, as heard, wins before anything is snapped or offered
        // (issue #205): the item window also carries every feature phrase, the snapper may
        // bend a spoken value towards one of them, and RouteText's own acceptance check then
        // sees the bent text. An accepted answer is the line's.
        // A fuel figure at "Fuel Quantity" is compared with the fuel on board first, when
        // that option is on (2026-12-12) - the value read-back below takes any figure.
        if (awaiting is not null && TryFuelFigure(host, awaiting, e.Text))
        {
            _signals?.Decided("FuelFigure", e.Text);
            _lastFoActivityUtc = _time.GetUtcNow();
            return;
        }

        if (awaiting is not null && host.IsAcceptedAnswer(awaiting, e.Text))
        {
            _logger.LogDebug("ASR heard \"{Heard}\" -> the answer to checklist line \"{Item}\"", e.Text, awaiting.Say);
            _signals?.Decided(nameof(InterpretKind.Resolved), e.Text);
            _lastFoActivityUtc = _time.GetUtcNow();
            host.Complete(RoutedResponseKind.Phrase, e.Text);
            return;
        }

        // The full name of ANOTHER checklist while a line waits is not an answer to the line
        // (2026-12-10, taxi in at EFHK: "Taxi in checklist." on the Taxi checklist's first
        // line was a failed answer; the pilot had to cancel first). The FO asks.
        if (awaiting is not null && host.ActiveChecklist is { } running
            && ResolveStart(normalizedHeard, null) is { } other
            && !other.Checklist.Equals(running, StringComparison.OrdinalIgnoreCase)
            && !IsSterileForClarifier())
        {
            _signals?.Decided("ChecklistSwitch", other.Checklist);
            _ = AskSwitchAsync(host, running, other.Checklist, e.Text);
            return;
        }

        // A control word glued to other speech while a checklist line waits (2026-10-25 EKCH→EFHK:
        // "… 80 degrees Celsius, skip," — the cabin PA plus the pilot's "skip"). The accepted
        // answer still wins when the whole transcript is one.
        if ((awaiting is not null || responsePending)
            && (awaiting is null || !host.IsAcceptedAnswer(awaiting, e.Text))
            && ChecklistControlWords.AtEdge(CommandMatcher.Normalize(e.Text)) is { } controlWord)
        {
            _logger.LogInformation("Checklist control word \"{Word}\" taken from the edge of \"{Heard}\"", controlWord, e.Text);
            _unmatched?.Record(e.Text, 1.0, ContextOf(host), UnmatchedReason.Reject, suppressed: true);
            RouteText(host, controlWord, awaiting, e.Text, 1.0);
            return;
        }

        var grammar = ScopeForChecklistStart(e.Text, BuildRouteVocabulary(awaiting), awaiting is not null);
        var interpretation = _interpreter.Interpret(
            e.Text, grammar, new InterpretContext(awaiting is not null, e.AcousticConfidence, e.NoSpeechProb));

        // The ASR decision trail (issue #66): local data, one Debug line per utterance —
        // without it, a flight's worth of misrouted utterances left no evidence at all.
        _logger.LogDebug(
            "ASR heard \"{Heard}\" (conf {Confidence:F2}, acoustic {Acoustic}, noSpeech {NoSpeech}) -> {Decision} \"{Matched}\" (score {Score:F2})",
            e.Text, e.Confidence, e.AcousticConfidence, e.NoSpeechProb,
            interpretation.Kind, interpretation.Text, interpretation.Score);
        // The diagnostics VOICE page's INTENT / ACTION cells: the same decision, kept.
        _signals?.Decided(interpretation.Kind.ToString(), interpretation.Text);

        // A bare courtesy (owner request 2026-10-25): answered inside the reply window when the
        // switch is on, otherwise absorbed — never a "say again" for "cheers".
        if (!responsePending && awaiting is null
            && interpretation.Kind is InterpretKind.Hallucination or InterpretKind.Reject
            && TryAnswerCourtesy(e))
        {
            return;
        }

        // Courtesy words after the First Officer spoke, and a filler the voice detector
        // doubted (2026-12-19): taken silently. Here, after the value parsers and the
        // interpreter, the words matched no command.
        if (!responsePending && awaiting is null
            && interpretation.Kind is InterpretKind.Hallucination or InterpretKind.Reject
            && TryAbsorbIdleCourtesy(e))
        {
            return;
        }

        // A lookout call or a greeting (EFHK 2026-12-11: "Clear left side." got the place
        // answer, "Welcome aboard." got "Repeat please."): answered with the switch on,
        // otherwise absorbed. Idle only, and never a phrase somebody owns. The gray band is
        // included - "did you mean ...?" is no answer to "clear left side" either.
        if (!responsePending && awaiting is null
            && interpretation.Kind is InterpretKind.Hallucination or InterpretKind.Reject or InterpretKind.Confirm
            && !IsExactKnownPhrase(e.Text)
            && TryAnswerCrewCall(e))
        {
            return;
        }

        switch (interpretation.Kind)
        {
            case InterpretKind.Hallucination:
                // Known ASR silence artifact (issue #120): absorbed, never chirped. The ASR
                // decision trail above already recorded what was heard.
                _logger.LogDebug("Hallucination absorbed silently (\"{Heard}\")", e.Text);
                return;

            case InterpretKind.Reject:
                if (string.IsNullOrWhiteSpace(e.Text))
                {
                    return;
                }

                if (responsePending && awaiting is not null && TryAcknowledgeNote(host, awaiting, e.Text))
                {
                    return;
                }

                if (responsePending && awaiting is not null && TryFuelFigure(host, awaiting, e.Text))
                {
                    return;
                }

                if (responsePending)
                {
                    // An item (or the hold loop) owns the reply — its own flow speaks.
                    _unmatched?.Record(e.Text, interpretation.Score, ContextOf(host), UnmatchedReason.Reject);
                    host.Complete(RoutedResponseKind.NotCaught, "");
                }
                else if (!TryIdleMissFirstTiers(e.Text, interpretation.Score, UnmatchedReason.Reject)
                    && !TryIntentTier(host, e.Text, grammar, awaiting, interpretation.Score))
                {
                    SpeakDidNotCatch(e.Text, interpretation.Score, UnmatchedReason.Reject);
                }

                return;

            case InterpretKind.Confirm:
                // Gray band (score 0.70–0.85, command windows only): "did you mean …?" — the
                // predecessor's affirm-gated recovery instead of silently discarding it.
                // In a sterile moment (issue #177, 2026-10-11: a clarifier over the takeoff
                // roll's FMA read, "did you mean gear up?" in the initial climb) there is no
                // question: an acknowledge-only phrase at the sterile floor or better fires
                // as heard — a wrong guess costs one "Checked." — and anything else is absorbed.
                if (IsSterileForClarifier())
                {
                    if (interpretation.Score >= SterileAcceptScore && IsAcknowledgeOnlyPhrase(interpretation.Text))
                    {
                        _logger.LogInformation(
                            "Gray-band match \"{Candidate}\" ({Score:F2}) accepted without a clarifier in a sterile moment ({Phase})",
                            interpretation.Text, interpretation.Score, _flightPhase?.CurrentPhase);
                        RouteText(host, interpretation.Text, awaiting, e.Text, interpretation.Score);
                        return;
                    }

                    _logger.LogDebug(
                        "Clarifier for \"{Candidate}\" ({Score:F2}) withheld in a sterile moment ({Phase})",
                        interpretation.Text, interpretation.Score, _flightPhase?.CurrentPhase);
                    _unmatched?.Record(e.Text, interpretation.Score, "idle", UnmatchedReason.ClarifierWithheld, suppressed: true);
                    return;
                }

                _ = ConfirmAndRouteAsync(host, interpretation.Text, e.Text, interpretation.Score);
                return;
        }

        RouteText(host, interpretation.Text, awaiting, e.Text, interpretation.Score);
    }

    /// <summary>The intent tier (owner request 2026-11-07): nothing matched and no earlier tier
    /// took it — ask the model which ONE phrase of the live grammar the captain meant. Runs
    /// only on the free-text engine, idle, outside a sterile moment. True when the tier is
    /// running the utterance (the pick, or the did-not-catch line when there is none, follows
    /// asynchronously); false when it does not apply and the caller speaks the miss now.</summary>
    private bool TryIntentTier(IChecklistRoutingHost host, string heard, IReadOnlyList<string> grammar, ChecklistItemDefinition? awaiting, double score)
    {
        if (_intent is not { Enabled: true } intent || !_recognition.FreeFormCapable || awaiting is not null
            || string.IsNullOrWhiteSpace(heard) || IsSterileForClarifier() || Monitoring.ReadbackCore.HasReadBackPrefix(heard))
        {
            return false;
        }

        var tier = intent.Tier;
        var vocabulary = grammar.Where(g => g != NumberGrammar.Sentinel).ToList();
        Task.Run(async () =>
        {
            var phrase = await intent.ResolveAsync(heard, vocabulary, CancellationToken.None).ConfigureAwait(false);
            if (phrase is null)
            {
                SpeakDidNotCatch(heard, score, UnmatchedReason.Reject);
                return;
            }

            _logger.LogInformation("Intent tier picked \"{Phrase}\" for \"{Heard}\" ({Tier})", phrase, heard, tier);
            if (tier == "auto" || IsAcknowledgeOnlyPhrase(phrase))
            {
                // Auto, or a line that only reads and speaks: fire it as if heard exactly.
                RouteText(host, phrase, awaiting, heard, 1.0);
                return;
            }

            // Confirm: the pick is read back before anything that writes or calls GSX fires.
            await ConfirmAndRouteAsync(host, phrase, heard, score).ConfigureAwait(false);
        }).Observe(_logger, "Intent tier");
        return true;
    }

    /// <summary>True when the raw text, normalized, equals a phrase owned outside the value
    /// parsers — a global checklist command, an enabled non-value feature's phrase (the
    /// roster's <see cref="VoiceFeatureRoster.OwnsExactPhrase"/>, issue #137), a drill trigger
    /// or a checklist start. Such text goes straight to <see cref="RouteText"/>; the value
    /// parsers stay the path for free-form instructions ("set heading one two zero").
    /// Exposed for tests.</summary>
    /// <summary>True when the words after a refusal are themselves a command: an exact phrase
    /// somebody owns, or an exact entry of the idle vocabulary. A near miss is not one — the
    /// words are the advisory's own subject by then ("anti ice" is close to the command "anti
    /// ice on", and "no anti ice" must stay the answer it is).</summary>
    private bool IsCommand(string afterRefusal)
    {
        if (afterRefusal.Length == 0)
        {
            return false;
        }

        if (IsExactKnownPhrase(afterRefusal))
        {
            return true;
        }

        var result = _interpreter.Interpret(afterRefusal, BuildRouteVocabulary(null), new InterpretContext(false, null, null));
        return result.Kind == InterpretKind.Resolved && result.Score >= 1.0;
    }

    internal bool IsExactKnownPhrase(string text)
    {
        var normalized = CommandMatcher.Normalize(text);
        if (normalized.Length == 0)
        {
            return false;
        }

        bool Same(string phrase) => string.Equals(CommandMatcher.Normalize(phrase), normalized, StringComparison.Ordinal);

        if (VoiceCommands.All.Any(Same))
        {
            return true;
        }

        if (_roster.OwnsExactPhrase(text))
        {
            return true;
        }

        if (_failures.DrillPhrases.Any(Same))
        {
            return true;
        }

        return Definitions().Any(definition => StartPhrases(definition).Any(Same));
    }

    /// <summary>True (and remembered for the idle miss) when the FO is out of the cockpit and
    /// the feature has not declared itself available regardless (issue #196).</summary>
    private bool SkipWhileFoAway(IVoiceFeature feature)
    {
        if (_foAvailability?.IsAway != true || feature.Declaration.AvailableWhileFoAway)
        {
            return false;
        }

        _skippedWhileAway = true;
        return true;
    }

    /// <summary>An utterance nothing routed while fully idle (issue #66): previously it fell
    /// into the FCU's "which field?" clarifier or vanished silently. Now it gets the normal
    /// did-not-catch line — or, once per session while the LLM is known-unhealthy, the
    /// advisory that explains WHY free-form phrasing is falling flat.</summary>
    private void HandleIdleMiss(string rawText, double score, UnmatchedReason reason)
    {
        if (!TryIdleMissFirstTiers(rawText, score, reason))
        {
            SpeakDidNotCatch(rawText, score, reason);
        }
    }

    /// <summary>The tiers that may still take an idle miss before anyone says "didn't catch
    /// that": the value parsers on a read-back, the FO-away line, the free-form question
    /// handler. True when one of them took it.</summary>
    private bool TryIdleMissFirstTiers(string rawText, double score, UnmatchedReason reason)
    {
        // The captain repeats the FO's last line (rc.20, CF: "Paxson Ditchingoff." 9 s after
        // "De-icing complete — packs on, ditching off." got "Didn't catch that."): taken
        // silently, before the language model gets a text that is no command.
        if (TryPilotEcho(rawText, score, reason))
        {
            return true;
        }

        // "Read back …" is a read-back, whatever the figure parser made of it (issue #148,
        // 2026-10-10: "Read back altimeter 1013." went to the language model, which had
        // nothing to say). The value parsers get one more look at it here, and it never
        // becomes a question — with read-backs switched off it ends on the did-not-catch line.
        var readBackPrefixed = Monitoring.ReadbackCore.HasReadBackPrefix(rawText);
        if (readBackPrefixed)
        {
            foreach (var feature in _roster.EnabledValueParsers())
            {
                if (SkipWhileFoAway(feature))
                {
                    continue;
                }

                if (feature.TryHandle(rawText))
                {
                    return true;
                }
            }
        }

        // The FO is on the walkaround (issue #196): a feature that would have taken this was
        // skipped above — the one away line answers instead of "didn't catch that".
        if (_skippedWhileAway)
        {
            _skippedWhileAway = false;
            _arbiter.EnqueueAsync(new SpeechRequest(Core.State.FoAvailabilityStore.AwayLine, SpeechPriority.Normal, Tag: "walkaround.busy")).Observe(_logger, "FO away line");
            _unmatched?.Record(rawText, score, "fo-away", reason);
            return true;
        }

        // A free-form question (issue #149) is the last thing tried before the did-not-catch
        // line — only on the free-text engine, only when the handler takes it. It gets the
        // RAW transcription: the snapper may have bent a question towards a phrase nobody
        // then claimed. Known phrases never reach here, so they always win. A question the
        // model answered is NOT an unmatched utterance (issue #112).
        if (!readBackPrefixed && _questions is { Enabled: true } questions && _recognition.FreeFormCapable && questions.TryAsk(rawText))
        {
            return true;
        }

        return false;
    }

    /// <summary>True when the utterance repeats a line the FO finished moments ago
    /// (<see cref="PilotEchoRule"/>): nothing is said, the session gets <c>voice.pilot-echo</c>
    /// and the unmatched trail keeps the text as suppressed.</summary>
    private bool TryPilotEcho(string rawText, double score, UnmatchedReason reason)
    {
        if (_speechStatus is null
            || PilotEchoRule.Match(rawText, _speechStatus.Snapshot().RecentUtterances, _time.GetUtcNow()) is not { } echo)
        {
            return false;
        }

        _logger.LogInformation(
            "Heard \"{Heard}\" — the captain repeats the FO's line \"{Line}\" ({Similarity:P0}, {AgeSec:F0} s after it): taken silently",
            rawText, echo.Line, echo.Similarity, echo.Age.TotalSeconds);
        _eventLog?.Record("voice.pilot-echo", new
        {
            heard = rawText,
            line = echo.Line,
            similarity = Math.Round(echo.Similarity, 2),
            ageMs = (int)echo.Age.TotalMilliseconds,
        });
        _unmatched?.Record(rawText, score, "pilot-echo", reason, suppressed: true);
        return true;
    }

    /// <summary>The idle miss nobody took: absorbed silently in a sterile phase or on short
    /// final, otherwise the did-not-catch line (or, once per session while the LLM is known
    /// unhealthy, the advisory that explains WHY free-form phrasing is falling flat).</summary>
    private void SpeakDidNotCatch(string rawText, double score, UnmatchedReason reason)
    {
        // Sterile-phase suppression (issue #67, 2026-08-22 flight): during the takeoff roll
        // and rotation the pilot makes SOP callouts ("takeoff", the FMA readback) faster than
        // features can grow to answer them — a chirped "Didn't catch that" DURING ROTATION is
        // the worst possible chatter. Unmatched speech in these phases is absorbed silently;
        // the ASR decision trail still records every word for the post-flight review.
        if (_flightPhase?.CurrentPhase is Core.Flight.FlightPhase.TakeoffRoll
            or Core.Flight.FlightPhase.InitialClimb
            or Core.Flight.FlightPhase.LandingRollout)
        {
            _logger.LogDebug("Idle miss absorbed silently (sterile phase {Phase})", _flightPhase.CurrentPhase);
            _unmatched?.Record(rawText, score, "idle", reason, suppressed: true);
            return;
        }

        // Short final is sterile too (issue #107, 2026-08-23: "Repeat please." landed
        // between the 1,000 and 500 ft calls) — below 1,000 ft on approach the pilot's
        // words are callouts and ATC, not commands.
        if (_flightPhase?.Snapshot() is { Phase: Core.Flight.FlightPhase.Approach } view
            && view.Data is { RadioAltitudeFt: < 1000 })
        {
            _logger.LogDebug("Idle miss absorbed silently (short final)");
            _unmatched?.Record(rawText, score, "idle", reason, suppressed: true);
            return;
        }

        // The candidate list (issue #112): everything that reaches the did-not-catch line.
        _unmatched?.Record(rawText, score, "idle", reason);

        var response = IdleMissPolicy.Decide(
            _llmHealth.Snapshot().State, _llmOfflineAdvisoryGiven,
            _persona.Acknowledge(Persona.AckKind.DidNotCatch, _phrases.NextDidNotCatch()));
        if (response.IsLlmOfflineAdvisory)
        {
            _llmOfflineAdvisoryGiven = true;
        }

        _ = _arbiter.EnqueueAsync(new SpeechRequest(
            response.Text, SpeechPriority.Normal, Tag: response.Tag));
    }

    /// <summary>Post-interpretation routing (Prosim2FO's Route): an awaiting item's ACCEPTED
    /// answer outranks the identically-named global command; a non-answer falls through to
    /// the global commands and then the voice features, so "my aircraft" or "tune the ils"
    /// still works while a checklist line is pending.</summary>
    private void RouteText(IChecklistRoutingHost host, string text, ChecklistItemDefinition? awaiting, string? rawText = null, double score = 1.0)
    {
        _lastFoActivityUtc = _time.GetUtcNow();

        // Before the accepted-answer check: a bare figure is already an answer to a "checked"
        // line (issue #205, the value read-back) and is taken without a look at the aircraft.
        // With the fuel-figure option on, the figure at "Fuel Quantity" is compared first.
        if (awaiting is not null && TryFuelFigure(host, awaiting, rawText ?? text))
        {
            return;
        }

        if (awaiting is not null && host.IsAcceptedAnswer(awaiting, text))
        {
            host.Complete(RoutedResponseKind.Phrase, text);
            return;
        }

        if (awaiting is not null && TryAcknowledgeNote(host, awaiting, rawText ?? text))
        {
            return;
        }

        switch (CommandMatcher.Normalize(text))
        {
            case "skip" or "skip item":
                if (!host.TryCancelMonitorSkip())
                {
                    host.Complete(RoutedResponseKind.Skip, "");
                }

                return;

            case "say again" or "repeat":
                host.Complete(RoutedResponseKind.SayAgain, "");
                return;

            case "hold the checklist" or "standby":
                host.Complete(RoutedResponseKind.Hold, "");
                return;

            case "resume checklist" or "continue"
                or "continue checklist" or "continue the checklist" or "resume the checklist":
                // The hold loop owns the pending response while holding; outside a hold this
                // completes into an item answer that fails acceptance (didn't-catch). Fully
                // idle, a bare "continue" is not a checklist word at all — it is the pilot's
                // minimums decision call (issue #127, 2026-09-06 short final: "Continue." was
                // absorbed) — so it falls through to the features instead of no-opping.
                if (!host.IsIdle)
                {
                    host.Complete(RoutedResponseKind.Phrase, text);
                    return;
                }

                break;

            case "cancel checklist":
                host.CancelChecklist();
                return;

            case "restart checklist":
                host.RestartActive();
                return;
        }

        // Voice features stay reachable while an item is pending (reference semantics) — a
        // handover or radio call must not become a failed checklist answer. Disabled
        // features are never offered the utterance (the router owns the gate). The roster
        // ranks the candidates: exact-phrase owners first (issue #137), then declared
        // precedence — see VoiceFeatureRoster.Candidates. While a line waits, a feature that
        // would only ask about the words ("which field?") declines them (issue #205).
        foreach (var feature in _roster.Candidates(text))
        {
            if (SkipWhileFoAway(feature))
            {
                continue;
            }

            if (awaiting is not null ? feature.TryHandleWhileLinePending(text) : feature.TryHandle(text))
            {
                return;
            }
        }

        if (awaiting is not null)
        {
            // Not a command, not a feature — treat as the item answer (acceptance already
            // failed above, so this lands in the "didn't catch that" flow).
            _unmatched?.Record(rawText ?? text, score, $"checklist: {awaiting.Say}", UnmatchedReason.NotAnAnswer);
            host.Complete(RoutedResponseKind.Phrase, text);
            return;
        }

        // A memory-drill rehearsal phrase?
        if (_failures.TryRunDrillByPhrase(text))
        {
            return;
        }

        // A checklist start phrase? (Pinned to the default set — see StartChecklist.)
        // The name is read for the phase ("taxi checklist" after landing is Taxi In), and the
        // name of the checklist that is on hold goes on with it at the held line (2026-12-10).
        if (ResolveStart(text, rawText) is { } definition)
        {
            if (host.HeldItem is not null
                && definition.Checklist.Equals(host.ActiveChecklist, StringComparison.OrdinalIgnoreCase))
            {
                host.Complete(RoutedResponseKind.ResumeNamed, "");
                return;
            }

            host.StartChecklist(definition.Checklist);
            return;
        }

        // Interpreted, yet no command/feature/drill/start claimed it (issue #66): answer
        // like any other idle miss instead of dropping it silently.
        HandleIdleMiss(rawText ?? text, score, UnmatchedReason.NoHandler);
    }

    /// <summary>The default set's definitions (the voice FO is pinned to it — see StartChecklist).</summary>
    internal IReadOnlyList<ChecklistDefinition> Definitions()
        => DefinitionSource?.Invoke() ?? _checklists.Definitions(ChecklistService.DefaultSetName);

    private ChecklistDefinition? ResolveStart(string phrase, string? heard)
        => ChecklistStartResolver.Resolve(Definitions(), phrase, heard, _flightPhase?.CurrentPhase);

    /// <summary>The words a held checklist takes before the ordinary route: any "continue /
    /// resume … checklist" form is the resume word (never a clarifier about another
    /// checklist), the held checklist's own name goes on at the held line, and a short answer
    /// to the held line ends the hold and answers it.</summary>
    private bool TryRouteHeld(IChecklistRoutingHost host, ChecklistItemDefinition held, string heard, string normalized)
    {
        if (ChecklistStartResolver.WantsResume(normalized))
        {
            RouteText(host, VoiceCommands.Resume, null, heard, 1.0);
            return true;
        }

        if (host.ActiveChecklist is { } active
            && ResolveStart(normalized, null) is { } named
            && named.Checklist.Equals(active, StringComparison.OrdinalIgnoreCase))
        {
            _lastFoActivityUtc = _time.GetUtcNow();
            host.Complete(RoutedResponseKind.ResumeNamed, "");
            return true;
        }

        if (ChecklistStartResolver.IsHeldItemAnswer(held, normalized))
        {
            _lastFoActivityUtc = _time.GetUtcNow();
            host.Complete(RoutedResponseKind.HeldAnswer, heard);
            return true;
        }

        return false;
    }

    /// <summary>"Cancel {running} and run {named}?" — yes cancels and starts, anything else
    /// (no, silence, mic busy) goes back to the waiting line, which is said again.</summary>
    private async Task AskSwitchAsync(IChecklistRoutingHost host, string running, string named, string heard)
    {
        try
        {
            IDisposable scope;
            try
            {
                scope = _micOwnership.Borrow("confirmChecklistSwitch");
            }
            catch (InvalidOperationException)
            {
                host.Complete(RoutedResponseKind.NotCaught, "");
                return;
            }

            _eventLog?.Record("checklist.switch-asked", new { from = running, to = named, heard });
            string? answer;
            using (scope)
            {
                await _arbiter.EnqueueAsync(new SpeechRequest(
                    $"Cancel {running} and run {named}?", SpeechPriority.Normal, Tag: "clarifier"))
                    .ConfigureAwait(false);
                answer = await _micOwnership.ListenAsync(
                    [.. ConfirmVocabulary.All], TimeSpan.FromSeconds(8), CancellationToken.None)
                    .ConfigureAwait(false);
            }

            var words = CommandMatcher.Normalize(answer ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var yes = words.Any(w => ConfirmVocabulary.Affirm.Contains(w, StringComparer.Ordinal))
                && !words.Any(w => ConfirmVocabulary.Negative.Contains(w, StringComparer.Ordinal));
            _logger.LogInformation(
                "Checklist switch {Running} -> {Named} asked for \"{Heard}\": {Answer}",
                running, named, heard, yes ? "yes" : answer is null ? "no answer" : "no");
            _eventLog?.Record("checklist.switch-answered", new
            {
                from = running,
                to = named,
                answer = yes ? "yes" : answer is null ? "no answer" : "no",
            });
            if (yes)
            {
                host.StartChecklist(named);
            }
            else
            {
                host.Complete(RoutedResponseKind.SayAgain, "");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Checklist switch question failed ({Running} -> {Named})", running, named);
        }
    }

    /// <summary>The gray-band recovery (Prosim2FO's ConfirmAndRouteAsync): borrow the mic,
    /// ask "did you mean {candidate}?", listen 8 s on the confirm vocabulary, and route the
    /// candidate only on an affirmative. Anything else (negative, timeout, mic busy) drops it
    /// — the borrow's disposal replays the previous window either way. A dropped candidate
    /// is listed as heard-but-not-understood (issue #112) with what was actually said.</summary>
    private async Task ConfirmAndRouteAsync(IChecklistRoutingHost host, string candidate, string heard, double score)
    {
        try
        {
            IDisposable scope;
            try
            {
                scope = _micOwnership.Borrow("confirmCommand");
            }
            catch (InvalidOperationException)
            {
                _unmatched?.Record(heard, score, "confirm-declined", UnmatchedReason.ConfirmDeclined);
                return; // another dialogue owns the mic — let the pilot just repeat
            }

            string? answer;
            using (scope)
            {
                // The candidate is what the pilot is about to say back (issue #172): the
                // self-echo guard must not take "flight directors off" for the FO's own
                // "did you mean flight directors off?" heard through the speakers.
                _expectedReplies?.SetClarifier(candidate);
                try
                {
                    await _arbiter.EnqueueAsync(new SpeechRequest(
                        $"Say again — did you mean {candidate}?", SpeechPriority.Normal, Tag: "clarifier"))
                        .ConfigureAwait(false);
                    answer = await _micOwnership.ListenAsync(
                        [.. ConfirmVocabulary.All, candidate], TimeSpan.FromSeconds(8), CancellationToken.None)
                        .ConfigureAwait(false);
                }
                finally
                {
                    _expectedReplies?.SetClarifier(null);
                }
            }

            // "Yes" — or the candidate said again, clearly this time (2026-10-10: the pilot
            // answered "Flight directors off." and lost the command to a "no").
            if (answer is not null
                && (ConfirmVocabulary.Affirm.Any(a => answer.Contains(a, StringComparison.OrdinalIgnoreCase))
                    || string.Equals(CommandMatcher.Normalize(answer), CommandMatcher.Normalize(candidate), StringComparison.Ordinal)))
            {
                RouteText(host, candidate, host.AwaitingItem, heard, score);
            }
            else
            {
                _unmatched?.Record(heard, score, "confirm-declined", UnmatchedReason.ConfirmDeclined);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Confirm dialogue failed for {Candidate}", candidate);
        }
    }

    /// <summary>The gray-band floor at which an acknowledge-only phrase fires without the
    /// clarifier in a sterile moment (issue #177) — the snapper's own floor, where "did you
    /// mean" would otherwise begin.</summary>
    internal const double SterileAcceptScore = 0.70;

    /// <summary>No "did you mean …?" here: the takeoff roll, initial climb and landing rollout
    /// whatever the height, and airborne below <c>speech.clarifierMinAglFt</c> on the radio
    /// altimeter (issue #177). Without a phase source (bare router) never sterile.</summary>
    /// <summary>The FO's own words count as activity for the courtesy window — a "thank you"
    /// right after a briefing is about the briefing. Its own "you're welcome" does not extend it.</summary>
    private void OnArbiterEvent(SpeechArbiterEvent e)
    {
        if (e.Kind is SpeechEventKind.Spoken or SpeechEventKind.Segment
            && !string.Equals(e.Tag, CourtesyTag, StringComparison.Ordinal))
        {
            _lastFoActivityUtc = _time.GetUtcNow();
        }
    }

    private const string CourtesyTag = "courtesy";

    private const string CrewCallTag = "crew-call";

    /// <summary>True when the words were a lookout call or a greeting and have been dealt with
    /// (answered or absorbed). The gate is <see cref="CrewCallCore"/>; this only speaks and
    /// logs. A greeting that small talk would take is left to it (the pilot chose a chatty FO).</summary>
    private bool TryAnswerCrewCall(RecognizedEventArgs e)
    {
        var normalized = CommandMatcher.Normalize(e.Text);
        var speech = _options?.CurrentValue;
        var view = _flightPhase?.Snapshot();
        var onGround = view is { } v
            && (v.Data is { IsValid: true } data
                ? data.OnGround
                : v.Phase != Core.Flight.FlightPhase.Unknown && !v.Phase.IsAirborne());
        var verdict = CrewCallCore.Decide(
            normalized,
            speech?.AnswerCrewCalls ?? false,
            onGround,
            IsSterileForClarifier(),
            _foAvailability?.IsAway == true,
            e.AcousticConfidence,
            _crewCallReplies,
            _persona.FoOnDutyName);
        if (verdict.Decision == CrewCallDecision.NotACrewCall)
        {
            return false;
        }

        if (verdict.Kind == CrewCallKind.Greeting
            && speech is { FoQuestions: { Enabled: true, SmallTalk: true } ask }
            && _questions is { Enabled: true } && _recognition.FreeFormCapable
            && normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= Math.Max(1, ask.MinimumWords))
        {
            return false;
        }

        var kind = verdict.Kind switch
        {
            CrewCallKind.Lookout => "lookout",
            CrewCallKind.LookoutQuery => "lookout-query",
            _ => "greeting",
        };
        _eventLog?.Record("voice.crew-call", new
        {
            heard = e.Text,
            kind,
            decision = verdict.Decision == CrewCallDecision.Reply ? "reply" : "absorb",
            reason = verdict.Reason,
            reply = verdict.Reply ?? "",
        });
        if (verdict.Decision == CrewCallDecision.Reply && verdict.Reply is { } text)
        {
            _crewCallReplies++;
            _logger.LogInformation("Crew call \"{Heard}\" answered: {Reply}", e.Text, text);
            _ = _arbiter.EnqueueAsync(new SpeechRequest(
                text, SpeechPriority.Normal, Ttl: TimeSpan.FromSeconds(6), Tag: CrewCallTag));
        }
        else
        {
            _logger.LogDebug("Crew call \"{Heard}\" absorbed ({Reason})", e.Text, verdict.Reason);
        }

        return true;
    }

    /// <summary>True when the words were a bare courtesy and have been dealt with (answered or
    /// absorbed). The gate is <see cref="CourtesyReplyCore"/>; this only speaks and logs.</summary>
    private bool TryAnswerCourtesy(RecognizedEventArgs e)
    {
        var (decision, reason) = CourtesyReplyCore.Decide(
            CommandMatcher.Normalize(e.Text),
            _options?.CurrentValue.AnswerCourtesies ?? false,
            e.AcousticConfidence,
            _time.GetUtcNow(),
            _lastFoActivityUtc,
            IsSterileForClarifier());
        switch (decision)
        {
            case CourtesyDecision.NotCourtesy:
                return false;

            case CourtesyDecision.Reply:
                var text = CourtesyReplyCore.ReplyText(_courtesyReplies++);
                _logger.LogInformation("Courtesy \"{Heard}\" answered: {Reply}", e.Text, text);
                _ = _arbiter.EnqueueAsync(new SpeechRequest(
                    text, SpeechPriority.Normal, Ttl: TimeSpan.FromSeconds(10), Tag: CourtesyTag));
                return true;

            default:
                _logger.LogDebug("Courtesy \"{Heard}\" absorbed ({Reason})", e.Text, reason);
                return true;
        }
    }

    /// <summary>True when the words were courtesy words inside
    /// <see cref="IdleCourtesyCore.Window"/> after the First Officer spoke, or a doubtful
    /// one-word filler: taken silently, with one <c>voice.idle-absorbed</c> event.</summary>
    private bool TryAbsorbIdleCourtesy(RecognizedEventArgs e)
    {
        var now = _time.GetUtcNow();
        var kind = IdleCourtesyCore.Decide(CommandMatcher.Normalize(e.Text), e.PeakSpeechProb, now, _lastFoActivityUtc);
        if (kind == IdleCourtesyKind.None)
        {
            return false;
        }

        var name = kind == IdleCourtesyKind.Filler ? "filler" : "courtesy";
        _logger.LogInformation("\"{Heard}\" taken silently ({Kind})", e.Text, name);
        _signals?.Decided("IdleCourtesy", e.Text);
        _eventLog?.Record("voice.idle-absorbed", new
        {
            text = e.Text,
            kind = name,
            peakSpeechProb = e.PeakSpeechProb,
            msSinceFoSpoke = _lastFoActivityUtc is { } last ? (long?)(long)(now - last).TotalMilliseconds : null,
        });
        return true;
    }

    private bool IsSterileForClarifier()
    {
        if (_flightPhase is null)
        {
            return false;
        }

        var view = _flightPhase.Snapshot();
        if (view.Phase is Core.Flight.FlightPhase.TakeoffRoll
            or Core.Flight.FlightPhase.InitialClimb
            or Core.Flight.FlightPhase.LandingRollout)
        {
            return true;
        }

        var floor = _options?.CurrentValue.ClarifierMinAglFt ?? 1000;
        return floor > 0
            && view.Phase.IsAirborne()
            && view.Data is { IsValid: true, OnGround: false } data
            && data.RadioAltitudeFt < floor;
    }

    /// <summary>True when the (snapped) phrase belongs to an enabled acknowledge-only feature.</summary>
    private bool IsAcknowledgeOnlyPhrase(string phrase) => _roster.OwnsAcknowledgeOnlyPhrase(phrase);

    /// <summary>
    /// Checklist-start bias (issue #38): "approach checklist" phonetically snapped to
    /// "activate approach phase"/"arm localizer" and the Approach checklist never ran. When the
    /// pilot literally said "checklist" outside an item window, snapping is restricted to the
    /// checklist-scoped phrases (start phrases and the global checklist commands) so a start
    /// request can never resolve to an unrelated command. The full grammar stands when nothing
    /// checklist-scoped exists or an item is awaiting its answer.
    /// </summary>
    internal static List<string> ScopeForChecklistStart(string utterance, List<string> grammar, bool itemAwaiting)
    {
        if (itemAwaiting || !utterance.Contains("checklist", StringComparison.OrdinalIgnoreCase))
        {
            return grammar;
        }

        var scoped = grammar
            .Where(p => p.Contains("checklist", StringComparison.OrdinalIgnoreCase))
            .ToList();
        return scoped.Count > 0 ? scoped : grammar;
    }

    /// <summary>A checklist's start phrases — the authored (or default "{name} checklist")
    /// forms plus their "request …" variants (issue #127, 2026-09-06: "Request taxi
    /// checklist" was rejected and the pilot had to re-phrase twice). Exposed for tests.</summary>
    internal static IEnumerable<string> StartPhrases(ChecklistDefinition definition)
    {
        var authored = definition.StartPhrases is { Count: > 0 }
            ? definition.StartPhrases
            : [$"{definition.Checklist} checklist"];
        foreach (var phrase in authored)
        {
            yield return phrase;
            yield return $"request {phrase}";
        }
    }

    private List<string> BuildRouteVocabulary(ChecklistItemDefinition? awaiting)
    {
        var vocabulary = new List<string>(VoiceCommands.All);
        if (awaiting is not null)
        {
            vocabulary.AddRange(Checklists.ChecklistAnswerPhrases.For(awaiting));
            // Feature phrases stay in the item window (reference semantics): a handover or
            // radio call while a line is pending must snap and dispatch, not fail the item.
            // Disabled features leave the closed grammar entirely.
            foreach (var feature in _roster.Enabled())
            {
                vocabulary.AddRange(feature.Phrases);
            }
        }
        else
        {
            foreach (var definition in Definitions())
            {
                vocabulary.AddRange(StartPhrases(definition));
            }

            vocabulary.AddRange(_failures.DrillPhrases);
            foreach (var feature in _roster.Enabled())
            {
                vocabulary.AddRange(feature.Phrases);
            }
        }

        return vocabulary;
    }
}
