using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Checklists;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.Abnormals;

/// <summary>
/// ECAM abnormal detection + memory drills, detect-and-report only (Prosim2FO semantics):
/// E/WD text is the primary trigger, the per-system dataref condition corroborates or stands
/// in when the text dataref is empty, an optional master/ECAM light gates, a per-procedure
/// debounce filters transients, and a fired latch blocks re-announcement until the trigger
/// clears. Warnings and drills speak Critical (pre-empting); cautions High. A triggered drill
/// additionally speaks its rapid memory items (350 ms gaps) and closing status verbatim —
/// never persona-styled, never actuating anything. A triggered ECAM procedure with action
/// lines follows its announcement with the interactive per-line dialogue
/// (<see cref="EcamDialogueCore"/>) under an exclusive mic borrow — one dialogue at a time,
/// FIFO, skipped if the failure clears before its turn, and disabled entirely (announce-only)
/// when no <see cref="IMicOwnership"/> was supplied.
/// </summary>
public sealed class FailureMonitor : IEcamDialogueIo, Core.State.IAbnormalDialogueControl, Core.Hosting.IStartupModule, IDisposable, IDrillSource
{
    private const int DrillGapMs = 350;

    private readonly ISpeechArbiter _arbiter;
    private readonly IProsimDataRefs _dataRefs;
    private readonly IFlightPhaseSource _flight;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<FailureMonitor> _logger;
    private readonly IMicOwnership? _mic;
    private readonly Core.State.SpeechStatusStore? _status;
    private readonly Core.State.ConfigProblemStore? _configProblems;
    private readonly EcamDialogueCore _ecamDialogue;
    private readonly SemaphoreSlim _oneDialogue = new(1, 1);
    private readonly CancellationTokenSource _dialogueCts = new();
    private readonly object _lock = new();
    private readonly Dictionary<string, IDataRefSubscription> _reads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TriggerState> _states = [];
    private readonly HashSet<string> _conditionFaultLogged = new(StringComparer.Ordinal);
    private bool _burstLogged;

    /// <summary>The burst that is held now (rc.21, DG): its ids, its kind and its first tick.</summary>
    private HeldBurst? _heldBurst;

    /// <summary>The last tick saw the aircraft cold and dark; and the tick it got power in
    /// this run (null = this run did not see a power-up).</summary>
    private bool _coldAndDarkSeen;
    private DateTimeOffset? _poweredSinceUtc;

    private sealed record HeldBurst(HashSet<string> Ids, bool PowerUp, DateTimeOffset SinceUtc);
    private bool _presubscribed;

    /// <summary>How long a trigger condition may stay without a value from ProSim before one
    /// line names the datarefs it waits for (issue #240) — long past the 7–9 s the values
    /// took on the 2026-11-14 restarts, so only a name this ProSim build does not have is
    /// reported.</summary>
    public static readonly TimeSpan UndeliveredNoteAfter = TimeSpan.FromSeconds(30);

    private IDataRefSubscription<string>? _ewdText;
    private IDataRefSubscription<double>? _masterWarning;
    private IDataRefSubscription<double>? _masterCaution;
    private IReadOnlyList<AbnormalDefinition> _definitions = [];
    private DialogueSession? _activeDialogue;
    private Timer? _timer;
    private int _ticking;
    private bool _ewdWarned;
    private bool _ewdLive;

    /// <summary>Optional <paramref name="micOwnership"/>: DI injects the registered seam, so
    /// live ECAM procedures run the interactive dialogue; without it (degraded mode, and the
    /// pre-existing detection tests) procedures are announce-only and drills are unaffected.
    /// Optional <paramref name="statusStore"/> publishes the running dialogue's title for the
    /// web page's cancel affordance (issue #56). Optional <paramref name="configProblems"/>
    /// surfaces malformed abnormal files on the web UI (issue #74).</summary>
    public FailureMonitor(
        ISpeechArbiter arbiter,
        IProsimDataRefs dataRefs,
        IFlightPhaseSource flight,
        JsonlEventLog eventLog,
        ILogger<FailureMonitor> logger,
        IMicOwnership? micOwnership = null,
        Core.State.SpeechStatusStore? statusStore = null,
        Core.State.ConfigProblemStore? configProblems = null,
        IOptionsMonitor<AbnormalsOptions>? options = null,
        Core.State.DeiceActivityStore? deiceActivity = null,
        Recognition.QuestionHearingNote? hearingNote = null)
    {
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(dataRefs);
        ArgumentNullException.ThrowIfNull(flight);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _arbiter = arbiter;
        _dataRefs = dataRefs;
        _flight = flight;
        _eventLog = eventLog;
        _logger = logger;
        _mic = micOwnership;
        _status = statusStore;
        _configProblems = configProblems;
        _options = options;
        _deiceActivity = deiceActivity;
        _ecamDialogue = new EcamDialogueCore(this, eventLog, () => Options, hearingNote is null ? null : hearingNote.Take);
    }

    /// <summary>Optional seam (issue #123 reopened): definitions flagged
    /// <see cref="AbnormalTrigger.HoldDuringDeice"/> are held while the GSX de-icing crew is
    /// Requested/Active. Null (degraded mode, the older tests) never holds.</summary>
    private readonly Core.State.DeiceActivityStore? _deiceActivity;

    private bool DeiceInProgress => _deiceActivity?.Snapshot().InProgress == true;

    /// <summary>The live <c>abnormals</c> section; defaults when the monitor was built
    /// without it (the pre-2026-10-08 tests).</summary>
    private AbnormalsOptions Options => _options?.CurrentValue ?? DefaultOptions;

    private static readonly AbnormalsOptions DefaultOptions = new();
    private readonly IOptionsMonitor<AbnormalsOptions>? _options;

    /// <summary>The running ECAM dialogue and the means to end it early. Voice abort lives in
    /// the dialogue core; this cancellation path serves the web button (user) and
    /// <see cref="ProcessTick"/> (the failure cleared mid-dialogue, issue #57).</summary>
    private sealed class DialogueSession
    {
        public required string Id { get; init; }

        public required string Title { get; init; }

        public required CancellationTokenSource Cts { get; init; }

        /// <summary>Why the session was cancelled ("cleared" / "user") — set BEFORE
        /// <see cref="Cts"/> fires so the unwind path can announce the right thing.</summary>
        public string? EndReason { get; set; }
    }

    /// <summary>Drill voice phrases for the recognition idle grammar (drills are also
    /// voice-invocable as rehearsals).</summary>
    public IReadOnlyList<string> DrillPhrases
        => [.. _definitions.Where(d => d.IsDrill).SelectMany(d => d.VoiceTriggers)];

    /// <inheritdoc/>
    public IReadOnlyList<(string Title, IReadOnlyList<string> Triggers)> Drills
        => [.. _definitions.Where(d => d.IsDrill).Select(d => (d.Title, (IReadOnlyList<string>)[.. d.VoiceTriggers]))];

    /// <summary>Raised (id, title) when a real abnormal fires — the seam the tech log uses to
    /// remember which abnormals happened this flight (for the deferred post-abnormal offer)
    /// without re-parsing the event log. Fires on the monitor's tick thread.</summary>
    public event Action<string, string>? FailureDetected;

    /// <summary>Raised (id, title) when a detected abnormal cleared before the FO had begun to
    /// announce it (issue #240): for the crew it never happened, so whoever remembered it from
    /// <see cref="FailureDetected"/> forgets it — the tech log's end-of-flight offer does. The
    /// event log carries the same fact as <c>failure.retracted</c> for the debrief. Fires on the
    /// monitor's tick thread, outside its lock.</summary>
    public event Action<string, string>? FailureRetracted;

    /// <summary>Raised when an ECAM dialogue ends, whichever way (completed, cleared, cancelled,
    /// session-ended) — the scenario mode's decision turn follows it (issue #197). Fired outside
    /// the lock, on the dialogue's thread.</summary>
    public event Action<string, string>? AbnormalEnded;

    /// <summary>True while a drill or an ECAM dialogue runs (issue #197: nothing is armed then).</summary>
    public bool DialogueActive
    {
        get
        {
            lock (_lock)
            {
                return _activeDialogue is not null;
            }
        }
    }

    /// <summary>True when a definition with this id is loaded (the scenario catalogue is
    /// checked against it — a scenario the FO cannot respond to is refused).</summary>
    public bool HasAbnormal(string id)
    {
        lock (_lock)
        {
            return _definitions.Any(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void Start()
    {
        // User tree, not the install dir (ADR-0007) — seeded from shipped defaults at startup.
        // Malformed files log AND surface on the web banner (issue #74) instead of the old
        // silent skip.
        var failed = 0;
        _configProblems?.ClearArea(Core.State.ConfigAreas.Abnormals);
        Load(AbnormalLoader.LoadFolder(Core.Configuration.UserConfigPaths.Abnormals, (file, message) =>
        {
            failed++;
            _logger.LogWarning("Abnormal file {File} failed to load: {Message}", file, message);
            _configProblems?.Report(Core.State.ConfigAreas.Abnormals, file, message);
        }));
        _logger.LogInformation("Loaded {Count} abnormal definitions ({Drills} drills); {Failed} file(s) failed to parse",
            _definitions.Count, _definitions.Count(d => d.IsDrill), failed);
        _timer = new Timer(_ => Tick(), null, 1000, 500); // 2 Hz, fixed (the predecessor's detectionRateHz default; no config knob here yet)
    }

    /// <summary>Replaces the definition set — exposed for tests (Start loads from disk).</summary>
    public void Load(IReadOnlyList<AbnormalDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);

        lock (_lock)
        {
            _definitions = definitions;
            _states.Clear();
            _conditionFaultLogged.Clear(); // a reloaded definition earns one fresh warning
            _presubscribed = false;
            foreach (var definition in _definitions)
            {
                _states[definition.Id] = new TriggerState();
            }
        }
    }

    public void Dispose()
    {
        _dialogueCts.Cancel(); // stops a running/queued ECAM dialogue mid-line
        _timer?.Dispose();
        _ewdText?.Dispose();
        _masterWarning?.Dispose();
        _masterCaution?.Dispose();
        foreach (var read in _reads.Values)
        {
            read.Dispose();
        }

        _dialogueCts.Dispose();
        _oneDialogue.Dispose();
    }

    /// <summary>Runs a drill by voice phrase (ground rehearsal). Returns false when no drill
    /// matches.</summary>
    public bool TryRunDrillByPhrase(string phrase)
    {
        var drill = _definitions.FirstOrDefault(d => d.IsDrill
            && d.VoiceTriggers.Any(t => t.Equals(phrase, StringComparison.OrdinalIgnoreCase)));
        if (drill is null)
        {
            return false;
        }

        _eventLog.Record("drill.invoked", new { id = drill.Id, origin = "voice" });
        _ = SpeakDrillAsync(drill);
        return true;
    }

    /// <summary>One evaluation pass — public for tests.</summary>
    public void ProcessTick(DateTimeOffset nowUtc)
    {
        // Cancelled outside the lock: Cancel() can run continuations synchronously, and one
        // of those may re-enter this monitor.
        CancellationTokenSource? clearedDialogue = null;
        List<(string Id, string Title)>? retracted = null;

        lock (_lock)
        {
            Presubscribe();
            if (!_flight.IsLive || !Options.Enabled)
            {
                // Switched off (abnormals.enabled, 2026-10-08) reads like not-live: nothing
                // detected, every latch dropped, a running dialogue ended. Drills stay
                // voice-invocable — they do not pass through here.
                // Flight-live gate (issue #114): with MSFS on the main menu or not running,
                // ProSim still pushes cold-and-dark indications — unaligned IRs, unpowered
                // packs, dead generators — and the 2026-08-29 launch test had the FO working
                // ECAM faults at an empty sim. Hold, and drop every per-flight latch so the
                // next session starts clean rather than inheriting a "fired" fault.
                clearedDialogue = ResetForNotLive(ref retracted);
            }
            else
            {
                clearedDialogue = Evaluate(nowUtc, ref retracted);
            }
        }

        clearedDialogue?.Cancel();
        if (retracted is null)
        {
            return;
        }

        foreach (var (id, title) in retracted)
        {
            try
            {
                FailureRetracted?.Invoke(id, title);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "FailureRetracted subscriber threw for {Id}", id);
            }
        }
    }

    /// <summary>Registers every dataref the triggers, corroborations and cleared rules read, on
    /// the first tick after a load — live flight or not, phase armed or not; caller holds
    /// <see cref="_lock"/>. Until 2026-11-14 a name was registered the first time its definition
    /// was evaluated, which after an app start in flight is the tick the phase commits: the
    /// value then arrived seconds after the condition had already been judged on the fallback
    /// (issue #240). Registered from the start, the values are usually in before any phase
    /// arms; <see cref="AnyLeafUnreadable"/> covers the rest.</summary>
    private void Presubscribe()
    {
        if (_presubscribed)
        {
            return;
        }

        _presubscribed = true;
        foreach (var definition in _definitions)
        {
            var names = new List<string>();
            CollectDatarefs(definition.Trigger?.Condition, names);
            CollectDatarefs(definition.ClearedWhen, names);
            if (!string.IsNullOrWhiteSpace(definition.Trigger?.Corroborate))
            {
                names.Add(definition.Trigger.Corroborate);
            }

            foreach (var name in names)
            {
                try
                {
                    Subscription(name);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ObjectDisposedException)
                {
                    // A name the table refuses is reported where it is evaluated (issue #228).
                }
            }
        }
    }

    private static void CollectDatarefs(VerifyCondition? condition, List<string> names)
    {
        if (condition is null)
        {
            return;
        }

        if (condition.IsCompound)
        {
            foreach (var child in condition.Conditions!)
            {
                CollectDatarefs(child, names);
            }

            return;
        }

        if (!string.IsNullOrWhiteSpace(condition.Dataref))
        {
            names.Add(condition.Dataref);
        }
    }

    /// <summary>Drops every trigger latch and ends a running dialogue silently. Returns the
    /// dialogue's CTS for the caller to cancel outside the lock, or null.</summary>
    private CancellationTokenSource? ResetForNotLive(ref List<(string Id, string Title)>? retracted)
    {
        var hadState = false;
        foreach (var definition in _definitions)
        {
            var state = _states[definition.Id];
            hadState |= state.Fired || state.RisingSinceUtc is not null;
            if (state.Fired)
            {
                // The flight went away with the announcement still waiting: it is not spoken
                // later, at an empty sim, and the detection does not count.
                Retract(definition, state, "session-ended", ref retracted);
            }

            state.Fired = false;
            state.RisingSinceUtc = null;
            state.SuppressionLogged = false;
            state.UndeliveredSinceUtc = null;
            state.UndeliveredLogged = false;
        }

        if (hadState)
        {
            _logger.LogInformation("Flight not live — abnormal trigger latches reset");
        }

        _heldBurst = null;
        _burstLogged = false;
        _coldAndDarkSeen = false;
        _poweredSinceUtc = null;

        if (_activeDialogue is not { } active)
        {
            return null;
        }

        active.EndReason = "session-ended";
        return active.Cts;
    }

    /// <summary>The live-flight evaluation pass; caller holds <see cref="_lock"/>. Returns the
    /// CTS of a dialogue whose failure cleared this tick — cancelled by the caller outside the
    /// lock, since Cancel() can run continuations synchronously that re-enter this monitor.</summary>
    private CancellationTokenSource? Evaluate(DateTimeOffset nowUtc, ref List<(string Id, string Title)>? retracted)
    {
        CancellationTokenSource? clearedDialogue = null;
        {
            var phase = _flight.CurrentPhase;
            var ewdText = ReadEwdText();

            // The power-up moment (rc.21, DG): the first tick out of cold and dark.
            if (phase == FlightPhase.ColdAndDark)
            {
                _coldAndDarkSeen = true;
                _poweredSinceUtc = null;
            }
            else if (_coldAndDarkSeen)
            {
                _coldAndDarkSeen = false;
                _poweredSinceUtc = nowUtc;
            }

            foreach (var definition in _definitions)
            {
                if (!definition.Enabled)
                {
                    continue;
                }

                var state = _states[definition.Id];
                if (!PhaseArmed(definition, phase))
                {
                    NoteHeldUnpowered(definition, state, phase, ewdText);
                    continue;
                }

                // Packs OFF for the de-icing treatment is the procedure, not a fault (issue
                // #123 reopened, EFHK 2026-10-10: pack-1/pack-2 FAULT for 3.98 s while the
                // trucks sprayed, three ECAM lines spoken). A flagged definition is held — its
                // rising edge forgotten — from the crew's Requested edge to Completed; a
                // fault already latched before de-icing clears on its own rule as usual.
                if (definition.Trigger?.HoldDuringDeice == true && !state.Fired && DeiceInProgress)
                {
                    state.RisingSinceUtc = null;
                    if (!state.HeldDeiceLogged)
                    {
                        state.HeldDeiceLogged = true;
                        _logger.LogInformation(
                            "Abnormal {Id} held — GSX de-icing in progress (packs off is the procedure, not a fault)",
                            definition.Id);
                    }

                    continue;
                }

                state.HeldDeiceLogged = false;

                if (!SequencerEnabled(definition))
                {
                    state.RisingSinceUtc = null;
                    continue;
                }

                var signal = EvaluateTrigger(definition, ewdText, out var corroborateSuppressed);
                if (corroborateSuppressed && !state.SuppressionLogged)
                {
                    // This path was invisible on the 2026-08-23 flight (issue #103): an
                    // injected GEN 1 fault fired the raw trigger every tick and the
                    // corroborate silently discarded it — one line per episode makes the
                    // suppression diagnosable.
                    state.SuppressionLogged = true;
                    _logger.LogInformation(
                        "Abnormal {Id} trigger is firing but corroborate {Corroborate} reads low — suppressed",
                        definition.Id, definition.Trigger!.Corroborate);
                }
                else if (!corroborateSuppressed)
                {
                    state.SuppressionLogged = false;
                }

                if (state.Fired)
                {
                    // A latched fault only clears on its authored clearedWhen condition —
                    // the trigger signal dropping is NOT proof (issue #103: deselecting the
                    // ECAM page false-cleared a live GEN fault four times on 2026-08-23,
                    // and the FO announced "has cleared" over a dead generator). Without a
                    // clearedWhen, signal absence remains the only clue we have; an
                    // unreadable condition (null) never clears.
                    // A trigger that cannot be judged (null — its datarefs undelivered, or
                    // stale on a connection drop, issue #240) is no proof either.
                    var cleared = definition.ClearedWhen is not null
                        ? ((IEcamDialogueIo)this).TryEvaluate(definition.ClearedWhen) == true
                        : signal == false;
                    if (!cleared)
                    {
                        continue;
                    }

                    state.Fired = false;
                    state.RisingSinceUtc = null;
                    _eventLog.Record("failure.cleared", new { id = definition.Id });
                    Retract(definition, state, "cleared-before-announced", ref retracted);

                    // A dialogue mid-run for this failure ends now (issue #57): the
                    // 2026-08-15 flight had the FO demanding a gen reset for 13 minutes
                    // after the generators came back on line.
                    if (_activeDialogue is { } active
                        && string.Equals(active.Id, definition.Id, StringComparison.Ordinal))
                    {
                        active.EndReason = "cleared";
                        clearedDialogue = active.Cts;
                    }

                    continue;
                }

                NoteUndelivered(definition, state, signal is null, nowUtc);
                if (signal != true)
                {
                    // Not met, or not known: a condition whose datarefs have delivered nothing
                    // yet is "unknown", never "false / 0" (issue #240) — no rising edge on it.
                    state.RisingSinceUtc = null;
                    continue;
                }

                state.RisingSinceUtc ??= nowUtc;
                var debounce = TimeSpan.FromSeconds(definition.Trigger!.DebounceSeconds);
                if (nowUtc - state.RisingSinceUtc < debounce)
                {
                    continue;
                }

                // A burst of triggers on the ground with the engines off (a ProSim
                // configuration load, the fire test — issue #123, 2026-11-01) is held until
                // it has persisted; the rises stay recorded so the hold is re-judged each tick.
                if (BurstHold() is { Until: var holdUntil, PowerUp: var powerUp } && nowUtc < holdUntil)
                {
                    // Since the first rise of the burst, not since the tick the debounce ended.
                    _heldBurst ??= new HeldBurst(
                        new HashSet<string>(StringComparer.Ordinal), powerUp,
                        _states.Values.Min(s => s.RisingSinceUtc) ?? nowUtc);
                    _heldBurst.Ids.Add(definition.Id);
                    if (!_burstLogged)
                    {
                        _burstLogged = true;
                        _logger.LogInformation(
                            "Abnormal burst — {Count} trigger(s) rose together on the ground with the engines off (a configuration load or a test?); holding every trigger until {HoldUntil:HH:mm:ss}Z",
                            _states.Count(s => s.Value.RisingSinceUtc is not null), holdUntil);
                        _eventLog.Record("failure.burst-held", new
                        {
                            ids = _states.Where(s => s.Value.RisingSinceUtc is not null).Select(s => s.Key).ToArray(),
                            holdUntilUtc = holdUntil,
                            powerUp,
                        });
                    }

                    continue;
                }

                state.Fired = true;
                Fire(definition, state);
            }

            if (_burstLogged && _states.All(s => s.Value.RisingSinceUtc is null || s.Value.Fired))
            {
                _burstLogged = false; // the burst is over, one way or the other
            }

            ClassifyHeldBurst(nowUtc);
        }

        return clearedDialogue;
    }

    private AbnormalBurstGuard.Hold? BurstHold()
    {
        var data = _flight.Snapshot().Data;
        var onGround = data?.OnGround ?? _flight.CurrentPhase.IsAtGate();
        var anyEngineRunning = data?.AnyEngineRunning ?? false;
        return AbnormalBurstGuard.Judge(
            _states.Select(s => (s.Key, s.Value.RisingSinceUtc)), onGround, anyEngineRunning, _poweredSinceUtc);
    }

    /// <summary>The end of a held burst (rc.21, DG); caller holds <see cref="_lock"/>. When each
    /// trigger of the burst went away with none let go, the burst was a test: nothing was
    /// announced, no abnormal ran, no <c>failure.detected</c> was written (so the tech log is
    /// offered nothing and the debrief counts nothing). One line and one event say so. A
    /// trigger that outlasted the hold fired on today's path: the burst is not classified.</summary>
    private void ClassifyHeldBurst(DateTimeOffset nowUtc)
    {
        if (_heldBurst is not { } burst)
        {
            return;
        }

        var states = burst.Ids.Select(id => _states.TryGetValue(id, out var state) ? state : null).ToList();
        if (states.Any(s => s is { Fired: true }))
        {
            _heldBurst = null;
            return;
        }

        if (states.Any(s => s is { RisingSinceUtc: not null }))
        {
            return; // still held
        }

        _heldBurst = null;
        var ids = burst.Ids.Order(StringComparer.Ordinal).ToArray();
        var reason = burst.PowerUp ? AbnormalBurstGuard.ReasonPowerUp : AbnormalBurstGuard.ReasonClearedInHold;
        var heldSeconds = Math.Round((nowUtc - burst.SinceUtc).TotalSeconds, 1);
        _logger.LogInformation(
            "Abnormal burst classified as a test ({Reason}): {Count} trigger(s) [{Ids}] went away together after {Held} s with none announced",
            reason, ids.Length, string.Join(", ", ids), heldSeconds);
        _eventLog.Record("failure.burst-classified", new { ids, reason, classification = "test", heldSeconds });
    }

    /// <summary>Web-button escape (issue #56): ends the running ECAM dialogue without needing
    /// a recognized voice command. The unwind path acknowledges aloud and returns the mic.</summary>
    public bool CancelActiveDialogue()
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            if (_activeDialogue is not { } active)
            {
                return false;
            }

            active.EndReason = "user";
            cts = active.Cts;
        }

        cts.Cancel();
        return true;
    }

    /// <summary>A detection whose announcement had not begun when the failure went away is
    /// taken back (issue #240, 2026-11-14: five abnormals detected 11 s after an app start in
    /// the climb, cleared 7–9 s later, yet spoken one after the other, counted as "5 abnormals
    /// handled" and offered to the tech log one by one). The waiting announcement drops itself
    /// at the arbiter's dequeue check; <c>failure.retracted</c> takes the detection out of the
    /// debrief facts; <see cref="FailureRetracted"/> takes it out of the tech-log offer. An
    /// announcement already begun stands — the crew heard it. Caller holds <see cref="_lock"/>.</summary>
    private void Retract(AbnormalDefinition definition, TriggerState state, string reason, ref List<(string Id, string Title)>? retracted)
    {
        var announcement = state.Announcement;
        state.Announcement = null;
        if (announcement is null || !announcement.TryRetract())
        {
            return;
        }

        _eventLog.Record("failure.retracted", new { id = definition.Id, title = definition.Title, reason });
        _logger.LogInformation(
            "Abnormal {Id} went away before its announcement was spoken ({Reason}) — not announced, not counted, not offered to the tech log",
            definition.Id, reason);
        (retracted ??= []).Add((definition.Id, definition.Title));
    }

    /// <summary>One Information line per episode for a trigger condition that has had no value
    /// from ProSim for <see cref="UndeliveredNoteAfter"/> — a silent "unknown" would look like
    /// a broken monitor in the log (the #103 / #116 diagnosability rule).</summary>
    private void NoteUndelivered(AbnormalDefinition definition, TriggerState state, bool unknown, DateTimeOffset nowUtc)
    {
        if (!unknown)
        {
            state.UndeliveredSinceUtc = null;
            state.UndeliveredLogged = false;
            return;
        }

        state.UndeliveredSinceUtc ??= nowUtc;
        if (state.UndeliveredLogged || nowUtc - state.UndeliveredSinceUtc < UndeliveredNoteAfter)
        {
            return;
        }

        state.UndeliveredLogged = true;
        var names = new List<string>();
        CollectDatarefs(definition.Trigger?.Condition, names);
        var waiting = names
            .Distinct(StringComparer.Ordinal)
            .Where(Undelivered);
        _logger.LogInformation(
            "Abnormal {Id} condition is not judged — ProSim has delivered no value for {Datarefs} in {Seconds:F0} s (a name this ProSim build does not have, or the connection is down); its E/WD text still triggers",
            definition.Id, string.Join(", ", waiting), UndeliveredNoteAfter.TotalSeconds);
    }

    private bool Undelivered(string dataref)
    {
        try
        {
            var read = Subscription(dataref);
            return read.RawValue is null || read.IsStale;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ObjectDisposedException)
        {
            return false; // a name the table refuses has its own warning (issue #228)
        }
    }

    private void Fire(AbnormalDefinition definition, TriggerState state)
    {
        _eventLog.Record("failure.detected", new { id = definition.Id, title = definition.Title });
        try
        {
            FailureDetected?.Invoke(definition.Id, definition.Title);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "FailureDetected subscriber threw for {Id}", definition.Id);
        }
        if (definition.IsDrill)
        {
            if (definition.IsSequenced)
            {
                // The named sequencer paces the items on the flight data (issue #187); the
                // monitor only announces. A voice rehearsal still reads the file straight.
                _eventLog.Record("drill.started", new { id = definition.Id, sequencer = definition.Sequencer });
                _ = _arbiter.EnqueueAsync(new SpeechRequest(
                    definition.Announce, SpeechPriority.Critical, Tag: $"drill:{definition.Id}"));
                return;
            }

            _ = SpeakDrillAsync(definition, selfAnnounced: true);
            return;
        }

        var announcement = BuildAnnouncement(definition);
        var priority = definition.Severity.Equals("warning", StringComparison.OrdinalIgnoreCase)
            ? SpeechPriority.Critical
            : SpeechPriority.High;

        // The announcement re-checks itself when the arbiter takes it off the queue: five
        // false detections queued behind each other were all spoken on 2026-11-14 although
        // every one had cleared by then (issue #240).
        var latch = new AnnouncementLatch();
        state.Announcement = latch;
        _ = _arbiter.EnqueueAsync(new SpeechRequest(
            announcement, priority, IsStillValid: latch.TryBegin, Tag: $"abnormal:{definition.Id}"));

        // The announcement always plays; the interactive per-line dialogue follows only when
        // there are action lines to work, a mic seam to hold them on, and the pilot has not
        // switched the dialogue off (abnormals.interactiveDialogue).
        if (_mic is not null && definition.Actions.Count > 0 && Options.InteractiveDialogue)
        {
            _ = Task.Run(() => RunEcamDialogueAsync(definition));
        }
    }

    /// <summary>
    /// One ECAM dialogue at a time (FIFO by semaphore turn — the severity pre-emption of
    /// Prosim2FO's engine is not ported; a later Critical announcement still jumps the audio
    /// queue). When its turn comes, a detection that has already cleared is skipped, matching
    /// the predecessor. A RUNNING dialogue additionally carries its own cancellation source so
    /// the web button (issue #56) and a failure clearing mid-run (issue #57) can end it — the
    /// unwind announces why. The mic borrow's using-disposal restores normal routing on every
    /// path.
    /// </summary>
    private async Task RunEcamDialogueAsync(AbnormalDefinition definition)
    {
        var token = _dialogueCts.Token;
        try
        {
            await _oneDialogue.WaitAsync(token).ConfigureAwait(false);
            DialogueSession? session = null;
            try
            {
                lock (_lock)
                {
                    if (_states.TryGetValue(definition.Id, out var state) && !state.Fired)
                    {
                        _eventLog.Record("abnormal.skipped",
                            new { id = definition.Id, reason = "cleared-before-run" });
                        _logger.LogInformation(
                            "Skipping ECAM dialogue for {Id} — already cleared", definition.Id);
                        return;
                    }

                    session = new DialogueSession
                    {
                        Id = definition.Id,
                        Title = definition.Title,
                        Cts = CancellationTokenSource.CreateLinkedTokenSource(token),
                    };
                    _activeDialogue = session;
                }

                _status?.Update(s => s with { ActiveAbnormal = definition.Title });

                try
                {
                    using (await BorrowMicAsync("abnormal:" + definition.Id, session.Cts.Token).ConfigureAwait(false))
                    {
                        await _ecamDialogue.RunAsync(definition, session.Cts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    // Session-only cancellation: the fault cleared, or the user hit the web
                    // cancel. Announce on a fresh token — the session's is already cancelled.
                    var reason = session.EndReason ?? "user";
                    _eventLog.Record("abnormal.ended", new { id = definition.Id, reason });
                    if (reason == "session-ended")
                    {
                        // The flight is gone (issue #114) — nobody to announce to.
                        return;
                    }

                    var announcement = reason == "cleared"
                        ? $"The {SpokenFaultName(definition.Title, definition.Announce)} has cleared. Resuming normal duties."
                        : "ECAM cancelled. Resuming normal duties.";
                    await ((IEcamDialogueIo)this)
                        .SpeakAsync(announcement, CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_activeDialogue, session))
                    {
                        _activeDialogue = null;
                    }
                }

                _status?.Update(s => s with { ActiveAbnormal = "" });
                if (session is not null)
                {
                    try
                    {
                        AbnormalEnded?.Invoke(session.Id, session.EndReason ?? "completed");
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "AbnormalEnded subscriber threw for {Id}", session.Id);
                    }
                }

                session?.Cts.Dispose();
                try
                {
                    _oneDialogue.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Disposed while this dialogue was finishing — nothing left to release to.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down — the dialogue just stops.
        }
        catch (ObjectDisposedException)
        {
            // Disposed while waiting our turn — same as cancellation.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ECAM dialogue failed for {Id}", definition.Id);
        }
    }

    /// <summary>Waits for the mic if another guided dialogue (tech log, minima capture) holds
    /// it — an abnormal is urgent but Borrow throws on overlap by design, so we poll rather
    /// than crash either dialogue.</summary>
    private async Task<IDisposable> BorrowMicAsync(string owner, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_mic!.IsBorrowed)
            {
                try
                {
                    return _mic.Borrow(owner);
                }
                catch (InvalidOperationException)
                {
                    // Lost the race to another dialogue — keep waiting.
                }
            }

            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }
    }

    // ---- IEcamDialogueIo (the dialogue core's speak/listen/verify seam) ----

    Task IEcamDialogueIo.SpeakAsync(string text, CancellationToken cancellationToken)
        => string.IsNullOrWhiteSpace(text)
            ? Task.CompletedTask
            : _arbiter.EnqueueAsync(
                new SpeechRequest(text, SpeechPriority.High, Tag: "abnormal"), cancellationToken);

    Task<string?> IEcamDialogueIo.ListenAsync(
        IReadOnlyList<string> grammar, TimeSpan timeout, CancellationToken cancellationToken)
        => _mic!.ListenAsync(grammar, timeout, cancellationToken);

    /// <summary>Null (→ ask the pilot) when any leaf dataref has no pushed value yet or went
    /// stale on a connection drop — the analogue of Prosim2FO's "not connected → Ask", since
    /// <see cref="ConditionEvaluator"/> itself is fail-closed and never throws.</summary>
    bool? IEcamDialogueIo.TryEvaluate(VerifyCondition condition)
    {
        ArgumentNullException.ThrowIfNull(condition);

        lock (_lock)
        {
            return AnyLeafUnreadable(condition) ? null : ConditionEvaluator.Evaluate(condition, Read);
        }
    }

    private bool AnyLeafUnreadable(VerifyCondition condition)
    {
        if (condition is null)
        {
            return false; // a null child — the evaluator's own fault, reported there (issue #228)
        }

        if (condition.IsCompound)
        {
            return condition.Conditions!.Any(AnyLeafUnreadable);
        }

        if (string.IsNullOrWhiteSpace(condition.Dataref))
        {
            return false; // malformed leaf — let the evaluator fail it closed
        }

        var subscription = Subscription(condition.Dataref);
        return subscription.RawValue is null || subscription.IsStale;
    }

    private string BuildAnnouncement(AbnormalDefinition definition)
    {
        // Acknowledge the lit master light first (predecessor's acknowledgeMaster default).
        var warning = definition.Severity.Equals("warning", StringComparison.OrdinalIgnoreCase);
        var light = warning
            ? _masterWarning ??= _dataRefs.Subscribe(ProsimDataRefNames.MipMasterWarningFo)
            : _masterCaution ??= _dataRefs.Subscribe(ProsimDataRefNames.MipMasterCautionFo);
        if (light.Value > 0.5)
        {
            return (warning ? "Master warning. " : "Master caution. ") + definition.Announce;
        }

        return definition.Announce;
    }

    private async Task SpeakDrillAsync(AbnormalDefinition drill, bool selfAnnounced = false)
    {
        try
        {
            _eventLog.Record("drill.started", new { id = drill.Id });
            await _arbiter.EnqueueAsync(new SpeechRequest(
                drill.Announce, SpeechPriority.Critical, Tag: $"drill:{drill.Id}")).ConfigureAwait(false);

            foreach (var action in drill.Actions)
            {
                await Task.Delay(DrillGapMs).ConfigureAwait(false);
                await _arbiter.EnqueueAsync(new SpeechRequest(
                    action.Say, SpeechPriority.Critical, Tag: $"drill:{drill.Id}")).ConfigureAwait(false);
            }

            foreach (var status in drill.Status)
            {
                await Task.Delay(DrillGapMs).ConfigureAwait(false);
                await _arbiter.EnqueueAsync(new SpeechRequest(
                    status, SpeechPriority.Critical, Tag: $"drill:{drill.Id}")).ConfigureAwait(false);
            }

            _eventLog.Record("drill.completed", new { id = drill.Id });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Drill speech failed");
        }
    }

    /// <summary>True = the trigger is firing, false = it is not, null = it cannot be judged:
    /// a dataref of its condition has delivered nothing yet (or went stale) and the E/WD text
    /// does not decide on its own (<see cref="CombineSignal"/>).</summary>
    private bool? EvaluateTrigger(AbnormalDefinition definition, string ewdText, out bool corroborateSuppressed)
    {
        corroborateSuppressed = false;
        var trigger = definition.Trigger!;
        bool? textHit = trigger.EwdText.Count > 0
            ? trigger.EwdText.Any(p => ewdText.Contains(p, StringComparison.OrdinalIgnoreCase))
            : null;

        bool? condHit = null;
        var conditionUnknown = false;
        if (trigger.Condition is not null)
        {
            try
            {
                // "No value yet" is not 0 (issue #240): elec-gen-1-fault is "Gen1Line equals 0
                // AND engine 1 running" — after the 2026-11-14 restart in the climb the engine
                // flag (shared with other readers) was in and the relay was not, the relay read
                // its fallback 0, and the FO announced a generator fault on a healthy aircraft.
                if (AnyLeafUnreadable(trigger.Condition))
                {
                    conditionUnknown = true;
                }
                else
                {
                    condHit = ConditionEvaluator.Evaluate(trigger.Condition, Read);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ObjectDisposedException)
            {
                // What the evaluation can throw: a null child in a compound condition
                // (ArgumentNullException from the evaluator), a dataref name the subscription
                // table refuses (ArgumentException), the backend gone or a disposed
                // subscription. The condition stays false — fail-closed, like a malformed leaf —
                // but says so once per definition (issue #228: the bare catch made a broken
                // condition "never fires" for the whole session without a line in the log).
                condHit = false;
                NoteConditionFault(definition, ex);
            }
        }

        var combined = CombineSignal(textHit, condHit, conditionUnknown, trigger.Logic.Equals("all", StringComparison.OrdinalIgnoreCase));
        if (combined is not { } signal)
        {
            return null;
        }

        // The takeoff window (issue #187): "after V1, below 400 ft AAL" is two live figures the
        // dataref language cannot compare — judged from the engine's snapshot.
        if (signal && trigger.Window is { } window && !WindowOpen(window, _flight.Snapshot().Data))
        {
            signal = false;
        }

        // Corroborate lights must be signals that actually illuminate on the fault (master
        // lights, engine fault lights). ECAM page-button lights do NOT — they light on
        // manual page selection only, which blinded the monitor to a live GEN fault on
        // 2026-08-23 (issue #103); those were removed from the shipped definitions.
        if (signal && !string.IsNullOrWhiteSpace(trigger.Corroborate) && Read(trigger.Corroborate) <= 0.5)
        {
            signal = false;
            corroborateSuppressed = true;
        }

        return signal;
    }

    /// <summary>The trigger's two halves as one signal, pure. With the condition readable it is
    /// the authored logic ("all" = both, otherwise either; a missing half leaves the other).
    /// With the condition unknown (issue #240) the E/WD text decides only where the logic lets
    /// it decide alone: a text hit under "any" is a hit, a text miss under "all" is a miss —
    /// everything else is unknown (null), which is neither a rising edge nor a clearing.</summary>
    public static bool? CombineSignal(bool? textHit, bool? conditionHit, bool conditionUnknown, bool all)
    {
        if (conditionUnknown)
        {
            return textHit switch
            {
                true when !all => true,
                false when all => false,
                _ => null,
            };
        }

        if (textHit is not null && conditionHit is not null)
        {
            return all ? textHit.Value && conditionHit.Value : textHit.Value || conditionHit.Value;
        }

        return textHit ?? conditionHit ?? false;
    }

    /// <summary>The trigger window (issue #187), pure: after V1 = IAS at or above the FMS V1
    /// (entered) or already airborne; below the AGL ceiling (the ground counts). No snapshot =
    /// closed (fail-closed, like an unreadable condition).</summary>
    public static bool WindowOpen(TriggerWindow window, FlightDataSnapshot? data)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (data is not { IsValid: true })
        {
            return false;
        }

        if (window.AfterV1 && data.OnGround && (data.V1Kt <= 0 || data.IndicatedAirspeedKt < data.V1Kt))
        {
            return false;
        }

        if (window.MaxAglFt is { } ceiling && !data.OnGround && data.AltitudeAglFt >= ceiling)
        {
            return false;
        }

        return true;
    }

    /// <summary>A sequenced drill arms only while its feature switch is on (issue #187).</summary>
    private bool SequencerEnabled(AbnormalDefinition definition)
        => !definition.IsSequenced
            || (definition.Sequencer!.Equals("efato", StringComparison.OrdinalIgnoreCase) ? Options.EfatoEnabled : true);

    /// <summary>Titles of the ECAM procedures (not drills) currently latched as detected — the
    /// rejected-takeoff offer reads them (issue #187).</summary>
    public IReadOnlyList<string> ActiveAbnormalTitles
    {
        get
        {
            lock (_lock)
            {
                return [.. _definitions.Where(d => !d.IsDrill && _states.TryGetValue(d.Id, out var s) && s.Fired).Select(d => d.Title)];
            }
        }
    }

    /// <summary>Runs an ECAM procedure by id outside its own trigger (issue #187: the EFATO
    /// drill hands over to ENG 1/2 FAIL at 400 ft, whose own phases exclude the takeoff). The
    /// definition is latched as detected so its clearedWhen rule ends it as usual; false when
    /// the id is unknown, a drill, or already running.</summary>
    public bool TryRunProcedure(string id, string origin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        AbnormalDefinition? definition;
        TriggerState handedOver;
        lock (_lock)
        {
            definition = _definitions.FirstOrDefault(d => !d.IsDrill && d.Enabled && d.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (definition is null || !_states.TryGetValue(definition.Id, out var state) || state.Fired)
            {
                return false;
            }

            state.Fired = true;
            state.RisingSinceUtc = null;
            handedOver = state;
        }

        _eventLog.Record("abnormal.handoff", new { id = definition.Id, origin });
        _logger.LogInformation("ECAM procedure {Id} started by {Origin}", definition.Id, origin);
        Fire(definition, handedOver);
        return true;
    }

    /// <summary>An empty phase list means "every phase of a flight" — never Unknown, which is
    /// the engine's "no flight yet" state (issue #114): 24 of the 31 shipped definitions are
    /// unrestricted, and every one of them was armed at app start. Nor ColdAndDark (issue
    /// #116): an unpowered aircraft has no ECAM to read, yet its datarefs look faulty —
    /// fly-by-wire not in normal law, dead generators, unaligned IRs — and the FO opened the
    /// "F/CTL ALTN LAW" dialogue five seconds into every cold-and-dark session on 2026-08-29.
    /// An author who really wants a cold-and-dark abnormal lists the phase explicitly.</summary>
    /// <summary>The fault's name as it is SAID: the announce line without its "ECAM," lead
    /// and its full stop ("ECAM, hydraulic, blue reservoir low level." → "hydraulic, blue
    /// reservoir low level"). The title is the ECAM's own shorthand ("HYD B RSVR LO LVL") and
    /// was read out as written until 2026-11-14; it is the fallback only when a definition
    /// has no announce line.</summary>
    internal static string SpokenFaultName(string title, string? announce)
    {
        var name = (announce ?? "").Trim().TrimEnd('.', '!').Trim();
        if (name.StartsWith("ECAM", StringComparison.OrdinalIgnoreCase))
        {
            name = name[4..].TrimStart(',', ' ');
        }

        return name.Length > 0 ? name : title;
    }

    private static bool PhaseArmed(AbnormalDefinition definition, FlightPhase phase)
        => definition.Phases.Count == 0
            ? phase is not (FlightPhase.Unknown or FlightPhase.ColdAndDark)
            : definition.Phases.Any(p => p.Equals(phase.ToString(), StringComparison.OrdinalIgnoreCase));

    /// <summary>One Information line per cold-and-dark episode for an unrestricted definition
    /// whose raw trigger is firing while held (issue #116) — the same diagnosability rule as
    /// the corroborate suppression line (#103): a silent hold is indistinguishable from a
    /// broken monitor in the log.</summary>
    private void NoteHeldUnpowered(AbnormalDefinition definition, TriggerState state, FlightPhase phase, string ewdText)
    {
        if (phase != FlightPhase.ColdAndDark || definition.Phases.Count > 0)
        {
            state.HeldUnpoweredLogged = false;
            return;
        }

        if (state.HeldUnpoweredLogged || EvaluateTrigger(definition, ewdText, out _) != true)
        {
            return;
        }

        state.HeldUnpoweredLogged = true;
        _logger.LogInformation(
            "Abnormal {Id} trigger is firing but the aircraft is unpowered (ColdAndDark) — held, no ECAM to read",
            definition.Id);
    }

    private string ReadEwdText()
    {
        _ewdText ??= _dataRefs.Subscribe(ProsimDataRefNames.FwcContentLeft);
        if (_ewdText.RawValue is null)
        {
            // Nothing pushed yet (ProSim not connected) — say nothing until we actually
            // know. The pre-#103 version stamped its warn-once verdict one second after
            // app start, before the connection existed, and never re-checked.
            return "";
        }

        var text = _ewdText.Value;
        if (text.Length == 0)
        {
            if (!_ewdWarned)
            {
                _ewdWarned = true;
                _logger.LogInformation(
                    "E/WD text dataref returned no content — using dataref-condition triggers only");
            }
        }
        else if (!_ewdLive)
        {
            _ewdLive = true;
            _ewdWarned = false;
            _logger.LogInformation("E/WD text channel is live — text triggers active");
        }

        return text;
    }

    private double Read(string dataref) => Subscription(dataref).GetValue(0.0);

    /// <summary>One Warning per definition for a trigger condition that throws when read
    /// (issue #228) — the 2 Hz tick would otherwise write the same line 7 200 times an hour.
    /// The set clears on <see cref="Load"/>, so a corrected abnormal file that still fails
    /// is reported again.</summary>
    private void NoteConditionFault(AbnormalDefinition definition, Exception ex)
    {
        lock (_lock)
        {
            if (!_conditionFaultLogged.Add(definition.Id))
            {
                return;
            }
        }

        _logger.LogWarning(ex,
            "Abnormal {Id} condition cannot be evaluated — treated as not met until the abnormals reload: {Condition}",
            definition.Id, DescribeCondition(definition.Trigger!.Condition!));
    }

    /// <summary>The condition as the author would recognise it in the JSON: a leaf as
    /// "dataref op value", a compound as its logic over its children (a null child, the
    /// evaluator's own fault, shows as "null").</summary>
    private static string DescribeCondition(VerifyCondition condition)
    {
        if (condition.IsCompound)
        {
            var logic = (condition.Logic ?? ConditionLogic.And).ToString().ToUpperInvariant();
            return "(" + string.Join($" {logic} ", condition.Conditions!.Select(c => c is null ? "null" : DescribeCondition(c))) + ")";
        }

        var value = condition.Op switch
        {
            ComparisonOp.Between => $"{condition.Low?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-inf"}..{condition.High?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "+inf"}",
            ComparisonOp.OneOf => "[" + string.Join(", ", condition.Values?.Select(v => v.ToString(System.Globalization.CultureInfo.InvariantCulture)) ?? []) + "]",
            _ => (condition.Value ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        return $"{condition.Dataref ?? "?"} {condition.Op?.ToString() ?? "?"} {value}";
    }

    private IDataRefSubscription Subscription(string dataref)
    {
        if (!_reads.TryGetValue(dataref, out var read))
        {
            // Escape hatch (#83): trigger/verify/corroborate dataref names come from the
            // user-editable abnormal JSON files — they only exist at runtime.
            read = _dataRefs.SubscribeDynamic(dataref, DataRefTier.Normal);
            _reads[dataref] = read;
        }

        return read;
    }

    private void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
        {
            return;
        }

        try
        {
            ProcessTick(DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failure monitor tick failed");
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
        }
    }

    private sealed class TriggerState
    {
        public bool Fired { get; set; }
        public DateTimeOffset? RisingSinceUtc { get; set; }

        /// <summary>One suppression log line per corroborate episode (issue #103).</summary>
        public bool SuppressionLogged { get; set; }

        /// <summary>One "held, unpowered" line per cold-and-dark episode (issue #116).</summary>
        public bool HeldUnpoweredLogged { get; set; }

        /// <summary>One "held, de-icing in progress" line per treatment (issue #123).</summary>
        public bool HeldDeiceLogged { get; set; }

        /// <summary>Since when the trigger condition has had no value to judge (issue #240).</summary>
        public DateTimeOffset? UndeliveredSinceUtc { get; set; }

        /// <summary>One "not judged, no value delivered" line per episode (issue #240).</summary>
        public bool UndeliveredLogged { get; set; }

        /// <summary>The announcement of the current detection, until the failure clears.</summary>
        public AnnouncementLatch? Announcement { get; set; }
    }
}

/// <summary>
/// Whether a detection's announcement has begun (issue #240) — decided once, between the two
/// threads that ask: the arbiter, when it takes the announcement off its queue
/// (<see cref="TryBegin"/> is the request's validity re-check, the last gate before playback),
/// and the monitor's tick, when the failure clears (<see cref="TryRetract"/>). Whoever comes
/// first wins: begun, the announcement is spoken and the detection stands; retracted, it is
/// dropped and the detection is taken back. Lock-free on purpose — the arbiter may ask under
/// its own lock while the monitor enqueues under its own.
/// </summary>
public sealed class AnnouncementLatch
{
    private const int Waiting = 0;
    private const int Begun = 1;
    private const int Retracted = 2;

    private int _state;

    /// <summary>The arbiter is about to speak it: false when it was retracted first. A second
    /// ask (re-admission after a deferral, a restart after a pre-emption) answers the same.</summary>
    public bool TryBegin() => Interlocked.CompareExchange(ref _state, Begun, Waiting) != Retracted;

    /// <summary>The failure went away: true when the announcement had not begun — it never will.</summary>
    public bool TryRetract() => Interlocked.CompareExchange(ref _state, Retracted, Waiting) == Waiting;
}

/// <summary>The loaded memory drills as (title, voice triggers) — the Voice Reference
/// drawer (issue #136) lists each drill under its own name instead of a flat trigger soup.
/// A seam so the drawer's composer is testable without a live failure monitor.</summary>
public interface IDrillSource
{
    IReadOnlyList<(string Title, IReadOnlyList<string> Triggers)> Drills { get; }
}
