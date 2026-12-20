using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Protocol;

namespace ProsimCompanion.Gsx.Services;

/// <summary>Once-per-cycle lifecycle notifications derived from mirror state edges.</summary>
public enum GsxServiceLifecycleEvent
{
    Requested,
    Active,
    Completed,

    /// <summary>The pilot aborted the service in GSX before it started (rc.20, CC): GSX shows
    /// the message "&lt;Service&gt; aborted" and the service goes from requested back to available.
    /// The cycle is open again; nothing was done. Fired once per abort.</summary>
    Aborted,

    /// <summary>GSX reports the boarding complete and not one booked passenger is on board
    /// (rc.21, DH) after the boarding sync had its chance to seat the passengers
    /// (<see cref="CompletedNow"/>). Not a completion: the cycle is open again and no consumer
    /// of <see cref="Completed"/> acts. Fired once.</summary>
    CompletedEmpty,

    /// <summary>GSX reports the boarding complete with nobody on board (rc.21, DH: "Complete
    /// now" in the GSX menu on a boarding that had no active phase). The boarding sync seats
    /// every booked passenger at once and answers with
    /// <see cref="GsxServiceLifecycleTracker.BoardingSeated"/>; then <see cref="Completed"/>
    /// fires, or <see cref="CompletedEmpty"/> when nobody could be seated. Fired once.</summary>
    CompletedNow,
}

/// <summary>
/// Turns raw mirror service states into reliable once-per-cycle lifecycle events, implementing
/// the predecessor's hard-won edge rules (docs/integrations/gsx-remote-api.md §4.3):
///
/// - notifications latch — each of Requested/Active/Completed fires at most once per cycle;
/// - <b>return-to-available = completed</b>: quick services (Water/Lavatory/Cleaning, and
///   refuel-adjacent behaviour) go performing → available with no completed edge — `available`
///   after was-active counts as completed, or "after all services" gating never fires;
/// - a `completed` reading without an observed active phase still completes (the active edge was
///   missed — latch was-active first);
/// - re-running the same states is idempotent, which is exactly what the periodic reconcile tick
///   does to catch missed edges;
/// - a service vanishing from the mirror (aircraft/sim change) resets its cycle;
/// - <b>an abort is not a completion</b> (rc.20, CC; ESSA 2026-12-18: the pilot aborted a stuck
///   catering and a stuck refuelling, the wire showed the message "Catering aborted" and
///   70–130 ms later the state 4 → 1, and the return-to-available rule above reported both
///   as Completed — "refueling complete, 4.2 tonnes on board" with no fuel added). A service
///   that was requested, never active, and returns to available within
///   <see cref="AbortMessageWindow"/> of its "aborted" message fires <c>Aborted</c> and its
///   cycle opens again. An abort of an ACTIVE service was not observed: it keeps the old rule;
/// - <b>a second run opens a new cycle</b> (rc.20, CC): Requested or Active after a completion
///   that was followed by a settled reading fires the edges again (the same flight: the
///   refuelling asked for again after the abort showed "Active" but never a second
///   "Completed", and the old completion still counted).
///
/// Driven from the WebSocket receive path; events fire on that thread.
/// </summary>
public sealed class GsxServiceLifecycleTracker : IGsxServiceLifecycleView
{
    private readonly ILogger<GsxServiceLifecycleTracker> _logger;
    private readonly BoardingEvidenceStore? _boarding;
    private readonly object _gate = new();
    private readonly Dictionary<string, ServiceCycle> _cycles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _abortNotes = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _time;

    /// <summary>How long an "aborted" message counts for the state change that follows it
    /// (observed gap: 70–130 ms; the reconcile tick is slower than that).</summary>
    internal static readonly TimeSpan AbortMessageWindow = TimeSpan.FromSeconds(15);

    /// <param name="boarding">The Core store this tracker publishes the boarding cycle's
    /// evidence to (review 2026-11-05: one definition of "boarding started" for the gate
    /// monitor and the walkaround); null in tests that need none.</param>
    public GsxServiceLifecycleTracker(ILogger<GsxServiceLifecycleTracker> logger, BoardingEvidenceStore? boarding = null, TimeProvider? time = null)
        : this(logger, boarding, time, null, null)
    {
    }

    /// <param name="paxCheck">The passenger check behind a completed boarding (rc.21, DH);
    /// null = no check, a completed boarding counts as before.</param>
    /// <param name="boardingShortfall">The Core store the First Officer's advisory reads.</param>
    public GsxServiceLifecycleTracker(
        ILogger<GsxServiceLifecycleTracker> logger,
        BoardingEvidenceStore? boarding,
        TimeProvider? time,
        Sync.IBoardingPaxCheck? paxCheck,
        BoardingShortfallStore? boardingShortfall)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _boarding = boarding;
        _time = time ?? TimeProvider.System;
        _paxCheck = paxCheck;
        _boardingShortfallStore = boardingShortfall;
    }

    private readonly Sync.IBoardingPaxCheck? _paxCheck;
    private readonly BoardingShortfallStore? _boardingShortfallStore;
    private BoardingShortfall? _boardingShortfall;

    /// <summary>How long the boarding sync has to answer a
    /// <see cref="GsxServiceLifecycleEvent.CompletedNow"/> before the empty cabin counts.</summary>
    internal static readonly TimeSpan SeatingTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The boarding sync's answer to <see cref="GsxServiceLifecycleEvent.CompletedNow"/>
    /// (rc.21, DH): how many passengers it seated. More than none: the boarding is complete
    /// and <see cref="GsxServiceLifecycleEvent.Completed"/> fires for every consumer. None:
    /// the safety net - <see cref="GsxServiceLifecycleEvent.CompletedEmpty"/>, boarding stays
    /// open. An answer that nobody waits for does nothing.</summary>
    public void BoardingSeated(int seated)
    {
        List<(string Id, GsxServiceLifecycleEvent Event)> toFire = [];
        lock (_gate)
        {
            if (!_cycles.TryGetValue(GsxServiceIds.Boarding, out var cycle) || cycle.SeatingSinceUtc is null)
            {
                return;
            }

            cycle.SeatingSinceUtc = null;
            if (seated > 0)
            {
                cycle.WasActive = true;
                cycle.CompletedNotified = true;
                toFire.Add((GsxServiceIds.Boarding, GsxServiceLifecycleEvent.Completed));
            }
            else
            {
                MarkEmpty(GsxServiceIds.Boarding, cycle, toFire);
            }
        }

        PublishBoarding();
        Fire(toFire);
    }

    /// <summary>Caller holds <see cref="_gate"/>: the boarding does not count, the cycle opens
    /// again (no called / requested / active latch).</summary>
    private void MarkEmpty(string id, ServiceCycle cycle, List<(string Id, GsxServiceLifecycleEvent Event)> toFire)
    {
        cycle.NoPassengers = true;
        cycle.SeatingSinceUtc = null;
        cycle.WasCalled = false;
        cycle.RequestedNotified = false;
        cycle.WasActive = false;
        cycle.ActiveNotified = false;
        toFire.Add((id, GsxServiceLifecycleEvent.CompletedEmpty));
    }

    private void Fire(List<(string Id, GsxServiceLifecycleEvent Event)> toFire)
    {
        foreach (var (id, lifecycleEvent) in toFire)
        {
            _logger.LogInformation("GSX service {Service}: {Event}", id, lifecycleEvent);
            try
            {
                ServiceEvent?.Invoke(id, lifecycleEvent);
            }
            catch (Exception ex)
            {
                // A consumer failure must never break edge processing for other services.
                _logger.LogError(ex, "GSX service lifecycle handler for {Service} threw", id);
            }
        }
    }

    /// <summary>The passenger check behind a boarding GSX shows complete (rc.21, DH); caller
    /// holds <see cref="_gate"/>. True = nobody is on board: the completion does not count
    /// yet. The first time <see cref="GsxServiceLifecycleEvent.CompletedNow"/> fires and the
    /// boarding sync seats the booked passengers (<see cref="BoardingSeated"/>). With no
    /// answer in <see cref="SeatingTimeout"/> and the cabin still empty, the safety net:
    /// <see cref="GsxServiceLifecycleEvent.CompletedEmpty"/>. After that the reading is
    /// checked again on each pass, and the completion counts when passengers are on board.</summary>
    private bool HoldEmptyBoarding(string id, ServiceCycle cycle, List<(string Id, GsxServiceLifecycleEvent Event)> toFire)
    {
        if (_paxCheck is null || !id.Equals(GsxServiceIds.Boarding, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        BoardingShortfall? shortfall;
        try
        {
            shortfall = _paxCheck.Empty();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Boarding passenger check failed - the completion counts as before");
            shortfall = null;
        }

        if (shortfall is null)
        {
            cycle.NoPassengers = false;
            cycle.SeatingSinceUtc = null;
            return false;
        }

        _boardingShortfall = shortfall;
        if (cycle.NoPassengers)
        {
            return true;
        }

        var now = _time.GetUtcNow();
        if (cycle.SeatingSinceUtc is not { } since)
        {
            cycle.SeatingSinceUtc = now;
            toFire.Add((id, GsxServiceLifecycleEvent.CompletedNow));
        }
        else if (now - since >= SeatingTimeout)
        {
            MarkEmpty(id, cycle, toFire);
        }

        return true;
    }

    /// <summary>The service a GSX message says was aborted ("Catering aborted" → "Catering"),
    /// or null. GSX writes the message in English; another wording is not recognised, and the
    /// abort then counts as before.</summary>
    internal static string? AbortedServiceName(string? message)
    {
        const string Suffix = " aborted";
        var text = message?.Trim().TrimEnd('.', '!');
        return text is { Length: > 8 } && text.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase)
            ? text[..^Suffix.Length].Trim()
            : null;
    }

    /// <summary>A message GSX shows on screen (the mirror's "message" entry). Only an
    /// "&lt;Service&gt; aborted" message is kept, for <see cref="AbortMessageWindow"/>.</summary>
    public void NoteMessage(string? message)
    {
        if (AbortedServiceName(message) is not { Length: > 0 } name)
        {
            return;
        }

        lock (_gate)
        {
            _abortNotes[name] = _time.GetUtcNow();
        }

        _logger.LogInformation("GSX message: {Service} aborted", name);
    }

    /// <summary>True (and the note is used up) when a fresh "aborted" message names this service
    /// by its id or its display name. Call under the gate.</summary>
    private bool TakeAbortNote(GsxServiceInfo info)
    {
        var now = _time.GetUtcNow();
        foreach (var name in new[] { info.Id, info.DisplayName })
        {
            if (!string.IsNullOrEmpty(name) && _abortNotes.Remove(name, out var at) && now - at <= AbortMessageWindow)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Raised once per (service, event) per cycle, on the caller's thread.</summary>
    public event Action<string, GsxServiceLifecycleEvent>? ServiceEvent;

    /// <summary>Marks that the automation itself triggered this service — completion is then
    /// accepted even if the active phase was never observed.</summary>
    public void MarkCalled(string serviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);
        lock (_gate)
        {
            GetCycle(serviceId).WasCalled = true;
        }

        PublishBoarding();
    }

    /// <summary>Publishes the boarding cycle's facts to the Core store after any change to the
    /// cycles — the one place the gate monitor's and the walkaround's "boarding started" come from.</summary>
    private void PublishBoarding()
    {
        if (_boardingShortfallStore is not null)
        {
            BoardingShortfall? shortfall;
            lock (_gate)
            {
                shortfall = _cycles.TryGetValue(GsxServiceIds.Boarding, out var boardingCycle) && boardingCycle.NoPassengers
                    ? _boardingShortfall
                    : null;
            }

            if (!Equals(_boardingShortfallStore.Current, shortfall))
            {
                _boardingShortfallStore.Set(shortfall);
            }
        }

        if (_boarding is null)
        {
            return;
        }

        BoardingEvidence evidence;
        lock (_gate)
        {
            evidence = _cycles.TryGetValue(GsxServiceIds.Boarding, out var cycle)
                ? new BoardingEvidence(
                    Started: cycle.WasCalled || cycle.RequestedNotified || cycle.WasActive || cycle.CompletedNotified,
                    Observed: !cycle.Seeded && (cycle.WasCalled || cycle.WasActive || cycle.CompletedNotified),
                    Completed: cycle.CompletedNotified,
                    Seeded: cycle.Seeded)
                : BoardingEvidence.None;
        }

        _boarding.Update(_ => evidence);
    }

    /// <summary>True when the service has completed this cycle (explicitly or via the
    /// return-to-available rule).</summary>
    public bool IsCompleted(string serviceId)
    {
        lock (_gate)
        {
            return _cycles.TryGetValue(serviceId, out var cycle) && cycle.CompletedNotified;
        }
    }

    /// <summary>True when the automation has called this service and its cycle has not yet
    /// completed — the sequencer must not re-trigger it (GSX keeps quick services "callable"
    /// while they run, so callable alone means nothing once called).</summary>
    public bool IsPending(string serviceId)
    {
        lock (_gate)
        {
            return _cycles.TryGetValue(serviceId, out var cycle)
                && cycle.WasCalled
                && !cycle.CompletedNotified;
        }
    }

    /// <summary>Point-in-time cycle flags for one service (status-board surface).</summary>
    /// <param name="Aborted">The pilot aborted the service in GSX and nobody has called it
    /// again (rc.20, CC).</param>
    /// <param name="RequestedSinceUtc">When GSX took the request, while the service is requested
    /// and has not been active or completed (rc.20, CD: the "stuck on its way" notice); else null.</param>
    /// <param name="NoPassengers">GSX shows the boarding complete with nobody on board and it
    /// has not been requested again (rc.21, DH).</param>
    public readonly record struct ServiceCycleSnapshot(
        bool Called, bool Requested, bool Active, bool Completed, bool Aborted = false,
        DateTimeOffset? RequestedSinceUtc = null, bool NoPassengers = false);

    /// <summary>Cycle flags for every service seen this turnaround, keyed by service id.</summary>
    public IReadOnlyDictionary<string, ServiceCycleSnapshot> SnapshotCycles()
    {
        lock (_gate)
        {
            return _cycles.ToDictionary(
                pair => pair.Key,
                pair => new ServiceCycleSnapshot(
                    pair.Value.WasCalled,
                    pair.Value.RequestedNotified,
                    pair.Value.WasActive,
                    pair.Value.CompletedNotified,
                    pair.Value.Aborted,
                    pair.Value.RequestedNotified && !pair.Value.WasActive && !pair.Value.CompletedNotified
                        ? pair.Value.RequestedSinceUtc
                        : null,
                    pair.Value.NoPassengers),
                StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Processes the current mirror services. Call on every mirror services update AND
    /// from the periodic reconcile tick (idempotent by design).</summary>
    public void Process(IReadOnlyDictionary<string, GsxServiceInfo> services)
    {
        ArgumentNullException.ThrowIfNull(services);

        List<(string Id, GsxServiceLifecycleEvent Event)> toFire = [];
        List<string> reopened = [];

        lock (_gate)
        {
            // A service dropping out of the mirror means aircraft/sim change — reset its cycle.
            foreach (var known in _cycles.Keys.ToArray())
            {
                if (!services.ContainsKey(known))
                {
                    _cycles.Remove(known);
                }
            }

            foreach (var (id, info) in services)
            {
                var cycle = GetCycle(id);

                // A second run in the same turnaround (rc.20, CC): the completed cycle was seen
                // settled, and GSX now shows the service requested or active again. Start a
                // fresh cycle so its edges fire and the old completion no longer counts.
                // The jetway / stairs toggles keep their one cycle: their states are positions.
                if (cycle.CompletedNotified && cycle.SettledSeen && !GsxServiceIds.IsToggle(id)
                    && info.State is GsxServiceState.Requested or GsxServiceState.Active)
                {
                    cycle = new ServiceCycle { WasCalled = true };
                    _cycles[id] = cycle;
                    reopened.Add(info.Id);
                }
                else if (cycle.CompletedNotified && info.State is not (GsxServiceState.Requested or GsxServiceState.Active))
                {
                    cycle.SettledSeen = true;
                }

                switch (info.State)
                {
                    case GsxServiceState.Requested when !cycle.RequestedNotified:
                        cycle.RequestedNotified = true;
                        cycle.RequestedSinceUtc = _time.GetUtcNow();
                        cycle.Aborted = false;
                        cycle.NoPassengers = false;
                        cycle.SeatingSinceUtc = null;
                        toFire.Add((info.Id, GsxServiceLifecycleEvent.Requested));
                        break;

                    case GsxServiceState.Active when !cycle.ActiveNotified:
                        cycle.Aborted = false;
                        cycle.NoPassengers = false;
                        cycle.SeatingSinceUtc = null;
                        cycle.WasActive = true;
                        cycle.ActiveNotified = true;
                        toFire.Add((info.Id, GsxServiceLifecycleEvent.Active));
                        break;

                    case GsxServiceState.Completed when !cycle.CompletedNotified:
                        if (HoldEmptyBoarding(info.Id, cycle, toFire))
                        {
                            break;
                        }

                        // A completed reading with no observed active phase means the active
                        // edge was missed — reconcile by latching was-active first.
                        cycle.WasActive = true;
                        cycle.CompletedNotified = true;
                        toFire.Add((info.Id, GsxServiceLifecycleEvent.Completed));
                        break;

                    case GsxServiceState.Callable
                        when cycle.RequestedNotified && !cycle.WasActive && !cycle.CompletedNotified
                            && TakeAbortNote(info):
                        // Aborted before it started: not a completion. The cycle opens again
                        // (no called / requested latch), and the mark stays until the next call.
                        cycle.WasCalled = false;
                        cycle.RequestedNotified = false;
                        cycle.Aborted = true;
                        toFire.Add((info.Id, GsxServiceLifecycleEvent.Aborted));
                        break;

                    case GsxServiceState.Callable
                        when (cycle.WasActive || (cycle.WasCalled && cycle.RequestedNotified))
                            && !cycle.CompletedNotified:
                        // Return-to-available = completed (quick services skip the completed
                        // edge). A service we called that reached at least Requested and came
                        // back to available also completed — Water never shows an Active edge,
                        // and without this it re-triggers forever (round-4 smoke test).
                        if (HoldEmptyBoarding(info.Id, cycle, toFire))
                        {
                            break;
                        }

                        cycle.WasActive = true;
                        cycle.CompletedNotified = true;
                        toFire.Add((info.Id, GsxServiceLifecycleEvent.Completed));
                        break;
                }
            }
        }

        PublishBoarding();
        foreach (var id in reopened)
        {
            _logger.LogInformation("GSX service {Service}: requested again after its completion - a new cycle", id);
        }

        Fire(toFire);
    }

    /// <summary>
    /// Seeds a service's cycle as already completed — the startup resync path (issue #30):
    /// after an app restart mid-turnaround the in-memory latches are gone while the work is
    /// done in the world. Deliberately fires NO lifecycle events: a seeded completion is
    /// history, and replaying the Completed edge would re-trigger downstream actions (final
    /// loadsheet, de-ice holdover) that already ran in the previous process. All notified
    /// flags are set so later mirror readings of the same cycle stay silent too.
    /// </summary>
    public void SeedCompleted(string serviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);
        lock (_gate)
        {
            var cycle = GetCycle(serviceId);
            cycle.WasCalled = true;
            cycle.WasActive = true;
            cycle.RequestedNotified = true;
            cycle.ActiveNotified = true;
            cycle.CompletedNotified = true;
            cycle.Seeded = true;
        }

        PublishBoarding();
        _logger.LogInformation("GSX service {Service}: seeded completed (startup resync)", serviceId);
    }

    /// <summary>True when the only evidence of this service's completion is a startup-resync
    /// seed — nothing was observed from GSX this run. Such a completion never refuses the
    /// crew's own call (EHAM 2026-11-01: "request boarding" answered "already completed this
    /// turnaround" after a wrong seed).</summary>
    public bool IsSeededOnly(string serviceId)
    {
        lock (_gate)
        {
            return _cycles.TryGetValue(serviceId, out var cycle) && cycle.Seeded && cycle.CompletedNotified;
        }
    }

    /// <summary>Forgets a seeded completion so the service runs as a fresh cycle; a no-op for
    /// a completion GSX actually reported.</summary>
    public bool Unseed(string serviceId)
    {
        lock (_gate)
        {
            if (!_cycles.TryGetValue(serviceId, out var cycle) || !cycle.Seeded)
            {
                return false;
            }

            _cycles.Remove(serviceId);
        }

        PublishBoarding();
        _logger.LogInformation("GSX service {Service}: seeded completion forgotten — the crew is calling it", serviceId);
        return true;
    }

    /// <summary>Whether ONE service was really called, active or completed this cycle (a seed
    /// does not count) — the "boarding has started" test behind the new-plan cycle reset
    /// (ADR-0019 §6, issue #213): refuel or catering already run for the old plan do not hold
    /// the old leg; a boarding under way does.</summary>
    public bool ObservedProgress(string serviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);
        lock (_gate)
        {
            return _cycles.TryGetValue(serviceId, out var cycle) && !cycle.Seeded
                && (cycle.WasCalled || cycle.WasActive || cycle.CompletedNotified);
        }
    }

    /// <summary>
    /// Starts a fresh cycle for ONE service so its lifecycle edges fire again — the fuel
    /// top-up path (2026-09-19): the crew raises the block fuel after the truck already
    /// completed, and Refueling is ordered a second time in the same turnaround. Without
    /// this the latched Completed flag reports the second run as history: no Active edge for
    /// the refuel sync, no Completed edge for the crew upcall. Callers re-arm immediately
    /// before dispatching the second trigger; the mirror reads Callable at that point (refuel
    /// returns to available), so nothing fires until GSX picks the new request up.
    /// </summary>
    public void RearmCycle(string serviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);
        lock (_gate)
        {
            _cycles.Remove(serviceId);
        }

        PublishBoarding();
        _logger.LogInformation("GSX service {Service}: cycle re-armed for a second run", serviceId);
    }

    /// <summary>Starts a fresh cycle for every service (new turnaround / departure), so the
    /// lifecycle events fire again.</summary>
    public void ResetCycle()
    {
        lock (_gate)
        {
            _cycles.Clear();
        }

        PublishBoarding();
        _logger.LogInformation("GSX service lifecycle cycle reset");
    }

    /// <summary>Resets every cycle except <paramref name="keep"/> — the new-plan reset keeps
    /// the arrival side (deboarding, GPU, jetway) so a still-Completed mirror reading never
    /// replays their edges.</summary>
    public void ResetCycle(IReadOnlySet<string> keep)
    {
        ArgumentNullException.ThrowIfNull(keep);
        lock (_gate)
        {
            foreach (var id in _cycles.Keys.Where(id => !keep.Contains(id)).ToArray())
            {
                _cycles.Remove(id);
            }
        }

        PublishBoarding();
        _logger.LogInformation("GSX service lifecycle cycle reset (departure side; kept {Kept})", string.Join(", ", keep));
    }

    private ServiceCycle GetCycle(string serviceId)
    {
        if (!_cycles.TryGetValue(serviceId, out var cycle))
        {
            cycle = new ServiceCycle();
            _cycles[serviceId] = cycle;
        }
        return cycle;
    }

    private sealed class ServiceCycle
    {
        public bool WasCalled { get; set; }
        public bool WasActive { get; set; }
        public bool RequestedNotified { get; set; }
        public bool ActiveNotified { get; set; }
        public bool CompletedNotified { get; set; }
        public bool Seeded { get; set; }

        /// <summary>When the Requested edge of this cycle was seen.</summary>
        public DateTimeOffset? RequestedSinceUtc { get; set; }

        /// <summary>The pilot aborted the service in GSX; cleared by the next Requested / Active.</summary>
        public bool Aborted { get; set; }

        /// <summary>GSX shows the boarding complete with nobody on board (rc.21, DH); cleared
        /// by the next Requested / Active and when passengers are on board.</summary>
        public bool NoPassengers { get; set; }

        /// <summary>When <see cref="GsxServiceLifecycleEvent.CompletedNow"/> fired and the
        /// boarding sync has not answered yet; else null.</summary>
        public DateTimeOffset? SeatingSinceUtc { get; set; }

        /// <summary>After the completion a reading that was not requested / active was seen:
        /// a later Requested or Active is a second run, not the tail of the first.</summary>
        public bool SettledSeen { get; set; }
    }
}
