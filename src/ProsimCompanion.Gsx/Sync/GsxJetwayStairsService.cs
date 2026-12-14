using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.Flight;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx.Automation;
using ProsimCompanion.Gsx.Protocol;
using ProsimCompanion.Gsx.Services;

namespace ProsimCompanion.Gsx.Sync;

/// <summary>
/// Connects the jetway — or calls stairs at jetway-less gates — automatically, once per gate
/// session, during ground preparation. State is checked first so an already-connected jetway is
/// never toggled (the trigger is a toggle!): a mirror state of Completed/Active counts as
/// connected, and the raw GSX LVARs are decision-logged alongside every decision so their live
/// semantics accumulate for refinement. It is also the one retraction path
/// (<see cref="IGsxJetwayRetraction"/>, issue #225): every sender's retraction passes the
/// per-cycle "retraction sent" latch here before it reaches the trigger slot.
/// </summary>
public sealed class GsxJetwayStairsService : IGsxJetwayRetraction, IDisposable
{
    private const string JetwayServiceId = GsxServiceIds.OperateJetways;
    private const string StairsServiceId = GsxServiceIds.OperateStairs;

    /// <summary>The slot request source of every retraction, whoever asked for it. Kept
    /// literal: the verification probe for issue #225 matches the slot's "requested by
    /// jetway/stairs removal" decision exactly.</summary>
    private const string RemovalSource = "jetway/stairs removal";

    /// <summary>Connect confirm window — deliberately longer than the shared default: GSX has
    /// been observed taking 15 s+ to surface a jetway edge at busy airports, and the fallback
    /// (try the other service) must not fire while the first is still plausibly coming.</summary>
    private static readonly TimeSpan ConnectConfirmWindow = TimeSpan.FromSeconds(20);

    /// <summary>How long a sent retraction keeps refusing another for the same service while
    /// the mirror still reads it connected. The latch is per cycle — it clears when the mirror
    /// shows the equipment gone, on a connect, a new gate, a GSX restart or the flight-cycle
    /// reset — and this is only its safety valve: a retraction GSX evidently never performed
    /// (service still connected this long after the send) may be asked for again, so a
    /// dropped toggle cannot leave the jetway attached until the next leg.</summary>
    private static readonly TimeSpan RetractionRepeatGuard = TimeSpan.FromSeconds(90);

    private readonly IGsxRemoteApi _api;
    private readonly IGsxTriggerSlot _slot;

    // Tells the question catalogue that a jetway submenu shown in the next seconds is ours
    // (2026-12-10 EGLL 545L: GSX asked which door to undock). Optional: tests without it.
    private readonly Menu.GsxJetwayMenuExpectation? _jetwayMenu;

    // The menu, the scenery and the kept "no jetway" answer for the stand (2026-12-12, LGTS
    // Gate 10B). Optional: without it the service list and the LVAR decide, as before.
    private readonly GsxJetwayEvidence? _jetwayEvidence;
    private readonly GroundOpsSignals _signals;
    private readonly IOptionsMonitor<GsxOptions> _options;
    private readonly GsxDiagnosticsStore _diagnostics;
    private readonly ILogger<GsxJetwayStairsService> _logger;
    private readonly IDataRefSubscription<double> _jetwayLvar;
    private readonly IDataRefSubscription<double> _stairsLvar;
    private readonly IDataRefSubscription<double> _operateJetwaysState;
    private readonly IDataRefSubscription<double> _operateStairsState;
    private string? _handledGateKey;
    private string? _currentGateKey;
    private volatile string? _pendingServiceId;
    private bool _fallbackTried;
    private bool _pendingHandlesDrop;
    private string? _abandonedServiceId;
    private int _checking;

    /// <summary>When a retraction toggle was last reserved per service this cycle (issue #225).
    /// Reserved BEFORE the slot wait so two senders arriving together are serialised here, and
    /// released when the slot refused or rejected the send.</summary>
    private readonly Dictionary<string, DateTimeOffset> _retractionSentAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _retractionGate = new();

    public GsxJetwayStairsService(
        IGsxRemoteApi api,
        IGsxTriggerSlot slot,
        ISimVars simVars,
        GroundOpsSignals signals,
        IOptionsMonitor<GsxOptions> options,
        GsxDiagnosticsStore diagnostics,
        ILogger<GsxJetwayStairsService> logger,
        Menu.GsxJetwayMenuExpectation? jetwayMenu = null,
        GsxJetwayEvidence? jetwayEvidence = null,
        Core.EventLog.JsonlEventLog? eventLog = null)
    {
        _jetwayMenu = jetwayMenu;
        _jetwayEvidence = jetwayEvidence;
        _eventLog = eventLog;
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(slot);
        ArgumentNullException.ThrowIfNull(simVars);
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(logger);

        _api = api;
        _slot = slot;
        _signals = signals;
        _options = options;
        _diagnostics = diagnostics;
        _logger = logger;

        _jetwayLvar = simVars.Subscribe(GsxLvarNames.Jetway);
        _stairsLvar = simVars.Subscribe(GsxLvarNames.Stairs);
        _operateJetwaysState = simVars.Subscribe(GsxLvarNames.OperateJetwaysState);
        _operateStairsState = simVars.Subscribe(GsxLvarNames.OperateStairsState);

        _api.Mirror.SidChanged += OnSidChanged;
        _api.Mirror.Updated += OnMirrorUpdated;
        _signals.FlightCycleReset += OnFlightCycleReset;
        if (_eventLog is not null)
        {
            _jetwayLvar.ValueChanged += OnJetwayTelemetryInput;
            _stairsLvar.ValueChanged += OnJetwayTelemetryInput;
            _operateJetwaysState.ValueChanged += OnJetwayTelemetryInput;
            _operateStairsState.ValueChanged += OnJetwayTelemetryInput;
        }
    }

    // ---- jetway.state telemetry (rc.19, 2026-12-15) ----
    // 2026-12-14 EFRO: the app sent OperateJetways in the second GSX reported
    // jetwayDisconnected, and nothing in the session said what the jetway did next. Every
    // change of what the app reads about the jetway and the stairs is one event, with the
    // last command the app sent and how long ago. Telemetry only.
    private readonly Core.EventLog.JsonlEventLog? _eventLog;
    private readonly object _telemetryGate = new();
    private string? _lastTelemetry;
    private (string Command, string Service, string Source, DateTimeOffset AtUtc)? _lastCommand;

    private void OnJetwayTelemetryInput(object? sender, EventArgs e) => RecordJetwayState();

    private void NoteCommand(string command, string serviceId, string source)
    {
        lock (_telemetryGate)
        {
            _lastCommand = (command, serviceId, source, DateTimeOffset.UtcNow);
        }
    }

    /// <summary>connected / moving / disconnected from the two mirror states: a docked
    /// jetway or stairs reads Active or Completed, a requested one is on its way.</summary>
    internal static string JetwayStateWord(GsxServiceState? jetway, GsxServiceState? stairs)
        => jetway is GsxServiceState.Active or GsxServiceState.Completed
            || stairs is GsxServiceState.Active or GsxServiceState.Completed ? "connected"
            : jetway is GsxServiceState.Requested || stairs is GsxServiceState.Requested ? "moving"
            : "disconnected";

    private void RecordJetwayState()
    {
        if (_eventLog is null)
        {
            return;
        }

        try
        {
            var services = _api.Mirror.Services;
            var jetway = services.GetValueOrDefault(JetwayServiceId);
            var stairs = services.GetValueOrDefault(StairsServiceId);
            var state = JetwayStateWord(jetway?.State, stairs?.State);
            var jetwayLvar = (int)_jetwayLvar.Value;
            var stairsLvar = (int)_stairsLvar.Value;
            var opJetways = (int)_operateJetwaysState.Value;
            var opStairs = (int)_operateStairsState.Value;
            var signature = $"{state}|{jetway?.SemanticState}|{stairs?.SemanticState}|{jetwayLvar}|{stairsLvar}|{opJetways}|{opStairs}";
            (string Command, string Service, string Source, DateTimeOffset AtUtc)? command;
            lock (_telemetryGate)
            {
                if (string.Equals(signature, _lastTelemetry, StringComparison.Ordinal))
                {
                    return;
                }

                _lastTelemetry = signature;
                command = _lastCommand;
            }

            _eventLog.Record("jetway.state", new
            {
                state,
                jetway = jetway?.SemanticState,
                stairs = stairs?.SemanticState,
                jetwayLvar,
                stairsLvar,
                operateJetwaysLvar = opJetways,
                operateStairsLvar = opStairs,
                lastCommand = command?.Command,
                lastCommandService = command?.Service,
                lastCommandSource = command?.Source,
                lastCommandAtUtc = command?.AtUtc,
                secondsSinceCommand = command is { } sent ? Math.Round((DateTimeOffset.UtcNow - sent.AtUtc).TotalSeconds, 1) : (double?)null,
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Jetway telemetry failed");
        }
    }

    public void Dispose()
    {
        _api.Mirror.SidChanged -= OnSidChanged;
        _api.Mirror.Updated -= OnMirrorUpdated;
        _signals.FlightCycleReset -= OnFlightCycleReset;
        _jetwayLvar.ValueChanged -= OnJetwayTelemetryInput;
        _stairsLvar.ValueChanged -= OnJetwayTelemetryInput;
        _operateJetwaysState.ValueChanged -= OnJetwayTelemetryInput;
        _operateStairsState.ValueChanged -= OnJetwayTelemetryInput;
        _jetwayLvar.Dispose();
        _stairsLvar.Dispose();
        _operateJetwaysState.Dispose();
        _operateStairsState.Dispose();
    }

    private void OnSidChanged(string? oldSid, string? newSid)
    {
        _handledGateKey = null;
        ClearRetractionLatch("GSX restarted");
    }

    /// <summary>The arrival boundary or a new plan at the stand: the next cycle's retraction
    /// is a new one.</summary>
    // Arrival and new-plan resets alike (ADR-0019 §6): the latch is per leg.
    private void OnFlightCycleReset(FlightCycleResetKind _) => ClearRetractionLatch("flight cycle reset");

    /// <summary>The evidence-based release of the latch: once the mirror no longer reads a
    /// latched service as connected, the retraction took effect (or the service went away) and
    /// a later retraction — after a re-connect — is legitimate again.</summary>
    private void OnMirrorUpdated(string mirrorEntry)
    {
        if (!string.Equals(mirrorEntry, "services", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        RecordJetwayState();
        List<string>? released = null;
        var services = _api.Mirror.Services;
        lock (_retractionGate)
        {
            foreach (var serviceId in _retractionSentAt.Keys.ToList())
            {
                if (services.GetValueOrDefault(serviceId)?.State is not (GsxServiceState.Active or GsxServiceState.Completed))
                {
                    _retractionSentAt.Remove(serviceId);
                    (released ??= []).Add(serviceId);
                }
            }
        }

        if (released is not null)
        {
            _logger.LogDebug(
                "Jetway/stairs retraction latch released for {Services} — the mirror no longer reads them connected",
                string.Join(", ", released));
        }
    }

    /// <summary>One coordinator-driven attempt — step 4 of ground prep (after GPU/chocks).
    /// Done when connected, disabled, given up, or nothing to connect; Pending while a trigger
    /// awaits its Requested/Active edge; Waiting otherwise.</summary>
    public GsxPrepStatus RunStep()
        => RunConnectStep(_options.CurrentValue.AutoConnectJetwayOrStairs);

    /// <summary>Departure-services-start connect (predecessor CallJetwayStairsDuringDeparture)
    /// — same once-per-gate core, so a jetway the prep step already connected is a no-op.</summary>
    public GsxPrepStatus RunDepartureStep()
        => RunConnectStep(_options.CurrentValue.CallJetwayStairsDuringDeparture);

    /// <summary>Arrival connect once stably parked (predecessor CallJetwayStairsOnArrival).
    /// The arrival gate has a fresh gate-context key, which resets the once-per-gate cycle.</summary>
    public GsxPrepStatus RunArrivalStep()
        => RunConnectStep(_options.CurrentValue.CallJetwayStairsOnArrival);

    private GsxPrepStatus RunConnectStep(bool optionEnabled)
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1)
        {
            return GsxPrepStatus.Pending;
        }

        try
        {
            var gateKey = _api.Mirror.GateContextKey;
            if (!optionEnabled)
            {
                return GsxPrepStatus.Done;
            }

            if (gateKey is null)
            {
                return GsxPrepStatus.Waiting;
            }

            // Fresh gate context resets the whole cycle.
            if (!string.Equals(gateKey, _currentGateKey, StringComparison.Ordinal))
            {
                _currentGateKey = gateKey;
                _handledGateKey = null;
                _pendingServiceId = null;
                _fallbackTried = false;
                _abandonedServiceId = null;
                ClearRetractionLatch("new gate context");
            }

            // A dispatched connect resolves via the trigger slot's watcher (OnConnectResolved)
            // — this step just reports Pending until it does.
            if (_pendingServiceId is not null)
            {
                return GsxPrepStatus.Pending;
            }

            if (string.Equals(gateKey, _handledGateKey, StringComparison.Ordinal))
            {
                return GsxPrepStatus.Done;
            }

            var services = _api.Mirror.Services;
            if (services.Count == 0)
            {
                return GsxPrepStatus.Waiting; // mirror not populated yet — try again next cycle
            }

            // GsxJetwayPresence decides: GSX's menu at the stand, the scenery, GSX's service
            // list, the jetway LVAR (2026-12-08 EGLL 546R: the LVAR read 2 at a jetway stand;
            // 2026-12-11 LGTS Gate 10B: the list offered OperateJetways at a stand without
            // one, the app triggered it and GSX brought stairs). Live GSX 4 was also seen
            // acking a trigger that does nothing (2026-08-02) — that case is the fallback's:
            // no response within the connect window, then the stairs.
            if (_jetwayEvidence is { Settled: false })
            {
                return GsxPrepStatus.Waiting; // the scenery is being asked about this stand
            }

            var jetwayLvar = (int)_jetwayLvar.Value;
            var presence = _jetwayEvidence?.Read(jetwayLvar) ?? GsxJetwayPresence.Read(services, jetwayLvar);
            var jetwayExists = services.ContainsKey(JetwayServiceId) && presence.Exists;
            var targetId = jetwayExists ? JetwayServiceId
                : services.ContainsKey(StairsServiceId) ? StairsServiceId
                : null;
            if (targetId is null)
            {
                _handledGateKey = gateKey;
                RecordDecision("jetway/stairs", $"nothing to connect at {gateKey} ({presence.Source}; no stairs service)");
                return GsxPrepStatus.Done;
            }

            var target = services[targetId];
            var lvarDetail =
                $"LVARs jetway={jetwayLvar} stairs={_stairsLvar.Value:F0} " +
                $"opJetways={_operateJetwaysState.Value:F0} opStairs={_operateStairsState.Value:F0}";

            // Connected check: a docked jetway/stairs mirrors as Active or Completed (spec §4.3
            // — the mirror can read a docked jetway as completed). Never toggle those.
            if (target.State is GsxServiceState.Active or GsxServiceState.Completed)
            {
                _handledGateKey = gateKey;
                RecordDecision("jetway/stairs", $"{targetId} already connected ({target.SemanticState}); {lvarDetail}");
                return GsxPrepStatus.Done;
            }

            if (target.State != GsxServiceState.Callable || !target.CanTrigger)
            {
                _logger.LogDebug(
                    "Jetway/stairs waiting: {Service} state {State} canTrigger {CanTrigger}",
                    targetId,
                    target.SemanticState,
                    target.CanTrigger);
                return GsxPrepStatus.Waiting;
            }

            RecordDecision(
                "jetway/stairs",
                $"connecting {targetId} at {gateKey} ({(jetwayExists ? "" : "no jetway at this stand — ")}{presence.Source}; rule: {presence.Rule}); {lvarDetail}");
            StartTrigger(targetId);
            return GsxPrepStatus.Pending;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Jetway/stairs step failed");
            return GsxPrepStatus.Waiting;
        }
        finally
        {
            Interlocked.Exchange(ref _checking, 0);
        }
    }

    /// <summary>A trigger is only trusted once the trigger slot's watcher confirms the
    /// Requested/Active/Completed edge — GSX has been observed acking OperateJetways at a
    /// jetway-less stand and doing nothing. A drop OR a rejection falls back to the other
    /// service once (the old direct-send path burned 20 s waiting out a definitive rejection
    /// before falling back; the slot resolves it immediately).</summary>
    private void OnConnectResolved(string serviceId, string gateKey, GsxTriggerResolution resolution)
    {
        if (!string.Equals(_pendingServiceId, serviceId, StringComparison.OrdinalIgnoreCase))
        {
            return; // superseded by a gate-context reset
        }

        _pendingServiceId = null;
        var handledDrop = _pendingHandlesDrop;
        _pendingHandlesDrop = false;
        if (resolution == GsxTriggerResolution.Confirmed)
        {
            _handledGateKey = gateKey;
            RecordDecision(
                "jetway/stairs",
                _abandonedServiceId is { } abandoned
                    ? $"{serviceId} responding — connected by the fallback; the {abandoned} call is abandoned (no dropped-call advisory)"
                    : $"{serviceId} responding");
            _abandonedServiceId = null;
            return;
        }

        var fallbackId = serviceId == JetwayServiceId ? StairsServiceId : JetwayServiceId;
        if (!_fallbackTried && FallbackUsable(serviceId))
        {
            _fallbackTried = true;
            _abandonedServiceId = serviceId;
            RecordDecision("jetway/stairs", $"{serviceId} showed no response — falling back to {fallbackId}");
            StartTrigger(fallbackId);
        }
        else
        {
            _handledGateKey = gateKey;
            _abandonedServiceId = null;
            RecordDecision("jetway/stairs", $"{serviceId} showed no response and no usable fallback — giving up for this gate");
            if (handledDrop && resolution == GsxTriggerResolution.Dropped)
            {
                // The slot kept this drop quiet for a fallback that cannot run after all.
                _slot.ReportDroppedCall(serviceId);
            }
        }
    }

    /// <summary>True when the other connect service can be called right now.</summary>
    private bool FallbackUsable(string serviceId)
    {
        var fallbackId = serviceId == JetwayServiceId ? StairsServiceId : JetwayServiceId;

        // Never the jetway at a stand without one: stairs GSX did not pick up are not a
        // reason to ask for a jetway that is not there (2026-12-12).
        if (fallbackId == JetwayServiceId && _jetwayEvidence?.Read((int)_jetwayLvar.Value) is { Exists: false })
        {
            return false;
        }

        return _api.Mirror.Services.TryGetValue(fallbackId, out var fallback)
            && fallback.State == GsxServiceState.Callable && fallback.CanTrigger;
    }

    /// <summary>Removes the stairs after the departure services complete (predecessor
    /// RemoveStairsAfterDepature): "always", or "onlyJetway" when a jetway also reads
    /// connected (the pax doors stay served). "never"/unknown does nothing.</summary>
    public async Task RemoveStairsAfterDepartureAsync(string mode)
    {
        var stairs = _api.Mirror.Services.GetValueOrDefault(StairsServiceId);
        if (stairs?.State is not (GsxServiceState.Active or GsxServiceState.Completed))
        {
            return; // stairs not connected — nothing to remove
        }

        var jetwayConnected = _api.Mirror.Services.GetValueOrDefault(JetwayServiceId)?.State
            is GsxServiceState.Active or GsxServiceState.Completed;
        var due = mode.ToLowerInvariant() switch
        {
            "always" => true,
            "onlyjetway" => jetwayConnected,
            _ => false,
        };
        if (!due)
        {
            return;
        }

        RecordDecision(
            "jetway/stairs",
            $"departure services complete — removing stairs ({mode}{(jetwayConnected ? ", jetway stays" : "")})");
        await DispatchRemovalAsync(StairsServiceId, "departure services complete").ConfigureAwait(false);
    }

    /// <summary>Retracts whatever is connected (the departure-sequence jetway step). The
    /// operate services are toggles, so this triggers only a service currently reading
    /// Active/Completed — never one that is retracted (that would CONNECT it).</summary>
    public async Task RequestRemovalAsync()
    {
        var removedAny = false;
        foreach (var serviceId in new[] { JetwayServiceId, StairsServiceId })
        {
            var service = _api.Mirror.Services.GetValueOrDefault(serviceId);
            if (service?.State is GsxServiceState.Active or GsxServiceState.Completed)
            {
                removedAny = true;
                RecordDecision("jetway/stairs", $"departure — retracting {serviceId}");
                await DispatchRemovalAsync(serviceId, "departure sequence").ConfigureAwait(false);
            }
        }
        if (!removedAny)
        {
            RecordDecision("jetway/stairs", "departure — nothing connected to retract");
        }
    }

    /// <inheritdoc />
    public Task<GsxTriggerDispatch> RetractAsync(string serviceId, string source, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        RecordDecision("jetway/stairs", $"{source} — retracting {serviceId}");
        return DispatchRemovalAsync(serviceId, source, cancellationToken);
    }

    /// <summary>Toggle retraction through the latch and the slot: NoConfirm (the confirming
    /// edge for a retraction is the service LEAVING Active/Completed — the connect predicate
    /// would lie), with the slot's spacing interval separating a jetway+stairs pair that used
    /// to go out back-to-back with zero gap. The long slot wait matters: this can be step 2 of
    /// the beacon pushback sequence, and skipping it risks pushing with the jetway attached.
    /// The latch (issue #225) makes the four senders one: the first to ask sends, the others
    /// are told the retraction is already on its way (Busy naming the same service).</summary>
    private async Task<GsxTriggerDispatch> DispatchRemovalAsync(
        string serviceId,
        string source,
        CancellationToken cancellationToken = default)
    {
        if (!TryReserveRetraction(serviceId, out var sentAgo))
        {
            RecordDecision(
                "jetway/stairs",
                $"{serviceId} retraction already sent {sentAgo.TotalSeconds:F0} s ago — not toggling again for {source} "
                + "(a second toggle would re-connect it; issue #225)");
            return new(GsxTriggerDispatchStatus.Busy, serviceId);
        }

        // Before the send: the submenu can be up before the dispatch returns.
        var jetway = string.Equals(serviceId, JetwayServiceId, StringComparison.OrdinalIgnoreCase);
        if (jetway)
        {
            _jetwayMenu?.Expect(Menu.JetwayMenuAction.Undock);
        }

        GsxTriggerDispatch dispatch;
        try
        {
            dispatch = await _slot
                .TryDispatchAsync(
                    new GsxTriggerRequest(serviceId, RemovalSource)
                    {
                        NoConfirm = true,
                        SlotWait = TimeSpan.FromSeconds(10),
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            ReleaseRetraction(serviceId);
            if (jetway)
            {
                _jetwayMenu?.Clear();
            }

            throw;
        }

        if (dispatch.Status == GsxTriggerDispatchStatus.Dispatched)
        {
            NoteCommand("retract", serviceId, source);
        }

        if (dispatch.Status != GsxTriggerDispatchStatus.Dispatched)
        {
            // Nothing went out — the latch must not stand in the way of the next attempt.
            ReleaseRetraction(serviceId);
            if (jetway)
            {
                _jetwayMenu?.Clear();
            }

            RecordDecision(
                "jetway/stairs",
                dispatch.Status == GsxTriggerDispatchStatus.Busy
                    ? $"{serviceId} retraction NOT sent — trigger slot stayed busy with {dispatch.BusyServiceId ?? "another service"}"
                    : $"{serviceId} retraction rejected ({dispatch.RejectCode})");
        }

        return dispatch;
    }

    private bool TryReserveRetraction(string serviceId, out TimeSpan sentAgo)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_retractionGate)
        {
            if (_retractionSentAt.TryGetValue(serviceId, out var sentAt) && now - sentAt < RetractionRepeatGuard)
            {
                sentAgo = now - sentAt;
                return false;
            }

            _retractionSentAt[serviceId] = now;
            sentAgo = TimeSpan.Zero;
            return true;
        }
    }

    private void ReleaseRetraction(string serviceId)
    {
        lock (_retractionGate)
        {
            _retractionSentAt.Remove(serviceId);
        }
    }

    private void ClearRetractionLatch(string reason)
    {
        int cleared;
        lock (_retractionGate)
        {
            cleared = _retractionSentAt.Count;
            _retractionSentAt.Clear();
        }

        if (cleared > 0)
        {
            _logger.LogDebug("Jetway/stairs retraction latch cleared ({Count}) — {Reason}", cleared, reason);
        }
    }

    private void StartTrigger(string serviceId)
    {
        var gateKey = _currentGateKey ?? string.Empty;
        _pendingServiceId = serviceId;
        // The first attempt with a callable fallback behind it handles its own drop
        // (2026-12-08 EGLL 546R: the FO announced the dropped stairs call while the jetway
        // fallback connected). The fallback itself, and an attempt with nothing behind it,
        // are dropped calls like any other.
        _pendingHandlesDrop = !_fallbackTried && FallbackUsable(serviceId);
        // A connect re-arms the retraction for this service: whatever was sent before is the
        // previous connection's.
        ReleaseRetraction(serviceId);
        _ = DispatchConnectAsync(serviceId, gateKey);
    }

    private async Task DispatchConnectAsync(string serviceId, string gateKey)
    {
        try
        {
            if (string.Equals(serviceId, JetwayServiceId, StringComparison.OrdinalIgnoreCase))
            {
                // A connect that lands in the same submenu picks the "Dock …" entries.
                _jetwayMenu?.Expect(Menu.JetwayMenuAction.Dock);
            }

            var dispatch = await _slot
                .TryDispatchAsync(new GsxTriggerRequest(serviceId, "jetway/stairs connect")
                {
                    ConfirmWindow = ConnectConfirmWindow,
                    SlotWait = TimeSpan.FromSeconds(10),
                    SenderHandlesDrop = _pendingHandlesDrop,
                    OnResolved = resolution => OnConnectResolved(serviceId, gateKey, resolution),
                })
                .ConfigureAwait(false);
            if (dispatch.Status == GsxTriggerDispatchStatus.Dispatched)
            {
                NoteCommand("connect", serviceId, "jetway/stairs connect");
            }

            if (dispatch.Status == GsxTriggerDispatchStatus.Busy
                && string.Equals(_pendingServiceId, serviceId, StringComparison.OrdinalIgnoreCase))
            {
                // Nothing went out — clear pending so the next coordinator cycle retries.
                _pendingServiceId = null;
                RecordDecision(
                    "jetway/stairs",
                    $"{serviceId} connect waiting — trigger slot busy with {dispatch.BusyServiceId ?? "another service"}");
            }
        }
        catch (Exception ex)
        {
            _pendingServiceId = null;
            _logger.LogError(ex, "Jetway/stairs connect dispatch for {Service} failed", serviceId);
        }
    }

    private void RecordDecision(string action, string reason)
    {
        _logger.LogInformation("GSX {Action}: {Reason}", action, reason);
        _diagnostics.RecordDecision(new GsxDecisionView(DateTimeOffset.UtcNow, action, reason));
    }
}
