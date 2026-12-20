using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.TechLog;
using ProsimCompanion.Speech.Abnormals;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.Checklists;

/// <summary>
/// The voice checklist runner (Prosim2FO semantics): one cancellable async loop per checklist,
/// strictly sequential. Per item: speak the challenge, open a listening window (global
/// commands ∪ accepted phrases, digit grammar when a number is expected), wait indefinitely
/// (silence just keeps listening — only the sub-dialogues time out), match against
/// AcceptedPhrases (exact / whole-word / extracted number; the words of ExpectedResponse are an answer too, ChecklistAnswerPhrases),
/// then per behavior: acknowledge, verify-against-dataref with "are you sure" retries and the
/// never-give-up escape line, action (FO control sweep), monitorControls (captain sweep watch
/// then FO sweep). Runs beside the visual /checklists runner, which keeps its own gated
/// semantics — this engine is its own state machine, surfaced on the /speech page.
/// Utterance routing lives in the <see cref="UtteranceRouter"/> (campaign #82); this engine
/// exposes its run-loop state through <see cref="IChecklistRoutingHost"/>.
/// </summary>
public sealed class SpokenChecklistEngine : Core.Hosting.IStartupModule, IDisposable, IChecklistRoutingHost
{
    private const int DefaultMaxRetries = 3;

    private enum ResponseKind
    {
        Phrase,
        Skip,
        SayAgain,
        NotCaught,
        Hold,
        ResumeNamed,
        HeldAnswer,
    }

    /// <summary>How a hold ended: whether the FO has already named the line again, and the
    /// answer when the pilot answered the held line directly.</summary>
    private readonly record struct HoldResult(bool LineNamed, string? Answer);

    /// <summary>How long a new run waits for the run it replaces to finish, so that the old
    /// run's "cancelled" is recorded and spoken before the new "start" (2026-12-10).</summary>
    private static readonly TimeSpan ReplacedRunGrace = TimeSpan.FromSeconds(5);

    private sealed record EngineResponse(ResponseKind Kind, string Text);

    private readonly IOptionsMonitor<SpeechOptions> _options;
    private readonly ISpeechArbiter _arbiter;
    private readonly IRecognitionWindow _recognition;
    private readonly IMicOwnership _micOwnership;

    // Every window of the run goes through the standing-window gate (2026-12-12): opened
    // directly, the window of the next item was lost when a captain's question that had
    // borrowed the mic between two items gave it back.
    private readonly IStandingWindow _standing;

    // The window the run wants right now (an item's answers, the hold's resume words, the
    // control check's commands); null between items. Guarded by _gate.
    private IReadOnlyList<string>? _wantedWindow;
    private int _activeRuns;

    // The line whose challenge carried a tech-log note in this run (2026-12-12: "Noted." after
    // the note was refused). Guarded by _gate.
    private ChecklistItemDefinition? _notedItem;
    private readonly UtteranceRouter _router;
    private readonly ChecklistService _checklists;
    private readonly IProsimDataRefs _dataRefs;
    private readonly ControlMonitor _monitor;
    private readonly ControlSweepService _sweep;
    private readonly SpeechStatusStore _store;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<SpokenChecklistEngine> _logger;
    private readonly Persona.PhraseBank _phrases;
    private readonly Persona.PersonaService _persona;
    private readonly Commands.SpokenTokenSource _tokens;
    private readonly Briefings.MinimaCaptureDialogue _minimaCapture = null!;
    private readonly object _gate = new();
    private readonly Dictionary<string, IDataRefSubscription> _verifyReads = new(StringComparer.Ordinal);

    // Tech-log hook (2026-10-09): optional so hand-built engines (tests) need no tech log.
    private readonly ITechLogService? _techLog;
    private readonly IOptionsMonitor<TechLogOptions>? _techLogOptions;
    // Defect ids already noted in the current run (guarded by _gate; reset at run start).
    private readonly HashSet<string> _notedDefects = new(StringComparer.Ordinal);
    private string _runChecklistName = "";

    private CancellationTokenSource? _run;
    private Task? _runTask;
    private TaskCompletionSource<EngineResponse>? _response;
    private ChecklistItemDefinition? _awaitingItem;
    private ChecklistItemDefinition? _heldItem;

    /// <summary>Silence on an open line before the FO reminds once (2026-10-25). Internal for tests.</summary>
    internal static TimeSpan ReminderAfter { get; set; } = TimeSpan.FromSeconds(60);
    private CancellationTokenSource? _monitorSkip;
    private bool _started;
    private IDataRefSubscription<int>? _flapLever;
    private IDataRefSubscription<int>? _perfFlaps;

    /// <summary>The arrival runway elevation for the "Minimum" line's height check; null
    /// (tests) = no DA/MDA check, as before 2026-12-10.</summary>
    private readonly Core.State.IArrivalRunwayElevation? _runwayElevation;

    /// <summary>The destination QNH for the Approach "Baro Reference" line on standard
    /// (2026-12-14); null (tests) = the line names no figure.</summary>
    private readonly IDestinationQnh? _destinationQnh;

    /// <summary>The FO's altimeter as the "Baro Reference" confirm found it - the
    /// <c>altimeter</c> field of that line's event. Null on every other line.</summary>
    private object? _baroAltimeter;

    /// <summary>The flow monitor's word on an answered line; null (tests) = none.</summary>
    private readonly Monitoring.IChecklistLineCaution? _lineCaution;

    /// <summary>The ECAM F/CTL page for the flight control check; null (tests) = none.</summary>
    private readonly FctlPageSelector? _fctlPage;

    public SpokenChecklistEngine(
        IOptionsMonitor<SpeechOptions> options,
        ISpeechArbiter arbiter,
        IRecognitionWindow recognition,
        IMicOwnership micOwnership,
        UtteranceRouter router,
        ChecklistService checklists,
        IProsimDataRefs dataRefs,
        ControlMonitor monitor,
        ControlSweepService sweep,
        SpeechStatusStore store,
        JsonlEventLog eventLog,
        ILogger<SpokenChecklistEngine> logger,
        Briefings.MinimaCaptureDialogue minimaCapture,
        Persona.PhraseBank phrases,
        Persona.PersonaService persona,
        Commands.SpokenTokenSource tokens,
        ITechLogService? techLog = null,
        IOptionsMonitor<TechLogOptions>? techLogOptions = null,
        Core.State.IArrivalRunwayElevation? runwayElevation = null,
        Monitoring.IChecklistLineCaution? lineCaution = null,
        ChecklistActivity? activity = null,
        IDestinationQnh? destinationQnh = null,
        FctlPageSelector? fctlPage = null)
    {
        _destinationQnh = destinationQnh;
        _fctlPage = fctlPage;
        activity?.Attach(() => Volatile.Read(ref _activeRuns) > 0 && ((IChecklistRoutingHost)this).HeldItem is null);
        _lineCaution = lineCaution;
        _runwayElevation = runwayElevation;
        _techLog = techLog;
        _techLogOptions = techLogOptions;
        ArgumentNullException.ThrowIfNull(minimaCapture);
        ArgumentNullException.ThrowIfNull(phrases);
        ArgumentNullException.ThrowIfNull(persona);
        ArgumentNullException.ThrowIfNull(tokens);
        _minimaCapture = minimaCapture;
        _phrases = phrases;
        _persona = persona;
        _tokens = tokens;
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(recognition);
        ArgumentNullException.ThrowIfNull(micOwnership);
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(checklists);
        ArgumentNullException.ThrowIfNull(dataRefs);
        ArgumentNullException.ThrowIfNull(monitor);
        ArgumentNullException.ThrowIfNull(sweep);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options;
        _arbiter = arbiter;
        _recognition = recognition;
        _micOwnership = micOwnership;
        _standing = StandingWindow.For(micOwnership, recognition);
        _router = router;
        _checklists = checklists;
        _dataRefs = dataRefs;
        _monitor = monitor;
        _sweep = sweep;
        _store = store;
        _eventLog = eventLog;
        _logger = logger;
    }

    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        // The router owns recognition subscription + the idle window (campaign #82); starting
        // it from here preserves the exact bootstrap ordering (#61).
        _router.Attach(this);
        _router.Start();
    }

    public void Dispose()
    {
        _router.Dispose();
        Cancel();
        foreach (var read in _verifyReads.Values)
        {
            read.Dispose();
        }

        _flapLever?.Dispose();
        _perfFlaps?.Dispose();
    }

    ChecklistItemDefinition? IChecklistRoutingHost.AwaitingItem
    {
        get
        {
            lock (_gate)
            {
                return _awaitingItem;
            }
        }
    }

    bool IChecklistRoutingHost.ResponsePending
    {
        get
        {
            lock (_gate)
            {
                return _response is not null;
            }
        }
    }

    bool IChecklistRoutingHost.IsIdle
    {
        get
        {
            lock (_gate)
            {
                return _run is null && _awaitingItem is null && _response is null;
            }
        }
    }

    ChecklistItemDefinition? IChecklistRoutingHost.HeldItem
    {
        get
        {
            lock (_gate)
            {
                return _heldItem;
            }
        }
    }

    string? IChecklistRoutingHost.ActiveChecklist
    {
        get
        {
            lock (_gate)
            {
                return _run is null || _runChecklistName.Length == 0 ? null : _runChecklistName;
            }
        }
    }

    bool IChecklistRoutingHost.RunActive => Volatile.Read(ref _activeRuns) > 0;

    FuelFigureVerdict? IChecklistRoutingHost.CheckFuelFigure(ChecklistItemDefinition item, string heard)
        => _options.CurrentValue.ChecklistFuelFigure && FuelQuantityAnswer.IsFuelQuantityLine(item)
            ? FuelQuantityAnswer.Check(heard, _tokens.FuelOnBoardKg())
            : null;

    string IChecklistRoutingHost.SpokenFuelOnBoard => _tokens.Snapshot().FuelQuantity;

    bool IChecklistRoutingHost.NoteSpokenOnAwaitingItem
    {
        get
        {
            lock (_gate)
            {
                return _awaitingItem is not null && ReferenceEquals(_awaitingItem, _notedItem);
            }
        }
    }

    string? IChecklistRoutingHost.WindowWantedFor
    {
        get
        {
            lock (_gate)
            {
                return _wantedWindow is null ? null : (_awaitingItem ?? _heldItem)?.Say ?? "control check";
            }
        }
    }

    bool IChecklistRoutingHost.ReassertWindow()
    {
        IReadOnlyList<string>? wanted;
        lock (_gate)
        {
            wanted = _wantedWindow;
        }

        if (wanted is null)
        {
            return false;
        }

        _standing.OpenStandingWindow(wanted);
        return true;
    }

    private void OpenWindow(IReadOnlyList<string> grammar)
    {
        lock (_gate)
        {
            _wantedWindow = grammar;
        }

        _standing.OpenStandingWindow(grammar);
    }

    private void CloseWindow()
    {
        lock (_gate)
        {
            _wantedWindow = null;
        }

        _standing.CloseStandingWindow();
    }

    bool IChecklistRoutingHost.TryCancelMonitorSkip()
    {
        CancellationTokenSource? skip;
        lock (_gate)
        {
            skip = _monitorSkip;
        }

        if (skip is null)
        {
            return false;
        }

        skip.Cancel();
        return true;
    }

    bool IChecklistRoutingHost.IsAcceptedAnswer(ChecklistItemDefinition item, string text)
        => IsAccepted(item, text);

    void IChecklistRoutingHost.Complete(RoutedResponseKind kind, string text)
        => CompleteResponse(new EngineResponse(kind switch
        {
            RoutedResponseKind.Skip => ResponseKind.Skip,
            RoutedResponseKind.SayAgain => ResponseKind.SayAgain,
            RoutedResponseKind.NotCaught => ResponseKind.NotCaught,
            RoutedResponseKind.Hold => ResponseKind.Hold,
            RoutedResponseKind.ResumeNamed => ResponseKind.ResumeNamed,
            RoutedResponseKind.HeldAnswer => ResponseKind.HeldAnswer,
            _ => ResponseKind.Phrase,
        }, text));

    void IChecklistRoutingHost.CancelChecklist() => Cancel();

    void IChecklistRoutingHost.RestartActive() => RestartActive();

    void IChecklistRoutingHost.StartChecklist(string name) => StartChecklist(name);

    /// <summary>Starts a checklist by name (voice start-phrase or web button). Pinned to the
    /// default set: the web page's set selection must never change what the spoken run reads.</summary>
    public void StartChecklist(string name)
    {
        var definition = _router.Definitions().FirstOrDefault(d =>
            d.Checklist.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (definition is null)
        {
            _ = Speak($"I don't have a {name} checklist.");
            return;
        }

        Cancel();
        var run = new CancellationTokenSource();
        lock (_gate)
        {
            _run = run;
            // The run this one replaces (a held checklist, a restart) finishes first: its
            // "cancelled" was recorded and spoken after the new "start" (EGLL 2026-12-10,
            // 00:53:02Z — Lineup start and Lineup cancelled in the same second).
            var replaced = _runTask;
            _runTask = Task.Run(() => RunAfterAsync(replaced, definition, run.Token));
        }
    }

    private async Task RunAfterAsync(Task? replaced, ChecklistDefinition definition, CancellationToken ct)
    {
        if (replaced is { IsCompleted: false })
        {
            await Task.WhenAny(replaced, Task.Delay(ReplacedRunGrace)).ConfigureAwait(false);
        }

        if (ct.IsCancellationRequested)
        {
            return; // replaced in its turn before it began: nothing started, nothing to cancel
        }

        await RunChecklistAsync(definition, ct).ConfigureAwait(false);
    }

    /// <summary>Stops the active run; neutral-on-cancel returns the FO controls to center.</summary>
    public void Cancel()
    {
        CancellationTokenSource? run;
        lock (_gate)
        {
            run = _run;
            _run = null;
        }

        if (run is not null)
        {
            run.Cancel();
            _ = _sweep.ForceNeutralAsync();
        }
    }

    private async Task RunChecklistAsync(ChecklistDefinition definition, CancellationToken ct)
    {
        Interlocked.Increment(ref _activeRuns);
        _store.Update(s => s with { SpokenChecklist = definition.Checklist, SpokenChecklistItem = "" });
        _eventLog.Record("checklist.voice", new { name = definition.Checklist, phase = "start" });
        try
        {
            _lineCaution?.ChecklistStarted(definition.Checklist);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Checklist start hook failed for {Checklist}", definition.Checklist);
        }

        lock (_gate)
        {
            // Once per item per run (tech-log hook): a restart re-notes, a say-again does not.
            _notedDefects.Clear();
            _notedItem = null;
            _runChecklistName = definition.Checklist;
        }

        // Drive the visual /checklists page alongside the spoken run: open the same checklist
        // there, then mark each line as the dialogue completes it (voice-freeze semantics, so
        // the visual runner's retreat pass can't un-check what the crew already read out).
        _checklists.Select(definition.Checklist);
        // Read-through (2026-10-18) decides from cached values, so every verify dataref of
        // this checklist is subscribed before the title is spoken: the announcement is the
        // time the first values need to arrive. A line whose value has still not come is
        // run as challenge/response, never passed on the catalog default.
        if (_options.CurrentValue.ChecklistReadThroughSatisfied)
        {
            foreach (var dataref in definition.Items
                .Where(i => i.Verify is not null)
                .SelectMany(i => i.Verify!.ReferencedDatarefs()))
            {
                EnsureVerifyRead(dataref);
            }
        }

        try
        {
            await Speak($"{definition.Checklist} checklist.").ConfigureAwait(false);

            for (var index = 0; index < definition.Items.Count; index++)
            {
                var item = definition.Items[index];
                ct.ThrowIfCancellationRequested();
                _store.Update(s => s with { SpokenChecklistItem = item.Say });
                _baroAltimeter = null;

                // Already-set verify lines are read through (2026-10-18) when the switch is on;
                // everything else runs its behaviour's dialogue.
                var readThrough = _options.CurrentValue.ChecklistReadThroughSatisfied
                    && SatisfiedLineReadThrough.IsSatisfied(item, ReadVerifyLive);
                var completed = readThrough
                    ? await RunReadThroughAsync(item).ConfigureAwait(false)
                    : item.Behavior.ToLowerInvariant() switch
                    {
                        "verify" => await RunVerifyAsync(item, ct).ConfigureAwait(false),
                        "action" => await RunActionAsync(item, ct).ConfigureAwait(false),
                        "monitorcontrols" => await RunMonitorControlsAsync(item, ct).ConfigureAwait(false),
                        "captureminima" => await RunCaptureMinimaAsync(item, ct).ConfigureAwait(false),
                        _ => await RunAcknowledgeAsync(item, ct).ConfigureAwait(false),
                    };
                if (completed)
                {
                    _checklists.VoiceComplete(definition.Checklist, index);
                }
                else
                {
                    _checklists.VoiceSkip(definition.Checklist, index);
                }
                _eventLog.Record("checklist.voice.item", new
                {
                    name = definition.Checklist,
                    item = item.Say,
                    result = completed ? "done" : "skipped",
                    readThrough,
                    // "Baro Reference" lines only (2026-12-14): "std" or the hPa value the
                    // FO's altimeter had at the confirm; left out on every other line.
                    altimeter = BaroAltimeterField(item),
                });
            }

            await Speak($"{definition.Checklist} checklist complete.").ConfigureAwait(false);
            _eventLog.Record("checklist.voice", new { name = definition.Checklist, phase = "end" });
        }
        catch (OperationCanceledException)
        {
            _eventLog.Record("checklist.voice", new { name = definition.Checklist, phase = "cancelled" });
            // The captain hears that the FO has stopped (owner request 2026-11-01): a silent
            // stop looked like a dead voice pipeline. Fire-and-forget — the run's token is gone.
            _arbiter.EnqueueAsync(new SpeechRequest(
                $"{definition.Checklist} checklist cancelled.", SpeechPriority.Normal, Ttl: TimeSpan.FromSeconds(20), Tag: "checklist.cancelled"))
                .Observe(_logger, "Checklist cancelled line");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Voice checklist run failed");
        }
        finally
        {
            _store.Update(s => s with { SpokenChecklist = "", SpokenChecklistItem = "" });
            Interlocked.Decrement(ref _activeRuns);
            OpenIdleWindow();
        }
    }

    private async Task<bool> RunAcknowledgeAsync(ChecklistItemDefinition item, CancellationToken ct)
    {
        // An acknowledge/verify item that can never be answered (no accepted phrases, no
        // number) would loop "didn't catch that" forever — surface it instead of shipping it
        // silently (the predecessor validated this at load).
        if (item.AcceptedPhrases.Count == 0
            && !item.Expects.Equals("number", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Checklist item \"{Item}\" has no accepted phrases — auto-acknowledged", item.Say);
            await SpeakChallenge(item).ConfigureAwait(false);
            await SpeakConfirm(item).ConfigureAwait(false);
            return true;
        }

        await SpeakChallenge(item).ConfigureAwait(false);
        var answer = await AwaitAcceptedAsync(item, ct).ConfigureAwait(false);
        if (answer is null)
        {
            return false;
        }

        // What the answer passed over (2026-12-12: "Anti Ice - as required" in icing with
        // both engine switches off) is said in place of the confirm callout. The line is
        // still done - the answer is the captain's decision.
        if (LineCaution(item) is { } caution)
        {
            _logger.LogInformation("Checklist line \"{Item}\" answered - caution: {Caution}", item.Say, caution);
            _eventLog.Record("checklist.caution", new { name = _runChecklistName, item = item.Say, text = caution });
            await Speak(caution).ConfigureAwait(false);
            return true;
        }

        await SpeakConfirm(item).ConfigureAwait(false);
        return true;
    }

    private string? LineCaution(ChecklistItemDefinition item)
    {
        try
        {
            return _lineCaution?.CautionFor(item.System);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Line caution lookup failed for \"{Item}\"", item.Say);
            return null;
        }
    }

    /// <summary>The approach checklist's "Minimum" line: runs the interactive capture →
    /// read-back → confirm dialogue (Prosim2FO semantics — never proceed past minima on an
    /// unconfirmed value). A "not briefed" decision still completes the line; the answer IS
    /// the decision. A value that was already stored is said in the confirm callout
    /// (2026-12-12, EFHK: "Minimum, set" passed a decision altitude below the runway with
    /// nobody hearing it) - "Minimum, decision height one zero five, set". A stored DA/MDA at
    /// or below the runway is not read through: the dialogue drops it and captures again.</summary>
    internal async Task<bool> RunCaptureMinimaAsync(ChecklistItemDefinition item, CancellationToken ct)
    {
        await SpeakChallenge(item).ConfigureAwait(false);
        // With the elevation the DA/MDA height check runs here as in the arrival briefing
        // (2026-12-10: this path passed none, so only the decision-height rule applied).
        var stored = _minimaCapture.Stored;
        var minima = await _minimaCapture.RunAsync(_runwayElevation?.ElevationFt(), ct).ConfigureAwait(false);
        if (minima is null)
        {
            await Speak("Minimums not briefed.").ConfigureAwait(false);
        }
        else if (stored is not null && stored == minima)
        {
            await Speak(StoredMinimumConfirm(item, minima)).ConfigureAwait(false);
            return true;
        }

        await SpeakConfirm(item).ConfigureAwait(false);
        return true;
    }

    /// <summary>The confirm callout with the stored value in it: after the first comma of the
    /// file's callout ("Minimum, set" → "Minimum, decision height one zero five, set"), at
    /// the end of a callout with no comma, after the line's name when the file has none.</summary>
    internal string StoredMinimumConfirm(ChecklistItemDefinition item, Core.State.ArrivalMinima minima)
    {
        var value = Briefings.BriefingComposer.MinimaCallout(minima, withUnit: false);
        if (string.IsNullOrWhiteSpace(item.ConfirmCallout))
        {
            return $"{item.Say}, {value}";
        }

        var confirm = _tokens.Apply(item.ConfirmCallout);
        var comma = confirm.IndexOf(',', StringComparison.Ordinal);
        return comma < 0 ? $"{confirm}, {value}" : $"{confirm[..comma]}, {value}{confirm[comma..]}";
    }

    /// <summary>A verify line already set in the cockpit (2026-10-18): the FO says the line and
    /// its answer as one callout ("Flaps, retracted.") — the file's confirm callout with its
    /// tokens expanded, plus any tech-log note — and the line completes with no listening
    /// window. The pilot hears every line, so a run never sounds as if it jumped.</summary>
    internal async Task<bool> RunReadThroughAsync(ChecklistItemDefinition item)
    {
        var text = _tokens.Apply(SatisfiedLineReadThrough.Text(item));
        try
        {
            text += TechLogNote(item);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Tech-log note lookup failed for \"{Item}\"", item.Say);
        }

        _logger.LogInformation("Checklist line \"{Item}\" already set — read through", item.Say);
        await Speak(text).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> RunVerifyAsync(ChecklistItemDefinition item, CancellationToken ct)
    {
        await SpeakChallenge(item).ConfigureAwait(false);
        var retries = 0;
        var max = item.MaxRetries ?? DefaultMaxRetries;
        while (true)
        {
            var answer = await AwaitAcceptedAsync(item, ct).ConfigureAwait(false);
            if (answer is null)
            {
                return false; // skipped
            }

            if (EvaluateResponse(item, answer))
            {
                await SpeakConfirm(item).ConfigureAwait(false);
                return true;
            }

            retries++;
            if (retries <= max)
            {
                await Speak(_persona.Acknowledge(Persona.AckKind.AreYouSure, _phrases.NextAreYouSure()))
                    .ConfigureAwait(false);
            }
            else
            {
                // Never gives up — loops until set or skipped (predecessor semantics).
                retries = 0;
                await Speak($"{item.Say} still not set. Say \"skip\" to move on, or set it and respond again.")
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> RunActionAsync(ChecklistItemDefinition item, CancellationToken ct)
    {
        await SpeakChallenge(item).ConfigureAwait(false);
        var answer = await AwaitAcceptedAsync(item, ct).ConfigureAwait(false);
        if (answer is null)
        {
            return false;
        }

        if (item.Action is not null)
        {
            await _sweep.ExecuteAsync(item.Action, ct).ConfigureAwait(false);
        }

        await SpeakConfirm(item).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> RunMonitorControlsAsync(ChecklistItemDefinition item, CancellationToken ct)
    {
        // The ECAM F/CTL page for the check (speech.fctlPageForControlCheck, off by default):
        // selected before the challenge, given back however the check ends.
        if (_fctlPage is null)
        {
            return await RunMonitorControlsCoreAsync(item, ct).ConfigureAwait(false);
        }

        await _fctlPage.SelectAsync(ct).ConfigureAwait(false);
        try
        {
            return await RunMonitorControlsCoreAsync(item, ct).ConfigureAwait(false);
        }
        finally
        {
            await _fctlPage.RestoreAsync().ConfigureAwait(false);
        }
    }

    private async Task<bool> RunMonitorControlsCoreAsync(ChecklistItemDefinition item, CancellationToken ct)
    {
        await SpeakChallenge(item).ConfigureAwait(false);

        var composition = (item.Composition ?? "monitorThenSweep").ToLowerInvariant();
        if (composition != "sweeponly")
        {
            var outcome = await MonitorPhaseAsync(item, ct).ConfigureAwait(false);
            if (outcome == MonitorOutcome.Skipped)
            {
                await Speak("Flight controls check, skipped.").ConfigureAwait(false);
                return false;
            }

            if (outcome == MonitorOutcome.Aborted)
            {
                // ProSim dropped mid-check — saying "skipped" here would log a pilot decision
                // that never happened.
                await Speak("Flight controls check aborted — connection lost.").ConfigureAwait(false);
                return false;
            }
        }

        if (composition != "monitoronly" && item.Action is not null)
        {
            await _sweep.ExecuteAsync(item.Action, ct).ConfigureAwait(false);
        }

        await SpeakConfirm(item).ConfigureAwait(false);
        return true;
    }

    private enum MonitorOutcome
    {
        Completed,
        Skipped,

        /// <summary>ProSim dropped mid-check — not a pilot decision.</summary>
        Aborted,
    }

    /// <summary>Runs the captain-sweep watch with a command-only window open so skip/cancel
    /// still work.</summary>
    private async Task<MonitorOutcome> MonitorPhaseAsync(ChecklistItemDefinition item, CancellationToken ct)
    {
        // Checklist JSON authors the WATCHED axes captain-side (the human's controls in the
        // default geometry); with the human in the right seat the watch swaps to the FO-side
        // analogs — the monitor always watches the HUMAN, the sweep always drives the FO.
        var humanRight = PilotSeatMap.HumanIsRightSeat(_options.CurrentValue);
        var axes = new List<MonitorAxisSpec>();
        foreach (var (name, axis) in item.Axes ?? [])
        {
            var display = name.ToLowerInvariant() switch
            {
                "pitch" => "Elevator",
                "roll" => "Aileron",
                "rudder" => "Rudder",
                _ => name,
            };
            axes.Add(new MonitorAxisSpec(
                name, display, PilotSeatMap.Map(axis.Dataref, humanRight),
                axis.FullPositive, axis.FullNegative, axis.Neutral));
        }

        if (axes.Count == 0)
        {
            return MonitorOutcome.Completed;
        }

        var spec = new MonitorSpec(
            axes,
            Sequenced: string.Equals(item.Mode, "sequenced", StringComparison.OrdinalIgnoreCase),
            item.DwellMs ?? 400,
            item.FullThreshold ?? 0.95,
            item.NeutralThreshold ?? 0.05);

        var skip = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_gate)
        {
            _monitorSkip = skip;
        }

        // Commands + enabled feature phrases (reference semantics) — skip/cancel work and so
        // does a mid-check handover or radio call.
        OpenWindow(_router.CommandAndFeaturePhrases());
        try
        {
            var completed = await _monitor.RunAsync(
                spec, text => Speak(text), () => false, skip.Token).ConfigureAwait(false);
            return completed ? MonitorOutcome.Completed : MonitorOutcome.Aborted;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return MonitorOutcome.Skipped; // skip cancelled the monitor, not the run
        }
        finally
        {
            lock (_gate)
            {
                _monitorSkip = null;
            }

            skip.Dispose();
            CloseWindow();
        }
    }

    /// <summary>Opens the item's window and waits (indefinitely — silence keeps listening)
    /// for an accepted phrase; null means skipped.</summary>
    private async Task<string?> AwaitAcceptedAsync(ChecklistItemDefinition item, CancellationToken ct)
    {
        var misses = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var grammar = new List<string>(VoiceCommands.All);
            grammar.AddRange(ChecklistAnswerPhrases.For(item));
            grammar.AddRange(UniversalAnswers);
            if (item.Expects.Equals("number", StringComparison.OrdinalIgnoreCase))
            {
                grammar.Add(NumberGrammar.Sentinel);
            }

            var response = new TaskCompletionSource<EngineResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _response = response;
                _awaitingItem = item;
            }

            OpenWindow(grammar);
            EngineResponse result;
            try
            {
                using (ct.Register(() => response.TrySetCanceled()))
                {
                    // One reminder after a long silence (owner flight 2026-10-25: the Descent
                    // checklist waited 17 min on "Minimum" after the cabin PA swallowed the
                    // pilot's "skip"). Then the wait goes on as before — the FO never gives up.
                    var reminded = false;
                    while (true)
                    {
                        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var finished = await Task.WhenAny(response.Task, Task.Delay(ReminderAfter, delayCts.Token)).ConfigureAwait(false);
                        if (finished == response.Task)
                        {
                            delayCts.Cancel();
                            result = await response.Task.ConfigureAwait(false);
                            break;
                        }

                        ct.ThrowIfCancellationRequested();
                        if (!reminded)
                        {
                            reminded = true;
                            // The item's window again, whatever became of it (2026-12-12: the
                            // reminder spoke into a window that had been closed for a minute).
                            OpenWindow(grammar);
                            _eventLog.Record("checklist.voice.reminder", new { item = item.Say, afterSeconds = (int)ReminderAfter.TotalSeconds });
                            await SpeakTagged($"Still waiting on {item.Say}, Captain — say the answer, or skip.", "checklist.reminder").ConfigureAwait(false);
                        }
                    }
                }
            }
            finally
            {
                lock (_gate)
                {
                    _response = null;
                    _awaitingItem = null;
                }

                CloseWindow();
            }

            switch (result.Kind)
            {
                case ResponseKind.Skip:
                    await Speak($"Skipping {item.Say}.").ConfigureAwait(false);
                    return null;

                case ResponseKind.SayAgain:
                    misses = 0;
                    await Speak(item.Say).ConfigureAwait(false);
                    continue;

                case ResponseKind.NotCaught:
                    await RejectOnceAsync().ConfigureAwait(false);
                    continue;

                case ResponseKind.Hold:
                    misses = 0;
                    var resumed = await HoldUntilResumedAsync(item, ct).ConfigureAwait(false);
                    if (resumed.Answer is not null)
                    {
                        return resumed.Answer; // the pilot answered the held line itself
                    }

                    if (!resumed.LineNamed)
                    {
                        await Speak(item.Say).ConfigureAwait(false); // re-challenge after the hold
                    }

                    continue;

                default:
                    if (IsAccepted(item, result.Text))
                    {
                        return result.Text;
                    }

                    await RejectOnceAsync().ConfigureAwait(false);
                    continue;
            }
        }

        // One spoken reject per open item, then silence (issue #107): the 2026-08-23 lineup
        // had the FO chirp "Didn't catch that / Repeat please / Say again" three times in
        // eight seconds while the pilot was head-down before takeoff. Later misses are
        // absorbed (logged) — the item is still open and any valid answer still lands.
        async Task RejectOnceAsync()
        {
            misses++;
            if (misses > 1)
            {
                _logger.LogDebug(
                    "Checklist item \"{Item}\": unmatched answer #{Count} absorbed silently", item.Say, misses);
                return;
            }

            await SpeakTagged(
                _persona.Acknowledge(Persona.AckKind.DidNotCatch, _phrases.NextDidNotCatch()),
                "reject").ConfigureAwait(false);
        }
    }

    /// <summary>"hold the checklist" / "standby": acknowledge, then listen ONLY for the
    /// resume words (plus cancel/restart, which still route normally) so unrelated cockpit
    /// chatter can't accidentally resume. The item is re-challenged on resume. Since
    /// 2026-12-10 the held checklist's own name also resumes ("Resuming Lineup checklist,
    /// Strobe." — it restarted from the first line), and a short answer to the held line ends
    /// the hold and is that line's answer.</summary>
    private async Task<HoldResult> HoldUntilResumedAsync(ChecklistItemDefinition item, CancellationToken ct)
    {
        string name;
        lock (_gate)
        {
            name = _runChecklistName;
        }

        await Speak("Holding the checklist. Say resume checklist when ready.").ConfigureAwait(false);
        _eventLog.Record("checklist.voice", new { name, phase = "hold", item = item.Say });
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var grammar = new List<string>(VoiceCommands.ResumeWords)
            {
                VoiceCommands.Cancel,
                VoiceCommands.Restart,
                $"{name} checklist",
            };
            grammar.AddRange(ChecklistAnswerPhrases.For(item));
            var response = new TaskCompletionSource<EngineResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _response = response;
                _heldItem = item;
            }

            OpenWindow(grammar);
            EngineResponse result;
            try
            {
                using (ct.Register(() => response.TrySetCanceled()))
                {
                    result = await response.Task.ConfigureAwait(false);
                }
            }
            finally
            {
                lock (_gate)
                {
                    _response = null;
                    _heldItem = null;
                }

                CloseWindow();
            }

            // Cancel/restart complete the run elsewhere; any resume word ends the hold. The
            // hold window routes non-answers here as Phrase responses.
            if (result.Kind is ResponseKind.Phrase
                && VoiceCommands.ResumeWords.Any(w => CommandMatcher.Normalize(result.Text)
                    .Equals(CommandMatcher.Normalize(w), StringComparison.Ordinal)))
            {
                _eventLog.Record("checklist.voice", new { name, phase = "resume", item = item.Say, how = "resume-word" });
                await Speak("Resuming.").ConfigureAwait(false);
                return new HoldResult(LineNamed: false, Answer: null);
            }

            if (result.Kind is ResponseKind.ResumeNamed)
            {
                _eventLog.Record("checklist.voice", new { name, phase = "resume", item = item.Say, how = "checklist-name" });
                await Speak($"Resuming {name} checklist, {item.Say}.").ConfigureAwait(false);
                return new HoldResult(LineNamed: true, Answer: null);
            }

            if (result.Kind is ResponseKind.HeldAnswer && IsAccepted(item, result.Text))
            {
                _eventLog.Record("checklist.voice", new { name, phase = "resume", item = item.Say, how = "line-answer" });
                return new HoldResult(LineNamed: true, Answer: result.Text);
            }
        }
    }

    /// <summary>Non-committal confirmations any non-number item accepts (issue #107): real
    /// crews answer "as required" / "checked" to plenty of lines, and the verify backstop
    /// still cross-checks the aircraft — a wrong switch state is caught by "are you sure",
    /// never by refusing the phrase (the 2026-08-23 lineup rejected "as required" three
    /// times in a row at the worst possible moment).</summary>
    private static readonly string[] UniversalAnswers = ["as required", "checked"];

    /// <summary>Matching is against AcceptedPhrases (plus <see cref="UniversalAnswers"/>, and
    /// the words of the response column when the line shows words: <see cref="ChecklistAnswerPhrases"/>,
    /// flight of 2026-12-19): extracted number (when expected), exact
    /// equality, or whole-word containment ("QNH 1017 set" matches "set"; "reset" does not).
    /// A line that declares "set" / "checked" also takes the value itself read back, with
    /// nothing else said (issue #205 — <see cref="ChecklistValueAnswer"/>). Internal for tests.</summary>
    internal static bool IsAccepted(ChecklistItemDefinition item, string text)
    {
        var isNumber = item.Expects.Equals("number", StringComparison.OrdinalIgnoreCase);
        if (isNumber && NumberExtractor.TryExtract(text, out _))
        {
            return true;
        }

        if (ChecklistValueAnswer.Satisfies(item, text))
        {
            return true;
        }

        // Universal answers never satisfy a number item — "checked" is not a readback.
        var pool = isNumber ? item.AcceptedPhrases : ChecklistAnswerPhrases.For(item).Concat(UniversalAnswers);
        var normalized = CommandMatcher.Normalize(text);
        return pool.Any(phrase =>
        {
            var accepted = CommandMatcher.Normalize(phrase);
            return accepted.Length > 0
                && (normalized.Equals(accepted, StringComparison.Ordinal)
                    || $" {normalized} ".Contains($" {accepted} ", StringComparison.Ordinal));
        });
    }

    /// <summary>The verify backstop: an ACCEPTED phrase whose dataref condition is false (or
    /// whose read-back number is out of tolerance) is what triggers "are you sure".</summary>
    private bool EvaluateResponse(ChecklistItemDefinition item, string answer)
    {
        if (item.Expects.Equals("flapConfig", StringComparison.OrdinalIgnoreCase))
        {
            return EvaluateFlapConfig(answer);
        }

        if (item.Expects.Equals("number", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(item.ReadbackDataref)
            && NumberExtractor.TryExtract(answer, out var said))
        {
            var actual = ReadVerify(item.ReadbackDataref);
            var tolerance = item.ReadbackTolerance ?? 0.5;
            var ok = Math.Abs(said - actual) <= tolerance;
            _logger.LogInformation(
                "Readback {Ref}: said {Said}, actual {Actual}, tol {Tol} -> {Result}",
                item.ReadbackDataref, said, actual, tolerance, ok ? "pass" : "fail");
            return ok;
        }

        return item.Verify is null || ConditionEvaluator.Evaluate(item.Verify, ReadVerify);
    }

    /// <summary>The takeoff flap-config read-back (issue #125): a spoken config ("config 1
    /// plus F") must match the flap lever AND, when the PERF TO page carries one, the FMS
    /// performance entry — "looking at the performance" is the point, not phrase-matching. A
    /// generic "set"/"checked" answer makes the FO do the cross-check itself: lever in a
    /// takeoff detent and agreeing with the performance. A perf entry of 0 means the page is
    /// not filled yet — the lever alone then governs (fail-open per input, like the aircraft
    /// state check).</summary>
    private bool EvaluateFlapConfig(string answer)
    {
        var said = FlapConfigAnswer.TryParse(answer);
        var lever = (_flapLever ??= _dataRefs.Subscribe(ProsimDataRefNames.FcFlaps)).Value;
        var perf = (_perfFlaps ??= _dataRefs.Subscribe(ProsimDataRefNames.FmsPerfTakeoffFlaps)).Value;

        var ok = said is { } config
            ? lever == config && (perf == 0 || perf == config)
            : lever >= 1 && lever <= 3 && (perf == 0 || lever == perf);
        _logger.LogInformation(
            "Flap config read-back: said {Said}, lever {Lever}, perf {Perf} -> {Result}",
            said?.ToString() ?? "(generic)", lever, perf, ok ? "pass" : "fail");
        return ok;
    }

    private double ReadVerify(string dataref) => EnsureVerifyRead(dataref).GetValue(0.0);

    /// <summary>The read-through reader: null while ProSim has pushed nothing for the dataref,
    /// or when the connection dropped after the last push. The verify backstop keeps the
    /// 0-default read above — there a stale value still answers "are you sure" sensibly;
    /// here a default would pass a line the aircraft never confirmed.</summary>
    private double? ReadVerifyLive(string dataref)
    {
        var read = EnsureVerifyRead(dataref);
        return read.RawValue is null || read.IsStale ? null : read.GetValue(0.0);
    }

    private IDataRefSubscription EnsureVerifyRead(string dataref)
    {
        if (!_verifyReads.TryGetValue(dataref, out var read))
        {
            // Escape hatch (#83): verify/readback dataref names come from the user-editable
            // checklist JSON — they only exist at runtime.
            read = _dataRefs.SubscribeDynamic(dataref, DataRefTier.Normal);
            _verifyReads[dataref] = read;
        }

        return read;
    }
    private void RestartActive()
    {
        var name = _store.Snapshot().SpokenChecklist;
        if (!string.IsNullOrEmpty(name))
        {
            StartChecklist(name);
        }
    }

    private void CompleteResponse(EngineResponse response)
    {
        TaskCompletionSource<EngineResponse>? pending;
        lock (_gate)
        {
            pending = _response;
        }

        pending?.TrySetResult(response);
    }

    /// <summary>Idle grammar is the router's (campaign #82) — always listening for a start.</summary>
    private void OpenIdleWindow() => _router.OpenIdleWindow();

    private async Task Speak(string text)
        => await _arbiter.EnqueueAsync(new SpeechRequest(text, SpeechPriority.Normal, Tag: "checklist"))
            .ConfigureAwait(false);

    /// <summary>The first challenge of a line: its text plus, when the line's <c>system</c> tag
    /// matches an open tech-log item, "— note, open tech log item: …" (2026-10-09). Each item
    /// is noted once per checklist run, so a re-challenge (say again, after a hold) or a second
    /// tagged line about the same system stays plain. Advisory words only — acceptance,
    /// verification and the confirm callout are untouched.</summary>
    private async Task SpeakChallenge(ChecklistItemDefinition item)
    {
        var text = item.Say;
        try
        {
            var note = TechLogNote(item);
            if (note.Length > 0)
            {
                lock (_gate)
                {
                    _notedItem = item;
                }
            }

            text += note;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Tech-log note lookup failed for \"{Item}\"", item.Say);
        }

        await Speak(text).ConfigureAwait(false);
    }

    private string TechLogNote(ChecklistItemDefinition item)
    {
        if (_techLog is not { IsEnabled: true } techLog
            || _techLogOptions?.CurrentValue.FlagChecklistItems != true
            || string.IsNullOrWhiteSpace(item.System))
        {
            return "";
        }

        var matches = TechLogConsultation.MatchesForChecklistLine(item.System, techLog.OpenDefects);
        var fresh = new List<TechLogDefect>();
        lock (_gate)
        {
            foreach (var defect in matches)
            {
                if (_notedDefects.Add(defect.Id))
                {
                    fresh.Add(defect);
                }
            }
        }

        if (fresh.Count == 0)
        {
            return "";
        }

        _eventLog.Record("techlog.consulted", new
        {
            source = "checklist",
            checklist = _runChecklistName,
            item = item.Say,
            system = item.System,
            items = fresh.Select(d => d.Title).ToArray(),
        });
        return string.Concat(fresh.Select(TechLogConsultation.ChecklistNote));
    }

    /// <summary>Speak with an explicit tag — clarifier/reject lines must be attributable in
    /// the session jsonl (issue #66), not lumped under "checklist".</summary>
    private async Task SpeakTagged(string text, string tag)
        => await _arbiter.EnqueueAsync(new SpeechRequest(text, SpeechPriority.Normal, Tag: tag))
            .ConfigureAwait(false);

    /// <summary>The event's <c>altimeter</c> for a "Baro Reference" line: what the confirm
    /// found, else (a skipped line, a line answered with a caution) what it reads now.</summary>
    private object? BaroAltimeterField(ChecklistItemDefinition item)
    {
        if (!ApproachBaroReference.IsBaroReferenceLine(item))
        {
            return null;
        }

        if (_baroAltimeter is null)
        {
            var (std, hpa) = _tokens.FoAltimeter();
            _baroAltimeter = ApproachBaroReference.AltimeterField(std, hpa);
        }

        return _baroAltimeter;
    }

    private double? DestinationQnh()
    {
        try
        {
            return _destinationQnh?.Hpa();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Destination QNH lookup failed");
            return null;
        }
    }

    private async Task SpeakConfirm(ChecklistItemDefinition item)
    {
        if (ApproachBaroReference.IsBaroReferenceLine(item))
        {
            var (std, hpa) = _tokens.FoAltimeter();
            _baroAltimeter = ApproachBaroReference.AltimeterField(std, hpa);

            // Approach only, and only on standard (EFRO 2026-12-13: "Baro reference, standard,
            // set" above the transition level, with the QNH already given). The line still
            // completes - the checklist is not held; on a QNH the file's callout stands.
            if (std == true && ApproachBaroReference.IsApproachLine(_runChecklistName, item))
            {
                await Speak(ApproachBaroReference.StandardConfirm(DestinationQnh())).ConfigureAwait(false);
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(item.ConfirmCallout))
        {
            // Confirm callouts carry the same {altimeter}/{v1}/… tokens as voice-command
            // confirmations — expand them or the FO speaks the braces (issue #39).
            await Speak(_tokens.Apply(item.ConfirmCallout)).ConfigureAwait(false);
        }
    }
}
