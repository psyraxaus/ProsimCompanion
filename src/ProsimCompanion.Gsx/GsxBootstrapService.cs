using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.EventLog;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx.Menu;
using ProsimCompanion.Gsx.Protocol;
using ProsimCompanion.Gsx.Services;

namespace ProsimCompanion.Gsx;

/// <summary>
/// Wires the GSX layers together: mirror service updates feed the lifecycle tracker; a periodic
/// reconcile tick re-processes current state to catch missed edges; a Couatl restart (sid
/// change) is surfaced; lifecycle events are recorded in the session event log.
/// </summary>
public sealed class GsxBootstrapService : IHostedService, IDisposable
{
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(5);

    private readonly GsxRemoteApiClient _client;
    private readonly GsxServiceLifecycleTracker _lifecycle;
    private readonly GsxQuestionDispatcher _questions;
    private readonly GsxDiagnosticsStore _diagnostics;
    private readonly Gate.GsxGateSelectionService _gateSelection;
    private readonly Automation.GsxAutomationService _automation;
    private readonly JsonlEventLog _eventLog;
    private readonly ILogger<GsxBootstrapService> _logger;
    private readonly Core.Day.DayStatusStore? _day;
    private readonly Core.State.BoardingShortfallStore? _boardingShortfall;
    private readonly HashSet<string> _reportedUnknownKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reportedUnknownStates = new(StringComparer.OrdinalIgnoreCase);
    private Timer? _reconcileTimer;

    public GsxBootstrapService(
        GsxRemoteApiClient client,
        GsxServiceLifecycleTracker lifecycle,
        GsxQuestionDispatcher questions,
        GsxQuestionCatalog questionCatalog,
        GsxDiagnosticsStore diagnostics,
        Gate.GsxGateSelectionService gateSelection,
        Automation.GsxAutomationService automation,
        JsonlEventLog eventLog,
        ILogger<GsxBootstrapService> logger,
        Core.Day.DayStatusStore? day = null,
        Core.State.BoardingShortfallStore? boardingShortfall = null)
    {
        _day = day;
        _boardingShortfall = boardingShortfall;
        // The sync modules used to be injected here purely to force their construction —
        // they are startup modules now (campaign #87), activated by the StartupModuleHost.
        ArgumentNullException.ThrowIfNull(questionCatalog);
        ArgumentNullException.ThrowIfNull(gateSelection);
        ArgumentNullException.ThrowIfNull(automation);
        ArgumentNullException.ThrowIfNull(client);
        _gateSelection = gateSelection;
        _automation = automation;
        questionCatalog.RegisterAll(questions);
        ArgumentNullException.ThrowIfNull(lifecycle);
        ArgumentNullException.ThrowIfNull(questions);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(eventLog);
        ArgumentNullException.ThrowIfNull(logger);

        _client = client;
        _lifecycle = lifecycle;
        _questions = questions;
        _diagnostics = diagnostics;
        _eventLog = eventLog;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _client.Mirror.Updated += OnMirrorUpdated;
        _client.Mirror.SidChanged += OnSidChanged;
        _client.Mirror.UnknownKeySeen += OnUnknownKey;
        _client.Mirror.MessageSeen += _lifecycle.NoteMessage;
        _client.ReadinessChanged += OnReadinessChanged;
        _client.CommandCompleted += _diagnostics.RecordCommand;
        _gateSelection.Changed += PublishDiagnostics;
        _lifecycle.ServiceEvent += OnServiceEvent;

        _reconcileTimer = new Timer(
            _ => _lifecycle.Process(_client.Mirror.Services),
            null,
            ReconcileInterval,
            ReconcileInterval);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _client.Mirror.Updated -= OnMirrorUpdated;
        _client.Mirror.SidChanged -= OnSidChanged;
        _client.Mirror.UnknownKeySeen -= OnUnknownKey;
        _client.Mirror.MessageSeen -= _lifecycle.NoteMessage;
        _client.ReadinessChanged -= OnReadinessChanged;
        _client.CommandCompleted -= _diagnostics.RecordCommand;
        _gateSelection.Changed -= PublishDiagnostics;
        _lifecycle.ServiceEvent -= OnServiceEvent;
        _reconcileTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        return Task.CompletedTask;
    }

    public void Dispose() => _reconcileTimer?.Dispose();

    private void OnMirrorUpdated(string key)
    {
        if (string.Equals(key, "services", StringComparison.OrdinalIgnoreCase))
        {
            _lifecycle.Process(_client.Mirror.Services);
            ReportUnknownSemanticStates();
        }
        else if (key is "menu" or "menuShown")
        {
            // Fire-and-forget is safe: the dispatcher contains all its own failures.
            _ = _questions.OnMenuUpdatedAsync(_client.Mirror.MenuShown, _client.Mirror.Menu?.Title);
        }
        else if (key is "parking" or "handlerData")
        {
            ClearParkingConflictIfIdentified();
        }

        PublishDiagnostics();
    }

    /// <summary>A standing parking conflict ends the moment GSX names the parking. The
    /// publishers (prep hold, question catalogue) clear only their own episodes; on the
    /// 2026-09-20 EGLL arrival the Select Position conflict outlived the pilot's stand pick
    /// by the whole deboarding, so the Flight Status row kept warning at a known stand.</summary>
    private void ClearParkingConflictIfIdentified()
    {
        var gateKey = _client.Mirror.GateContextKey;
        if (gateKey is null || _diagnostics.Snapshot().ParkingConflict is null)
        {
            return;
        }

        _logger.LogInformation("GSX identified the parking {Gate} — parking conflict cleared", gateKey);
        _diagnostics.UpdateParkingConflict(null);
    }

    private void OnReadinessChanged(GsxReadiness readiness)
    {
        _eventLog.Record("gsx-readiness", new { readiness = readiness.ToString(), capabilities = _client.Capabilities });
        PublishDiagnostics();
    }

    /// <summary>Keys confirmed present in live GSX 4 sessions (2026-08-02) that this client
    /// deliberately does not consume — logged at Debug, not Warning.</summary>
    internal static readonly HashSet<string> KnownIgnoredKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        // "simBrief" (camelCase) is the inherited flight-plan summary. Its lowercase twin
        // "simbrief" — the reload status {status, error, gen} — is mirrored since 2026-12-08
        // (GsxStateMirror, exact case) and never reaches this list.
        // "aircraft" was missing until 2026-12-08: the manual lists it among the inherited
        // status-page keys (4.1.2 p.271 snapshot example, p.273 §8.6) and it logged as a
        // "protocol addition?". The list now holds every documented key the mirror does not
        // read — GsxStateEntryCoverageTests keeps the two in step with the manual (the
        // list is internal for that test only).
        "state", "stateText", "aircraft", "airline", "commandIcons", "commandIconsSvg", "simBrief",
        "statusHtml", "settings", "search", "gateProperties", "operators", "receipt",
        // "prompts" (plural) is a channel and a capability in the manual (4.1.2 p.270 §6-§7),
        // not a state key — it stays here only so a build that does send it logs at Debug.
        "billing", "prompts",
        // "prompt" (singular) arrived in the 2026-09-28 EDDN bundle (ticket t-20260929-1933)
        // next to the hello capability "prompts". It is GSX's pending text-input request
        // (manual 4.1.2 p.274 §8.10: null, or {kind, gen, title, description, default,
        // maxLength}; answered with input.submit / input.cancel) — not the door action prompt
        // DISABLE_DOORS_MSG hides during catering. Known, still not consumed.
        "prompt",
    };

    /// <summary>First-flight telemetry: a state key the mirror does not consume, reported once
    /// per key so a protocol addition is noticed in the smoke-test log.</summary>
    private void OnUnknownKey(string key)
    {
        lock (_reportedUnknownKeys)
        {
            if (!_reportedUnknownKeys.Add(key))
            {
                return;
            }
        }

        if (KnownIgnoredKeys.Contains(key))
        {
            _logger.LogDebug("GSX state key '{Key}' present (known, deliberately unconsumed)", key);
        }
        else
        {
            _logger.LogWarning("GSX state model carries key '{Key}' this client does not consume — protocol addition?", key);
        }
    }

    /// <summary>First-flight telemetry: semantic state strings outside the documented set,
    /// reported once per value.</summary>
    private void ReportUnknownSemanticStates()
    {
        foreach (var service in _client.Mirror.Services.Values)
        {
            if (service.State != GsxServiceState.Unknown || string.IsNullOrEmpty(service.SemanticState))
            {
                continue;
            }

            lock (_reportedUnknownStates)
            {
                if (!_reportedUnknownStates.Add(service.SemanticState))
                {
                    continue;
                }
            }
            _logger.LogWarning(
                "GSX service {Service} reports undocumented semantic state '{State}'",
                service.Id,
                service.SemanticState);
        }
    }

    private void PublishDiagnostics()
    {
        var mirror = _client.Mirror;
        // Stage carries the lifecycle latch — the raw mirror state regresses to "available"
        // after quick services finish, and status surfaces must not (issue #29).
        var cycles = _lifecycle.SnapshotCycles();
        _diagnostics.Update(new GsxDiagnosticsSnapshot(
            _client.Readiness.ToString(),
            [.. _client.Capabilities],
            mirror.AirportIcao,
            mirror.GateContextKey,
            mirror.StartupSid,
            mirror.MenuShown,
            mirror.Menu?.Title,
            mirror.Menu?.Entries ?? [],
            [.. mirror.Services.Values.Select(service => new GsxServiceView(
                service.Id,
                service.DisplayName,
                service.SemanticState,
                service.State.ToString(),
                service.CanTrigger,
                service.Waiting,
                service.ProgressText,
                GsxServiceStageProjector.Project(
                    service,
                    cycles.TryGetValue(service.Id, out var cycle) ? cycle : default)))],
            [])
        {
            AutomationPhase = _automation.Phase.ToString(),
            MenuDisabled = mirror.Menu?.Disabled ?? [],
            GateRequest = _gateSelection.RequestedGate is null
                ? null
                : $"{_gateSelection.RequestedGate}: {_gateSelection.Status} — {_gateSelection.StatusDetail}",
        });
    }

    private void OnSidChanged(string? oldSid, string? newSid)
    {
        // Engine restart: cached context is gone. Service cycles keep their latches — the next
        // snapshot re-syncs states and the idempotent processing avoids duplicate events.
        _logger.LogWarning("Couatl engine restarted (sid {Old} -> {New}); cached GSX context invalidated", oldSid, newSid);
        _eventLog.Record("gsx-engine-restarted", new { oldSid, newSid });
    }

    private void OnServiceEvent(string serviceId, GsxServiceLifecycleEvent lifecycleEvent)
    {
        // dutyDayOpen (2026-12-19, telemetry): was a duty day open at this service event —
        // the boarding start is where a leg without a day shows first.
        _eventLog.Record("gsx-service", new
        {
            service = serviceId,
            @event = lifecycleEvent.ToString(),
            dutyDayOpen = _day?.Snapshot().View?.Active,
        });
        _diagnostics.RecordHandlerEvent(
            new GsxHandlerEventView(DateTimeOffset.UtcNow, serviceId, lifecycleEvent.ToString()));

        if (lifecycleEvent == GsxServiceLifecycleEvent.CompletedEmpty)
        {
            // rc.21, DH: GSX says "complete", the cabin is empty and the boarding sync could
            // seat nobody. Not counted as done.
            var shortfall = _boardingShortfall?.Current;
            _logger.LogWarning(
                "GSX shows {Service} complete but no passengers are on board ({OnBoard} of {Booked} booked) - boarding stays open: request it again or skip it",
                serviceId, shortfall?.OnBoard, shortfall?.Booked);
            _eventLog.Record("boarding.no-passengers", new { booked = shortfall?.Booked, onBoard = shortfall?.OnBoard });
        }
    }
}
