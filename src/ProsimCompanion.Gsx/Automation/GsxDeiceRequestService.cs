using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Ofp;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Core.Weather;
using ProsimCompanion.Gsx.Services;

namespace ProsimCompanion.Gsx.Automation;

/// <summary>
/// The de-icing policy's shell (2026-10-09): gathers the ProSim OAT (one subscription, cached
/// reads), the departure airport's observation from the Flight Status weather cards (the
/// same figures the pilot sees — no second fetch) and the <c>gsx.deice.*</c> options, runs
/// the pure <see cref="DeiceRequestPolicy"/> and publishes the verdict on the
/// <see cref="DeiceRequestStore"/>. Every verdict change is a <c>gsx-decision</c> and a
/// <c>gsx-deice-policy</c> session event. An <c>ask</c> verdict raises the captain's question
/// (the FO voices it, the Status board shows it).
/// <para>Timing (issue #166, EFHK 2026-10-10): the policy no longer runs on the cycle-started
/// edge — it fired one millisecond after "departure sequence started", before ground prep,
/// before the OFP, sixteen minutes before boarding. It is ARMED by the departure sequencer
/// reporting the DeIce step's turn has come (<see cref="DeiceRequestStore.MarkStepNext"/>:
/// every earlier service done, the plan gate passed) or, with
/// <c>gsx.deice.askWhen = afterBoardingComplete</c>, by the boarding-completed edge; until
/// then the verdict stays Pending and the step waits last on the board. Once armed it
/// re-evaluates on every input change until the cycle completes (a question withdrawn when
/// the OAT climbs, raised when it drops).</para>
/// <para>Silence never declines: the FO's listen window leaves the question standing; only
/// the captain's-question TTL sweeper (<see cref="CaptainsQuestionTtlSweeper"/>, Core) declines
/// it (source <c>timeout</c>, <c>gsx.deice.questionTimeoutMinutes</c>) — until C2 this service
/// kept that timer for its own question alone (2026-10-11).
/// A de-ice the crew calls directly (voice, web, GSX menu) while the question stands counts
/// as "yes". Startup module: construction wires the events; the host calls <see cref="Start"/>.</para>
/// </summary>
public sealed class GsxDeiceRequestService : Core.Hosting.IStartupModule, IDisposable
{
    private readonly DeiceRequestStore _store;
    private readonly DepartureCycleState _cycle;
    private readonly OfpStore _ofpStore;
    private readonly HeroWeatherStore _weather;
    private readonly IFlightPhaseSource _flightState;
    private readonly GsxServiceLifecycleTracker _lifecycle;
    private readonly IGsxServiceControl _serviceControl;
    private readonly IOptionsMonitor<GsxOptions> _options;
    private readonly GsxDiagnosticsStore _diagnostics;
    private readonly GroundOpsSignals _signals;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<GsxDeiceRequestService> _logger;
    private readonly IDataRefSubscription<double> _oat;
    private readonly IDeicePushReadinessSource? _readiness;
    private readonly object _gate = new();

    // gsx.deice.askWhen = readyForPushback (rc.19): doors, jetway and the final loadsheet have
    // no common change event, so the armed check is sampled once per second while a verdict
    // is still owed (a cheap read of cached values; nothing is polled on the wire).
    private static readonly TimeSpan ReadyTickInterval = TimeSpan.FromSeconds(1);
    private Timer? _readyTimer;
    private string? _lastReadyMissing;
    private bool _directRequested;
    private bool _padRequested;

    // Airports where GSX refused the request after the pushback: "stand" is used there for
    // the rest of the session (gsx.deice.location = remotePad falls back).
    private readonly HashSet<string> _padRefused = new(StringComparer.OrdinalIgnoreCase);
    private readonly IDepartureAirportSource? _departure;
    private IDisposable? _weatherObserver;
    private DeicePolicyVerdict _lastLoggedVerdict = DeicePolicyVerdict.Pending;
    private string? _lastLoggedReason;

    public GsxDeiceRequestService(
        DeiceRequestStore store,
        DepartureCycleState cycle,
        OfpStore ofpStore,
        HeroWeatherStore weather,
        IFlightPhaseSource flightState,
        GsxServiceLifecycleTracker lifecycle,
        IGsxServiceControl serviceControl,
        IProsimDataRefs prosim,
        IOptionsMonitor<GsxOptions> options,
        GsxDiagnosticsStore diagnostics,
        GroundOpsSignals signals,
        JsonlEventLog eventLog,
        ILogger<GsxDeiceRequestService> logger,
        IDeicePushReadinessSource? readiness = null,
        IDepartureAirportSource? departure = null)
    {
        _departure = departure;
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(cycle);
        ArgumentNullException.ThrowIfNull(ofpStore);
        ArgumentNullException.ThrowIfNull(weather);
        ArgumentNullException.ThrowIfNull(flightState);
        ArgumentNullException.ThrowIfNull(lifecycle);
        ArgumentNullException.ThrowIfNull(serviceControl);
        ArgumentNullException.ThrowIfNull(prosim);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _store = store;
        _cycle = cycle;
        _ofpStore = ofpStore;
        _weather = weather;
        _flightState = flightState;
        _lifecycle = lifecycle;
        _serviceControl = serviceControl;
        _options = options;
        _diagnostics = diagnostics;
        _signals = signals;
        _eventLog = eventLog;
        _logger = logger;
        _readiness = readiness;

        // The same OAT dataref the flight-data source feeds the FO's icing advisory from —
        // registered once here, read from the cache (never polled).
        _oat = prosim.Subscribe(ProsimDataRefNames.TemperatureOat);
    }

    public void Start()
    {
        _cycle.Changed += Evaluate;
        _ofpStore.Changed += OnOfpChanged;
        _oat.ValueChanged += OnOatChanged;
        _weatherObserver = _weather.Observe(_ => Evaluate());
        _lifecycle.ServiceEvent += OnServiceEvent;
        _store.Answered += OnAnswered;
        _store.StepBecameNext += OnStepBecameNext;
        _store.KeptOpen += OnKeptOpen;
        _store.Deferred += OnDeferred;
        _signals.FlightCycleReset += OnFlightCycleReset;
        _signals.PushbackProgress += OnPushbackProgress;
        _readyTimer = new Timer(_ => ReadyTick(), null, ReadyTickInterval, ReadyTickInterval);
        Evaluate();
    }

    /// <summary>One sample of the ready-for-pushback arming. A no-op unless the mode is
    /// <c>readyForPushback</c> and this cycle's verdict is still Pending. Internal for tests.</summary>
    internal void ReadyTick()
    {
        var deice = _options.CurrentValue.Deice;
        if (_readiness is null || !GsxDeiceOptions.AsksAtReadyForPushback(deice.AskWhen)
            || _store.Snapshot().Verdict != DeicePolicyVerdict.Pending)
        {
            return;
        }

        Evaluate();
    }

    public void Dispose()
    {
        _cycle.Changed -= Evaluate;
        _ofpStore.Changed -= OnOfpChanged;
        _oat.ValueChanged -= OnOatChanged;
        _weatherObserver?.Dispose();
        _lifecycle.ServiceEvent -= OnServiceEvent;
        _store.Answered -= OnAnswered;
        _store.StepBecameNext -= OnStepBecameNext;
        _store.KeptOpen -= OnKeptOpen;
        _store.Deferred -= OnDeferred;
        _signals.FlightCycleReset -= OnFlightCycleReset;
        _signals.PushbackProgress -= OnPushbackProgress;
        _readyTimer?.Dispose();
        _oat.Dispose();
    }

    private void OnOfpChanged(object? sender, EventArgs e) => Evaluate();

    private void OnOatChanged(object? sender, EventArgs e) => Evaluate();

    private void OnStepBecameNext(object? sender, EventArgs e) => Evaluate();

    /// <summary>The captain put the question off ("de-icing later", 2026-12-19): one decision
    /// and one <c>gsx-deice-policy</c> event with verdict <c>deferred</c>.</summary>
    private void OnDeferred(object? sender, EventArgs e)
    {
        var snapshot = _store.Snapshot();
        const string Reason = "the captain said de-icing later — the question stays open, not declined; "
            + "the departure sequence does not wait, the FO asks again before start and at the pushback request";
        RecordDecision("de-ice question", Reason);
        _eventLog.Record("gsx-deice-policy", new
        {
            verdict = "deferred",
            source = "voice",
            reason = Reason,
            precip = snapshot.Precip,
            askWhen = AskWhen(_options.CurrentValue),
        });
    }

    /// <summary>The question passed its TTL in icing conditions and was kept open
    /// (<c>gsx.deice.remindWhenUnanswered</c>): one decision and one <c>gsx-deice-policy</c>
    /// event, so the session says "kept open", not "declined".</summary>
    private void OnKeptOpen(object? sender, EventArgs e)
    {
        var snapshot = _store.Snapshot();
        var minutes = (int)_options.CurrentValue.Deice.QuestionTtl.TotalMinutes;
        var reason = $"no answer within {minutes} minutes — kept open, not declined ({snapshot.Precip}); "
            + "the departure sequence no longer waits, the question stays on the Status board";
        RecordDecision("de-ice question", reason);
        _eventLog.Record("gsx-deice-policy", new
        {
            verdict = "kept-open",
            source = "timeout",
            reason,
            precip = snapshot.Precip,
            askWhen = AskWhen(_options.CurrentValue),
        });
    }

    /// <summary>The store is back to Pending for the new cycle — the "Off" verdict (or the
    /// per-cycle log line) must be published again, and the log dedupe starts over.</summary>
    private void OnFlightCycleReset(FlightCycleResetKind _)
    {
        // Arrival and new-plan resets alike (ADR-0019 §6): per-leg state, it starts over either way.
        lock (_gate)
        {
            _lastLoggedVerdict = DeicePolicyVerdict.Pending;
            _lastLoggedReason = null;
            _lastReadyMissing = null;
            _directRequested = false;
            _padRequested = false;
        }

        Evaluate();
    }

    /// <summary>A de-ice the crew called themselves while the question stood is the
    /// captain's answer — withdraw the question and let the sequencer treat the step as
    /// running (it is). Boarding completing is the <c>afterBoardingComplete</c> trigger.</summary>
    private void OnServiceEvent(string serviceId, GsxServiceLifecycleEvent lifecycleEvent)
    {
        if (serviceId.Replace("-", "").Contains("deic", StringComparison.OrdinalIgnoreCase))
        {
            if (_store.Snapshot().Question is not null)
            {
                _store.Accept("called");
            }

            return;
        }

        if (serviceId.Equals(GsxServiceIds.Boarding, StringComparison.OrdinalIgnoreCase)
            && lifecycleEvent == GsxServiceLifecycleEvent.Completed)
        {
            Evaluate();
        }

        // Pushback called on GSX's own menu is a pushback request too (the pilot's command
        // raises the same signal from GsxServiceControl) — the FO's de-icing reminder hangs on it.
        if (serviceId.Equals(GsxServiceIds.Departure, StringComparison.OrdinalIgnoreCase)
            && lifecycleEvent == GsxServiceLifecycleEvent.Requested)
        {
            _signals.RaisePushbackRequested();
        }
    }

    /// <summary>The captain answered (voice, web, direct call, or the TTL sweep). "Yes"
    /// after the departure sequence already finished cannot ride the sequencer any more —
    /// call de-icing directly through the same single-writer path.</summary>
    private void OnAnswered(object? sender, (bool Accepted, string Source) answer)
    {
        RecordDecision(
            "de-ice question",
            answer.Accepted ? $"answered yes ({answer.Source})" : $"declined ({answer.Source})");
        _eventLog.Record("gsx-deice-policy", new
        {
            verdict = answer.Accepted ? "accepted" : "declined",
            source = answer.Source,
            reason = _store.Snapshot().Declined,
            askWhen = AskWhen(_options.CurrentValue),
        });

        if (answer.Accepted && answer.Source != "called" && _store.Snapshot().AtPad)
        {
            // gsx.deice.location = remotePad: nothing is called at the stand.
            RecordDecision("de-ice request", $"answered yes ({answer.Source}) — de-icing at the pad: requested after the pushback, when the tug has disconnected");
            return;
        }

        if (answer.Accepted && _cycle.Complete && answer.Source != "called")
        {
            _ = RequestDirectlyAsync(answer.Source);
        }
    }

    /// <summary>The tug has disconnected (<see cref="PushbackStage.Clear"/>): the moment a
    /// treatment planned for the pad is requested from GSX — once per departure.</summary>
    private void OnPushbackProgress(PushbackStage stage)
    {
        if (stage != PushbackStage.Clear)
        {
            return;
        }

        var snapshot = _store.Snapshot();
        lock (_gate)
        {
            if (!snapshot.AtPad || !snapshot.RequestThisCycle || snapshot.Completed is not null || _padRequested)
            {
                return;
            }

            _padRequested = true;
        }

        _ = RequestAtPadAsync(snapshot.Icao);
    }

    /// <summary>The request after the pushback. The code knows nothing about de-icing pads:
    /// GSX decides whether it de-ices where the aircraft stands now. A refusal is reported
    /// (decision, <c>gsx-deice-pad</c> event, the FO's line through
    /// <see cref="GroundOpsSignals.DeicePadUnavailable"/>) and that airport uses
    /// <c>stand</c> for the rest of the session. Internal for tests.</summary>
    internal async Task RequestAtPadAsync(string? icao)
    {
        try
        {
            var outcome = await _serviceControl.TryCallAsync(GsxServiceAction.RequestDeice).ConfigureAwait(false);
            var taken = outcome.Status is GsxServiceCallStatus.Called or GsxServiceCallStatus.AlreadySatisfied;
            RecordDecision("de-ice request", $"pushback complete — de-icing at the pad requested: {outcome.Status}: {outcome.Detail}");
            _eventLog.Record("gsx-deice-pad", new
            {
                icao,
                status = outcome.Status.ToString(),
                detail = outcome.Detail,
                fallbackToStand = !taken,
            });

            if (taken)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(icao))
            {
                lock (_gate)
                {
                    _padRefused.Add(icao);
                }
            }

            _logger.LogWarning(
                "GSX did not take the de-icing request after the pushback at {Icao} ({Status}: {Detail}) — de-icing location falls back to the stand at this airport for this session",
                icao ?? "the departure airport", outcome.Status, outcome.Detail);
            _signals.RaiseDeicePadUnavailable(icao ?? "");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "De-ice request at the pad failed");
        }
    }

    private async Task RequestDirectlyAsync(string source)
    {
        try
        {
            var outcome = await _serviceControl.TryCallAsync(GsxServiceAction.RequestDeice).ConfigureAwait(false);
            RecordDecision("de-ice request", $"departure sequence already complete — called directly ({source}): {outcome.Status}: {outcome.Detail}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Direct de-ice request after the captain's answer failed");
        }
    }

    /// <summary>True once the policy may decide this cycle: the sequencer reported the DeIce
    /// step's turn, or (afterBoardingComplete) boarding is done. Pure, for tests.</summary>
    public static bool Armed(DeiceRequestSnapshot snapshot, string? askWhen, bool boardingCompleted)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.StepNext || (GsxDeiceOptions.AsksAfterBoarding(askWhen) && boardingCompleted);
    }

    /// <summary>The <c>readyForPushback</c> arming (rc.19): the doors, the jetway and stairs
    /// and the final loadsheet — never the step's turn or the boarding edge. Once a verdict
    /// is published it stays armed for the cycle (a door opened again after the question
    /// was asked does not take the question back). Pure, for tests.</summary>
    public static bool ArmedAtReadyForPushback(DeiceRequestSnapshot snapshot, DeicePushReadiness? readiness)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Verdict != DeicePolicyVerdict.Pending || readiness is { Ready: true };
    }

    /// <summary>One evaluation. Serialized; cheap when nothing changed (the store notifies
    /// only on a real change and the log dedupes on verdict + reason).</summary>
    private void Evaluate()
    {
        try
        {
            lock (_gate)
            {
                var options = _options.CurrentValue;
                var ofp = _ofpStore.Current;
                // The airport the aircraft stands at: between an arrival and the next plan
                // that is not the plan's origin (rc.19; Rovaniemi 2026-12-14 read Helsinki).
                var planned = _departure is null ? ofp?.OriginIcao : _departure.CurrentIcao;
                var origin = string.IsNullOrWhiteSpace(planned) ? null : planned;
                var weather = DepartureWeather(origin);
                var modeOff = !string.Equals(options.Deice.AutoRequest, GsxDeiceOptions.AutoRequestAsk, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(options.Deice.AutoRequest, GsxDeiceOptions.AutoRequestAuto, StringComparison.OrdinalIgnoreCase);

                // Off is published whenever it is the mode (no step on the board, ever). For
                // ask/auto the policy runs for a departure in preparation, and only once armed:
                // the step's turn, or boarding complete — never the cycle-started edge (#166).
                // Once the cycle is complete the decision stands (a late "yes" is handled by
                // OnAnswered); airborne or arriving it is meaningless.
                if (modeOff)
                {
                    // Already said so this cycle: a re-publish would only stamp a new
                    // DecidedAtUtc and wake every observer on each OAT tick.
                    if (_store.Snapshot().Verdict == DeicePolicyVerdict.Off)
                    {
                        return;
                    }
                }
                else
                {
                    // A cycle that completed in the same pump that marked the step next (issue
                    // #204, EGLL 2026-11-01: "de-ice step next" then "all departure services
                    // completed" 4 ms later, and no verdict was ever published) still gets its
                    // one verdict — a late "yes" rides OnAnswered's direct call.
                    var snapshot = _store.Snapshot();
                    var atReady = GsxDeiceOptions.AsksAtReadyForPushback(options.Deice.AskWhen);
                    var verdictOwed = snapshot.StepNext && snapshot.Verdict == DeicePolicyVerdict.Pending;
                    if (!_cycle.Started || !_flightState.CurrentPhase.IsAtGate())
                    {
                        return;
                    }

                    if (atReady)
                    {
                        // This mode works after the cycle is complete too: the doors close and
                        // the jetway leaves after the last departure service, as a rule.
                        var readiness = _readiness?.Read();
                        if (!ArmedAtReadyForPushback(snapshot, readiness))
                        {
                            var missing = readiness?.Missing() ?? "no door / jetway reading";
                            if (!string.Equals(missing, _lastReadyMissing, StringComparison.Ordinal))
                            {
                                _lastReadyMissing = missing;
                                _logger.LogDebug("De-ice policy waits for ready-for-pushback: {Missing}", missing);
                            }

                            return;
                        }

                        if (snapshot.Verdict == DeicePolicyVerdict.Pending)
                        {
                            RecordDecision("de-ice ready for pushback", "doors closed, jetway and stairs off, final loadsheet sent — the de-icing policy decides now");
                        }
                    }
                    else
                    {
                        if (_cycle.Complete && !verdictOwed)
                        {
                            return;
                        }

                        if (!Armed(snapshot, options.Deice.AskWhen, BoardingCompletedThisCycle()))
                        {
                            return;
                        }
                    }
                }

                var atPad = !modeOff && GsxDeiceOptions.AtRemotePad(options.Deice.Location)
                    && (origin is null || !_padRefused.Contains(origin));

                var result = DeiceRequestPolicy.Evaluate(new DeiceRequestPolicy.Inputs(
                    Mode: options.Deice.AutoRequest,
                    OatThresholdC: options.Deice.OatThresholdC,
                    RequirePrecipitation: options.Deice.RequirePrecipitation,
                    ProsimOatC: _oat.RawValue is null ? null : _oat.Value,
                    Weather: weather,
                    Icao: origin));

                _store.Publish(
                    result.Verdict,
                    result.Reason,
                    result.OatC,
                    result.Precip,
                    origin,
                    DeiceRequestPolicy.Prompt(result),
                    options.Deice.QuestionTtl,
                    keepOpenOnTimeout: options.Deice.RemindWhenUnanswered && DeiceRequestPolicy.IcingMoisture(result),
                    atPad: atPad);

                // readyForPushback + auto: the Request verdict comes after the departure
                // sequence finished, so no sequencer step carries it — call it here, once.
                if (!modeOff && GsxDeiceOptions.AsksAtReadyForPushback(options.Deice.AskWhen)
                    && result.Verdict == DeicePolicyVerdict.Request && !atPad && _cycle.Complete && !_directRequested
                    && _store.Snapshot() is { RequestThisCycle: true, Completed: null })
                {
                    _directRequested = true;
                    _ = RequestDirectlyAsync("policy");
                }

                if (result.Verdict != _lastLoggedVerdict || !string.Equals(result.Reason, _lastLoggedReason, StringComparison.Ordinal))
                {
                    _lastLoggedVerdict = result.Verdict;
                    _lastLoggedReason = result.Reason;
                    RecordDecision("de-ice policy", $"{result.Verdict}: {result.Reason}");
                    _eventLog.Record("gsx-deice-policy", new
                    {
                        verdict = result.Verdict.ToString(),
                        reason = result.Reason,
                        oat = result.OatC,
                        precip = result.Precip,
                        icao = origin,
                        mode = options.Deice.AutoRequest,
                        thresholdC = options.Deice.OatThresholdC,
                        requirePrecipitation = options.Deice.RequirePrecipitation,
                        askWhen = AskWhen(options),
                        location = atPad ? GsxDeiceOptions.LocationRemotePad : GsxDeiceOptions.LocationStand,
                        questionTimeoutMinutes = (int)options.Deice.QuestionTtl.TotalMinutes,
                        stepNext = _store.Snapshot().StepNext,
                    });
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "De-ice policy evaluation failed");
        }
    }

    private bool BoardingCompletedThisCycle()
        => _lifecycle.SnapshotCycles().TryGetValue(GsxServiceIds.Boarding, out var boarding) && boarding.Completed;

    private static string AskWhen(GsxOptions options)
        => GsxDeiceOptions.AsksAfterBoarding(options.Deice.AskWhen) ? GsxDeiceOptions.AskWhenAfterBoardingComplete
            : GsxDeiceOptions.AsksAtReadyForPushback(options.Deice.AskWhen) ? GsxDeiceOptions.AskWhenReadyForPushback
            : GsxDeiceOptions.AskWhenStepIsNext;

    /// <summary>The departure airport's observation as the Flight Status local card holds it
    /// — only while that card IS the departure (it moves to the destination from descent).</summary>
    private WxFacts? DepartureWeather(string? origin)
    {
        if (origin is null)
        {
            return null;
        }

        var card = _weather.Snapshot().Local;
        return card.Role == WeatherCardRole.Local
            && string.Equals(card.Icao, origin, StringComparison.OrdinalIgnoreCase)
            && card.Status == WxProbeStatus.Found
            ? card.Facts
            : null;
    }

    private void RecordDecision(string action, string reason)
    {
        _logger.LogInformation("GSX automation: {Action} — {Reason}", action, reason);
        _diagnostics.RecordDecision(new GsxDecisionView(DateTimeOffset.UtcNow, action, reason));
        _eventLog.Record("gsx-decision", new { action, reason });
    }
}
