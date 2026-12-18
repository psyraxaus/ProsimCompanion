using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Speech.Arbiter;
using ProsimCompanion.Speech.Playback;
using ProsimCompanion.Speech.Recognition;

namespace ProsimCompanion.Speech.Cabin;

/// <summary>
/// Cabin-crew simulation shell: 1 Hz tick over <see cref="CabinCrewCore"/>, then the
/// interphone flow — ring the ding-dong, publish "cabin calling" (the real ACP CAB-CALL light
/// I_ASP_CAB_CALL is read-only in the SDK, so the web banner is the flash substitute), wait for
/// a CAB receive latch on ANY of the three audio panels (the predecessor only watched the
/// captain's) or the grace, then speak the purser report with an optional FO acknowledgement.
/// Reports are tagged cabin.* so the sterile rule exempts them. Detect-and-report only, with
/// ONE opt-in exception: the auto-answer (issue #11, <see cref="CabinAutoAnswer"/>) selects
/// CAB reception on the FO's audio panel after a delay so the report proceeds without the
/// pilot touching the ACP, and deselects it again once the report is done.
/// <para>
/// The cabin-secure wait (issue #134) is scaled by the passengers on board: GSX's boarded
/// count when it has one, else the OFP figure, else 0 (minimum wait only). The arm/report
/// pair is published on <see cref="SpeechStatusStore"/> so the Flight Status page shows
/// "securing" and the purser answers a hail with "still securing" meanwhile.
/// </para>
/// <para>
/// The purser cruise query (2026-10-09) rides the same tick: once per flight in the cruise,
/// after the core's jittered delay, the chime-and-CAB flow runs and then
/// <see cref="CabinCruiseQueryDialogue"/> borrows the mic for the captain's reply. A mic that
/// is busy (hail, tech log, ECAM) hands the latch back for a retry a minute later.
/// </para>
/// <para>
/// The core's once-per-flight latches are the <c>cabin</c> part of the flight-state
/// snapshot (issue #167): after a restart the cabin does not report secure a second time
/// and the purser's pending cruise call survives.
/// </para>
/// <para>
/// "Cabin's empty, captain." (ADR-0019 §2, issue #214): the purser's one call at the end of
/// the arrival, when GSX deboarding completes — the Turnaround step of the leg boundary made
/// audible. Low priority through the same call flow; once per leg (re-armed when the next leg
/// begins, or by a take-off for a leg flown on an MCDU plan alone).
/// </para>
/// </summary>
public sealed class CabinCrewService : Core.Hosting.IStartupModule, IDisposable, IFlightStatePart
{
    public const string CabinEmptyLine = "Cabin's empty, captain.";
    public const string CabinEmptyTag = "cabin.empty";
    private static readonly TimeSpan CabinEmptyRetry = TimeSpan.FromSeconds(30);
    private const int CabinEmptyAttempts = 3;

    private readonly IProsimDataRefs _dataRefs;
    private readonly IFlightDataSource _flightData;
    private readonly IFlightPhaseSource _flight;
    private readonly IGroundFactsSource _groundFacts;
    private readonly ISpeechArbiter _arbiter;
    private readonly ISpeechPlayback _playback;
    private readonly IOptionsMonitor<CabinOptions> _options;
    private readonly JsonlEventLog _eventLog;
    private readonly SpeechStatusStore _store;
    private readonly GsxDiagnosticsStore _gsx;
    private readonly OfpStore _ofp;
    private readonly ILogger<CabinCrewService> _logger;
    private readonly GroundOpsSignals? _signals;
    private readonly IOptionsMonitor<SpeechOptions>? _speechOptions;
    private readonly IMicOwnership? _mic;
    private readonly CabinCruiseQueryDialogue? _cruiseQuery;
    private readonly ILegBoundaryEvents? _legBoundary;
    private readonly CabinCrewCore _core = new();
    private readonly CancellationTokenSource _shutdown = new();
    private int _cabinEmptyReported;
    private int _boardingCompleted;

    private IDataRefSubscription<bool>? _doorLF;
    private IDataRefSubscription<bool>? _doorLA;
    private IDataRefSubscription<bool>? _doorRF;
    private IDataRefSubscription<bool>? _doorRA;
    private IDataRefSubscription<int>? _signs;
    private IDataRefSubscription<int>[] _cabLatches = [];
    private IDataRefSubscription[] _reads = [];
    private Timer? _timer;
    private volatile bool _busy;

    // After the end of the duty day the cabin does not call (2026-12-12). Optional: tests without it.
    private readonly Core.Day.AfterDutyQuiet? _afterDuty;
    private readonly ICabinChime? _cabinChime;

    public CabinCrewService(
        IProsimDataRefs dataRefs,
        IFlightDataSource flightData,
        IFlightPhaseSource flight,
        IGroundFactsSource groundFacts,
        ISpeechArbiter arbiter,
        ISpeechPlayback playback,
        IOptionsMonitor<CabinOptions> options,
        JsonlEventLog eventLog,
        SpeechStatusStore store,
        GsxDiagnosticsStore gsx,
        OfpStore ofp,
        ILogger<CabinCrewService> logger,
        GroundOpsSignals? signals = null,
        IOptionsMonitor<SpeechOptions>? speechOptions = null,
        IMicOwnership? mic = null,
        CabinCruiseQueryDialogue? cruiseQuery = null,
        ILegBoundaryEvents? legBoundary = null,
        IOptionsMonitor<GsxOptions>? gsxOptions = null,
        SayIntentions.HoldSignal? hold = null,
        Core.Day.AfterDutyQuiet? afterDuty = null,
        ICabinChime? cabinChime = null)
    {
        _afterDuty = afterDuty;
        _cabinChime = cabinChime;
        _gsxOptions = gsxOptions;
        _hold = hold;
        ArgumentNullException.ThrowIfNull(dataRefs);
        ArgumentNullException.ThrowIfNull(flightData);
        ArgumentNullException.ThrowIfNull(flight);
        ArgumentNullException.ThrowIfNull(groundFacts);
        ArgumentNullException.ThrowIfNull(arbiter);
        ArgumentNullException.ThrowIfNull(playback);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(gsx);
        ArgumentNullException.ThrowIfNull(ofp);
        ArgumentNullException.ThrowIfNull(logger);

        _dataRefs = dataRefs;
        _flightData = flightData;
        _flight = flight;
        _groundFacts = groundFacts;
        _arbiter = arbiter;
        _playback = playback;
        _options = options;
        _eventLog = eventLog;
        _store = store;
        _gsx = gsx;
        _ofp = ofp;
        _logger = logger;
        _signals = signals;
        _speechOptions = speechOptions;
        _mic = mic;
        _cruiseQuery = cruiseQuery;
        _legBoundary = legBoundary;
    }

    private readonly SayIntentions.HoldSignal? _hold;

    /// <summary>A hold clearance, or the clearance to leave the hold, from the FO's radio
    /// work: after the hold the "ready for landing" report comes again. Internal for tests.</summary>
    internal void OnHoldHeard(SayIntentions.HoldClearanceKind kind)
    {
        var before = _core.Capture();
        var rearmed = false;
        if (kind == SayIntentions.HoldClearanceKind.Enter)
        {
            _core.OnHoldEntered();
        }
        else if (kind == SayIntentions.HoldClearanceKind.Leave)
        {
            rearmed = _core.OnHoldLeft();
        }

        if (before == _core.Capture())
        {
            return;
        }

        _eventLog.Record("cabin.hold", new
        {
            state = kind == SayIntentions.HoldClearanceKind.Enter ? "entered" : "left",
            readyRearmed = rearmed,
        });
        Changed?.Invoke();
    }

    public void Start()
    {
        Attach();
        _timer = new Timer(_ => Tick(), null, 1000, 1000);
    }

    /// <summary>The subscriptions and the phase hook without the timer — the seam the tests
    /// drive <see cref="Tick"/> through. The beacon is not among the reads: it is the
    /// engine's committed ground fact (C4, 2026-10-19), not a subscription of this module's.</summary>
    internal void Attach()
    {
        _doorLF = _dataRefs.Subscribe(ProsimDataRefNames.Door1L);
        _doorLA = _dataRefs.Subscribe(ProsimDataRefNames.Door4L);
        _doorRF = _dataRefs.Subscribe(ProsimDataRefNames.Door1R);
        _doorRA = _dataRefs.Subscribe(ProsimDataRefNames.Door4R);
        _signs = _dataRefs.Subscribe(ProsimDataRefNames.OhSigns);
        _cabLatches =
        [
            _dataRefs.Subscribe(ProsimDataRefNames.Acp1CabLatch),
            _dataRefs.Subscribe(ProsimDataRefNames.Acp2CabLatch),
            _dataRefs.Subscribe(ProsimDataRefNames.Acp3CabLatch),
        ];
        _reads = [_doorLF, _doorLA, _doorRF, _doorRA, _signs, .. _cabLatches];

        _flight.PhaseChanged += OnPhaseChanged;
        if (_signals is not null)
        {
            _signals.ArrivalCompleted += OnArrivalCompleted;
            _signals.BoardingCompleted += OnBoardingCompleted;
            _signals.FlightCycleReset += OnFlightCycleReset;
        }

        if (_legBoundary is not null)
        {
            _legBoundary.LegBegan += OnLegBegan;
        }

        if (_hold is not null)
        {
            _hold.Heard += OnHoldHeard;
        }
    }

    public void Dispose()
    {
        _flight.PhaseChanged -= OnPhaseChanged;
        if (_signals is not null)
        {
            _signals.ArrivalCompleted -= OnArrivalCompleted;
            _signals.BoardingCompleted -= OnBoardingCompleted;
            _signals.FlightCycleReset -= OnFlightCycleReset;
        }

        if (_legBoundary is not null)
        {
            _legBoundary.LegBegan -= OnLegBegan;
        }

        if (_hold is not null)
        {
            _hold.Heard -= OnHoldHeard;
        }

        _timer?.Dispose();
        _shutdown.Cancel();
        foreach (var read in _reads)
        {
            read.Dispose();
        }
    }

    private void OnPhaseChanged(object? sender, FlightPhaseChangedEventArgs e)
    {
        var before = _core.Capture();
        _core.OnPhaseChanged(e.Previous, e.Current);
        // The core's re-arm (cold-and-dark / turnaround Preflight) is the same edge that
        // clears the published state — a stale "secure" must not carry into the next leg.
        if (_core.SecureDueAtUtc is null && _core.SecureDelaySeconds == 0)
        {
            SetSecureState(CabinSecureState.None);
        }

        if (before != _core.Capture())
        {
            Changed?.Invoke();
        }

        if (e.Current.IsAirborne())
        {
            // A leg flown on an MCDU plan alone never fires the leg-began edge: the take-off
            // re-arms the arrival's one "cabin's empty" instead.
            Interlocked.Exchange(ref _cabinEmptyReported, 0);
        }
    }

    // ---- "cabin's empty" at deboarding complete (ADR-0019 §2, issue #214) ---------------------

    private void OnLegBegan(object? sender, LegBeganEventArgs e) => Interlocked.Exchange(ref _cabinEmptyReported, 0);

    // Boarding complete is a fact of this leg (owner request 2026-11-07, plan V3): set by the GSX
    // edge, cleared with the cycle; the report itself waits for the doors in the tick.
    private void OnBoardingCompleted() => Interlocked.Exchange(ref _boardingCompleted, 1);

    private void OnFlightCycleReset(FlightCycleResetKind _) => Interlocked.Exchange(ref _boardingCompleted, 0);

    // The ground-voices master (gsx.groundVoicesEnabled, 2026-11-14) covers the purser's two
    // ground-service reports — boarding complete and the empty cabin; absent (tests) = on.
    private readonly IOptionsMonitor<GsxOptions>? _gsxOptions;

    private bool GroundVoicesOn => _gsxOptions?.CurrentValue.GroundVoicesEnabled != false;

    private void OnArrivalCompleted()
    {
        var cabin = _options.CurrentValue;
        if (!cabin.Enabled || !cabin.CabinEmptyReport || !GroundVoicesOn || _reads.Length == 0)
        {
            return;
        }

        // The relay's DeboardingCompleted is not once-per-cycle (Completed, then Callable
        // again): the latch makes it one call per leg.
        if (Interlocked.Exchange(ref _cabinEmptyReported, 1) == 1)
        {
            return;
        }

        _eventLog.Record("cabin.empty", new { phase = _flight.CurrentPhase.ToString() });
        _logger.LogInformation("Deboarding complete — the purser reports the cabin empty");
        _ = ReportCabinEmptyAsync();
    }

    /// <summary>The call through the normal flow at Low priority; a cabin already on a call
    /// (the hail reply, a turbulence line) gets a few retries rather than losing the report.</summary>
    private async Task ReportCabinEmptyAsync()
    {
        try
        {
            for (var attempt = 1; attempt <= CabinEmptyAttempts; attempt++)
            {
                if (await AnnounceAsync(CabinEmptyTag, CabinEmptyLine, foAckText: null, ttl: TimeSpan.FromMinutes(2), priority: SpeechPriority.Low).ConfigureAwait(false))
                {
                    return;
                }

                await Task.Delay(CabinEmptyRetry, _shutdown.Token).ConfigureAwait(false);
            }

            _logger.LogInformation("Purser 'cabin's empty' dropped — the cabin was on another call for {Attempts} tries", CabinEmptyAttempts);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Purser 'cabin's empty' failed");
        }
    }

    // ---- flight-state snapshot part (#167) ----------------------------------------------------

    public string Key => "cabin";

    public int RestoreOrder => 60;

    public event Action? Changed;

    public JsonNode? Capture()
    {
        var state = _core.Capture();
        return state == CabinCrewCore.LatchState.Empty ? null : JsonSerializer.SerializeToNode(state, FlightStateSnapshotStore.JsonOptions);
    }

    public void Restore(JsonNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var state = node.Deserialize<CabinCrewCore.LatchState>(FlightStateSnapshotStore.JsonOptions);
        if (state is null)
        {
            return;
        }

        _core.Restore(state);
        if (state.SecureDone)
        {
            SetSecureState(CabinSecureState.Secure);
        }
        else if (state.SecureArmed)
        {
            SetSecureState(CabinSecureState.Securing);
        }

        _logger.LogInformation(
            "Cabin latches restored from the flight-state snapshot: secure {Secure}, ready {Ready}, boarding roll {Boarding}, cruise query {Cruise}",
            state.SecureDone ? "reported" : state.SecureArmed ? "armed" : "pending",
            state.ReadyDone ? "reported" : "pending",
            state.BoardingRolled ? "used" : "pending",
            state.CruiseQueryDone ? "done" : state.CruiseQueryArmed ? "armed" : "pending");
    }

    /// <summary>Passengers on board for the cabin-secure wait: GSX's boarded count (the truth
    /// once boarding ran), else the OFP figure (no GSX, or GSX never counted), else 0.</summary>
    private int PaxOnBoard()
    {
        if (_gsx.Snapshot().BoardingCounters?.PaxBoarded is > 0 and var boarded)
        {
            return boarded;
        }

        return _ofp.Current?.PaxCount is > 0 and var planned ? planned : 0;
    }

    /// <summary>One 1 Hz evaluation; the timer calls this, the tests call it directly.</summary>
    internal void Tick()
    {
        try
        {
            var options = _options.CurrentValue;
            // Flight-live gate (issue #114): ProSim pushes plausible data with no MSFS session.
            if (!options.Enabled || _busy || _reads.Length == 0 || !_flight.IsLive)
            {
                return;
            }

            // Stale subscriptions mean ProSim is gone — a disconnected sim must never trigger
            // a report off held-over values. (The beacon needs no liveness probe of its own
            // any more: the committed fact only ever changes on a live, classified sample,
            // and the live gate above already proves the engine has committed one.)
            if (_reads.Any(r => r.IsStale))
            {
                return;
            }

            // End of duty: no cabin call until another flight plan or a new duty day
            // (LGTS 2026-12-11, 06:25:39Z: the delay call 3 minutes after day.ended).
            var afterDuty = _afterDuty?.IsQuiet == true;
            if (afterDuty)
            {
                return;
            }

            var gsx = _gsx.Snapshot();
            var boarding = gsx.Services.FirstOrDefault(s => string.Equals(s.Id, GsxServiceIds.Boarding, StringComparison.OrdinalIgnoreCase));
            var flightData = _flightData.Sample();
            var sample = new CabinTickSample(
                _flight.CurrentPhase,
                DoorsClosed: !_doorLF!.Value && !_doorLA!.Value
                    && !_doorRF!.Value && !_doorRA!.Value,
                // The engine's committed beacon — one definition of "on" for the whole app
                // (this module's old "== 1" and the others' "!= 0" read the same 0/1 switch).
                BeaconOn: _groundFacts.Facts.BeaconOn,
                SeatbeltSignsMode: _signs!.Value,
                AltitudeFt: flightData.SpokenAltitudeFt,
                VerticalSpeedFpm: flightData.VerticalSpeedFpm,
                HasBeenAirborne: _flight.Snapshot().HasBeenAirborneThisSession,
                PaxOnBoard: PaxOnBoard(),
                NowUtc: DateTimeOffset.UtcNow,
                VoicePaused: _store.Snapshot().ListeningPaused,
                BoardingCompleted: Volatile.Read(ref _boardingCompleted) == 1,
                BoardingActive: string.Equals(boarding?.MappedState, "Active", StringComparison.OrdinalIgnoreCase),
                PaxBoarded: gsx.BoardingCounters?.PaxBoarded ?? 0,
                // GSX's own target, else the plan's figure.
                PaxTarget: gsx.BoardingCounters?.PaxTarget is > 0 and var target ? target : _ofp.Current?.PaxCount ?? 0,
                OfpLoaded: _ofp.Current is not null,
                AfterDuty: afterDuty);

            var before = _core.Capture();
            var action = _core.Evaluate(sample, options, () => Random.Shared.NextDouble());
            if (before != _core.Capture())
            {
                Changed?.Invoke();
            }

            if (action == CabinAction.None)
            {
                return;
            }

            if (action == CabinAction.CruiseQuery)
            {
                if (_cruiseQuery is null)
                {
                    // No dialogue in this build (the mic seam is absent) — the latch stays
                    // spent; a call nobody can answer is worse than none.
                    return;
                }

                _busy = true;
                _ = RunCruiseQueryAsync();
                return;
            }

            if (action == CabinAction.SecureArmed)
            {
                // Not a report — nothing plays. The pill and the hail reply switch to
                // "securing"; the event carries the draw so a flight probe can check the
                // report waited at least this long (issue #134).
                _logger.LogInformation(
                    "Cabin securing: report in {DelaySeconds} s ({Pax} pax on board)",
                    _core.SecureDelaySeconds, sample.PaxOnBoard);
                _eventLog.Record("cabin.secure-armed", new
                {
                    delaySeconds = _core.SecureDelaySeconds,
                    pax = sample.PaxOnBoard,
                    dueUtc = _core.SecureDueAtUtc,
                });
                SetSecureState(CabinSecureState.Securing);
                return;
            }

            if (action == CabinAction.SecureReport)
            {
                SetSecureState(CabinSecureState.Secure);
                _signals?.RaiseCabinSecured(); // the outbound "cabin secure" (#151)
            }

            // Judged and latched by the core as usual, so it is not re-offered every tick.
            if (action == CabinAction.BoardingCompleteReport && !GroundVoicesOn)
            {
                _logger.LogDebug("Boarding-complete report not spoken — ground service voices are off (gsx.groundVoicesEnabled)");
                return;
            }

            _busy = true;
            _ = action switch
            {
                CabinAction.SecureReport => RunReportAsync(
                    "cabin.secure", options.CabinSecureText,
                    options.FoAcknowledge ? options.CabinSecureAckText : null),
                CabinAction.ReadyReport => RunReportAsync(
                    "cabin.ready", options.CabinReadyText,
                    options.FoAcknowledge ? options.CabinReadyAckText : null),
                CabinAction.BoardingDelay => RunReportAsync(
                    "cabin.boarding",
                    Crew.SpokenTemplate.FillOrDrop(
                        options.BoardingDelayText, "{n}",
                        sample.PaxTarget > sample.PaxBoarded ? (sample.PaxTarget - sample.PaxBoarded).ToString(System.Globalization.CultureInfo.InvariantCulture) : null),
                    foAckText: null,
                    ttl: TimeSpan.FromSeconds(30)),
                CabinAction.BoardingCompleteReport => RunReportAsync(
                    "cabin.boarding-complete",
                    Crew.SpokenTemplate.FillOrDrop(options.BoardingCompleteText, "{pax}", sample.PaxOnBoard > 0 ? sample.PaxOnBoard.ToString(System.Globalization.CultureInfo.InvariantCulture) : null),
                    options.FoAcknowledge ? options.BoardingCompleteAckText : null),
                _ => Task.CompletedTask,
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Cabin tick failed");
        }
    }

    /// <summary>A purser line from another module (the turbulence reactions, issue #186) through
    /// this module's call flow — chime, CAB latch or grace, purser voice, optional FO
    /// acknowledgement. False when a call is already in progress (the caller retries later);
    /// the cabin never talks over itself.</summary>
    public async Task<bool> AnnounceAsync(string tag, string purserText, string? foAckText = null, TimeSpan? ttl = null, SpeechPriority priority = SpeechPriority.Normal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        ArgumentException.ThrowIfNullOrWhiteSpace(purserText);
        if (_busy || _reads.Length == 0)
        {
            return false;
        }

        _busy = true;
        await RunReportAsync(tag, purserText, foAckText, ttl, priority).ConfigureAwait(false);
        return true;
    }

    private async Task RunReportAsync(string tag, string purserText, string? foAckText, TimeSpan? ttl = null, SpeechPriority priority = SpeechPriority.Normal)
    {
        var options = _options.CurrentValue;
        // The window is judged at the moment of the call, never re-judged mid-wait: a call
        // placed in taxi-out is answered even if the roll starts during the delay.
        var plan = CabinAutoAnswer.Plan(
            _flight.CurrentPhase, options,
            _speechOptions is not null && PilotSeatMap.HumanIsRightSeat(_speechOptions.CurrentValue));
        var answered = false;
        try
        {
            SetCalling(true);
            _eventLog.Record("cabin.calling", new { report = tag, autoAnswer = plan?.Gate.ToString() });
            answered = await RingAndWaitAsync(options, plan).ConfigureAwait(false);

            // Awaited to the terminal outcome so the FO acknowledgement can never overtake
            // the report it acknowledges. The report is the purser speaking; the ack below
            // stays role-less (that's the FO). An auto-answered call always gets the FO's
            // acknowledgement: the FO took the call, so the FO closes it.
            await _arbiter.EnqueueAsync(new SpeechRequest(
                purserText, priority, Ttl: ttl, Tag: tag,
                Role: SpeechRole.Purser)).ConfigureAwait(false);
            var ack = foAckText ?? (answered ? AckTextFor(tag, options) : null);
            if (!string.IsNullOrWhiteSpace(ack))
            {
                await _arbiter.EnqueueAsync(new SpeechRequest(
                    ack, SpeechPriority.Normal, Tag: tag + ".ack")).ConfigureAwait(false);
            }

            _eventLog.Record("cabin.report", new { report = tag, text = purserText });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Cabin report {Tag} failed", tag);
        }
        finally
        {
            SetCalling(false);
            if (answered && plan is not null)
            {
                await ReleaseAnswerAsync(plan).ConfigureAwait(false);
            }

            _busy = false;
        }
    }

    /// <summary>The FO acknowledgement for a report whose call-site passed none (the
    /// FoAcknowledge option is off): used only when the FO answered the call itself.</summary>
    private static string? AckTextFor(string tag, CabinOptions options) => tag switch
    {
        "cabin.secure" => options.CabinSecureAckText,
        "cabin.ready" => options.CabinReadyAckText,
        "cabin.boarding-complete" => options.BoardingCompleteAckText,
        _ => null,
    };

    private async Task RunCruiseQueryAsync()
    {
        try
        {
            var result = await _cruiseQuery!.RunAsync(async _ =>
            {
                SetCalling(true);
                _eventLog.Record("cabin.calling", new { report = CabinCruiseQueryDialogue.Tag });
                // The cruise query is the purser's own call in the cruise: never auto-answered
                // (#11 answers only the secure/ready calls on the ground and on approach).
                await RingAndWaitAsync(_options.CurrentValue, plan: null).ConfigureAwait(false);
            }, _shutdown.Token).ConfigureAwait(false);

            if (result.Outcome == CruiseQueryOutcome.MicBusy)
            {
                _core.ReopenCruiseQuery(DateTimeOffset.UtcNow);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Purser cruise query failed");
        }
        finally
        {
            SetCalling(false);
            _busy = false;
        }
    }

    /// <summary>Rings the interphone chime, then waits (per config) for a CAB receive channel
    /// — a pilot selecting CAB, or, with a plan, the FO's own answer after the delay. The
    /// chime rings even if CAB is never selected — a report is never lost. Returns true when
    /// the FO's answer write went out (and must be released after the report).</summary>
    private async Task<bool> RingAndWaitAsync(CabinOptions options, CabinAutoAnswerPlan? plan)
    {
        if (options.Chime)
        {
            try
            {
                // Through the one cabin-chime seam: the synthesized chime, or ProSim's own.
                if (_cabinChime is not null)
                {
                    await _cabinChime.RingAsync("cabin call", _shutdown.Token).ConfigureAwait(false);
                }
                else
                {
                    await _playback.PlayChimeAsync("cabin", _shutdown.Token, "cabin call").ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Cabin chime failed");
            }
        }

        var now = Environment.TickCount64;
        var graceDeadline = options.RequireCabChannel
            ? now + Math.Max(0, options.CabChannelGraceSeconds) * 1000L
            : now;
        var answerDueAt = plan is null ? (long?)null : now + plan.DelayMs;
        // With a plan the wait outlives the grace when needed: the answer must get its echo
        // window even when CAB is not required at all (then the report simply follows the
        // answer, as a pilot's own CAB press would be followed by the purser speaking).
        var deadline = answerDueAt is { } due ? Math.Max(graceDeadline, due + CabinAutoAnswer.EchoTimeoutMs) : graceDeadline;
        var answered = false;

        while (true)
        {
            // The latch descriptors fall back to 1 (unmuted / fail-audible, #83), so "no data
            // yet" is decided on the liveness probe (RawValue) — a dead subscription must wait
            // out the grace exactly as the old fallback-0 read did.
            var cabSelected = _cabLatches.Any(latch => latch.RawValue is not null && latch.Value == 1);
            // A pilot answer during the delay cancels the plan: the FO never writes over the
            // pilot's own selection (verdict pilot-answered).
            if (cabSelected && plan is not null && !answered)
            {
                RecordAutoAnswer(plan, "pilot-answered");
            }

            switch (CabinAutoAnswer.Step(cabSelected, Environment.TickCount64, deadline, answerDueAt, answered))
            {
                case CabinCallWaitStep.Proceed:
                    if (!cabSelected && answered)
                    {
                        RecordAutoAnswer(plan!, "written-no-echo");
                    }

                    if (!cabSelected && options.RequireCabChannel)
                    {
                        _logger.LogInformation("CAB channel not selected within grace — playing the cabin call anyway");
                    }

                    return answered;

                case CabinCallWaitStep.Answer:
                    answered = true;
                    if (!await TryAnswerAsync(plan!).ConfigureAwait(false))
                    {
                        // A refused / failed write ends the plan; the normal grace still applies.
                        answered = false;
                        answerDueAt = null;
                        deadline = graceDeadline;
                    }

                    break;
            }

            await Task.Delay(250, _shutdown.Token).ConfigureAwait(false);
        }
    }

    /// <summary>The answer itself: CAB reception latched ON on the FO's panel. Refused while
    /// a guided dialogue holds the microphone (the FO is mid-conversation with the pilot).</summary>
    private async Task<bool> TryAnswerAsync(CabinAutoAnswerPlan plan)
    {
        if (_mic?.IsBorrowed == true)
        {
            RecordAutoAnswer(plan, "mic-borrowed");
            return false;
        }

        try
        {
            await _dataRefs.WriteAsync(plan.DataRef, 1, _shutdown.Token).ConfigureAwait(false);
            RecordAutoAnswer(plan, "answered");
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cabin call auto-answer: writing {DataRef} failed", plan.DataRef);
            RecordAutoAnswer(plan, "write-failed");
            return false;
        }
    }

    /// <summary>After the report the FO deselects CAB again — the panel is left as found. Only
    /// when the latch still reads selected: a pilot who deselected meanwhile is not fought.</summary>
    private async Task ReleaseAnswerAsync(CabinAutoAnswerPlan plan)
    {
        try
        {
            var latch = _cabLatches.FirstOrDefault(l => l.Name == plan.DataRef);
            if (latch is { RawValue: not null } && latch.Value != 1)
            {
                return;
            }

            await _dataRefs.WriteAsync(plan.DataRef, 0, _shutdown.Token).ConfigureAwait(false);
            RecordAutoAnswer(plan, "released");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cabin call auto-answer: releasing {DataRef} failed", plan.DataRef);
        }
    }

    private void RecordAutoAnswer(CabinAutoAnswerPlan plan, string verdict)
    {
        _logger.LogInformation(
            "Cabin call auto-answer ({Gate}, {Phase}, after {DelayMs} ms, {DataRef}): {Verdict}",
            plan.Gate, _flight.CurrentPhase, plan.DelayMs, plan.DataRef, verdict);
        _eventLog.Record("cabin.auto-answer", new
        {
            phase = _flight.CurrentPhase.ToString(),
            gate = plan.Gate.ToString(),
            delayMs = plan.DelayMs,
            dataref = plan.DataRef,
            verdict,
        });
    }

    private void SetCalling(bool value)
        => _store.Update(s => s with { CabinCalling = value });

    private void SetSecureState(CabinSecureState state)
        => _store.Update(s => s.CabinSecure == state ? s : s with { CabinSecure = state });
}
