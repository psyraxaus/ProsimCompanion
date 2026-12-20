using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Protocol;

namespace ProsimCompanion.Gsx.Automation;

/// <summary>What one departure service's cycle has observably reached this turnaround, from the
/// lifecycle tracker: <c>Called</c> is a CONFIRMED call (GSX visibly picked the request up) —
/// a trigger merely sent is the sequencer's <c>awaitingConfirmation</c> input instead.</summary>
/// <param name="Aborted">The pilot aborted the service in GSX before it started and nobody
/// has called it again (rc.20, CC).</param>
/// <param name="RequestedSinceUtc">When GSX took the request, while it is only requested
/// (rc.20, CD); else null.</param>
public readonly record struct DepartureCycleView(
    bool Called,
    bool ReachedRequested,
    bool ReachedActive,
    bool Completed,
    bool Aborted = false,
    DateTimeOffset? RequestedSinceUtc = null,
    bool NoPassengers = false);

/// <summary>One evaluation's outcome: at most ONE service to trigger now (GSX drops rapid-fire
/// requests — dispatch is strictly one confirmed call at a time), services holding and skipped
/// with reasons, and overall completion.</summary>
/// <param name="HeldAtTurn">The pre-held steps whose turn has come (issue #166): nothing
/// earlier owns the cursor, the plan gate and the activation rule are satisfied, and only the
/// shell's situational hold stands between the step and its trigger. The de-icing policy
/// evaluates (and the captain's question is re-asked) when the DeIce step first appears here.</param>
public sealed record DeparturePlan(
    string? Trigger,
    string? TriggerReason,
    IReadOnlyList<(string ServiceId, string Reason)> Holds,
    IReadOnlyList<(string ServiceId, string Reason)> Skipped,
    bool AllDone,
    IReadOnlyList<string>? HeldAtTurn = null)
{
    public IReadOnlyList<string> HeldAtTurn { get; init; } = HeldAtTurn ?? [];
}

/// <summary>
/// Pure departure sequencing — the Prosim2GSX cursor model. The ordered step list is walked
/// front to back: settled steps (completed, skipped, or already running) are passed over, and
/// the first unsettled step is the <b>cursor</b>, the only step that may trigger this
/// evaluation. Its activation rule is a predicate over the nearest earlier <i>called</i> step's
/// observed GSX state (<c>AfterAllCompleted</c> scans everything earlier), so concurrency is
/// per-service: an <c>AfterCalled</c> chain dispatches one confirmed call after another a few
/// seconds apart while GSX runs them side by side — never a rapid-fire burst, which GSX
/// silently drops (round-7 smoke test: five simultaneous triggers, only Cleaning ran).
/// <c>Manual</c> parks the cursor until the service is called externally or forced (INT/RAD /
/// web); <c>forceNext</c> bypasses the activation rule — but never the flight-plan gate.
/// <c>preSkip</c> lets the shell retire a not-yet-running step from live aircraft data (the
/// tankering skip, #117) — it is answered before the cursor is assigned, so the next step
/// takes the turn in the same evaluation. <c>preHold</c> (2026-09-19, refuel-on-confirmation)
/// parks a not-yet-running step WITHOUT taking the cursor: the step is transparent to the
/// activation predicates (the next step runs as if it were not there) but counts as
/// unsettled, so an <c>AfterAllCompleted</c> barrier still waits for it. That is the
/// real-world shape — catering and cleaning proceed while the captain decides the fuel;
/// boarding waits for the truck. Two more steps wait the same way since rc.20 (CC): a step
/// the pilot <b>aborted in GSX</b> is not called again by the sequencer (the abort was on
/// purpose) and waits for the crew's own call, and a completed step the shell reports as
/// <c>incomplete</c> (Refueling that ended short of the block fuel) stays open.
/// </summary>
public static class DepartureSequencer
{
    private const string PlanHoldReason = "waiting for a flight plan (SimBrief OFP import or MCDU FMS plan)";

    /// <summary>Hold reason of a step the pilot aborted in GSX. Probed by
    /// <c>gsx-service-aborted-rc20</c> — keep the wording stable.</summary>
    /// <summary>Skip reason of a step the pilot skipped (rc.20, CD). Probed by
    /// <c>gsx-service-stuck-rc20</c> — keep the wording stable.</summary>
    internal const string PilotSkipReason = "skipped by the pilot — GSX not touched";

    internal const string NoPassengersHoldReason =
        BoardingPaxRule.DetailStart + " — GSX shows boarding complete; waiting for your call (request boarding again, or Skip); other services continue";

    internal const string AbortedHoldReason =
        GsxStuckServiceRule.AbortedDetailStart + " — waiting for your call (voice, the web button or the GSX menu); other services continue";

    public static DeparturePlan Next(
        IReadOnlyList<DepartureServiceStep> steps,
        IReadOnlyDictionary<string, GsxServiceInfo> services,
        Func<string, DepartureCycleView> cycle,
        string? awaitingConfirmation,
        bool flightPlanAvailable,
        bool requireOfp,
        bool isTurnaround,
        bool forceNext,
        bool isCompanyHub = false,
        TimeSpan? plannedFlightDuration = null,
        Func<string, string?>? preSkip = null,
        Func<string, string?>? preHold = null,
        Func<string, string?>? incomplete = null,
        Func<string, bool>? pilotSkip = null)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(cycle);

        // Defensive: a duplicated order (mis-merged settings) must never double-run a service.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = steps
            .Where(s => !string.IsNullOrWhiteSpace(s.Service) && seen.Add(s.Service))
            .ToList();

        var holds = new List<(string, string)>();
        var skipped = new List<(string, string)>();
        var heldAtTurn = new List<string>();
        string? trigger = null;
        string? triggerReason = null;

        // "Previous service" for the activation predicates: the nearest earlier step that was
        // actually called (skipped steps are transparent — legacy `IsSkipped == true` escape).
        Previous? prev = null;
        var allEarlierSettled = true; // every earlier step completed or skipped (the barrier)
        var settled = 0;
        var cursorSeen = false;

        foreach (var step in ordered)
        {
            var id = step.Service;

            if (step.Activation == GsxServiceActivation.Skip)
            {
                skipped.Add((id, "activation is Skip"));
                settled++;
                continue;
            }

            if (step.Constraint == GsxServiceConstraint.FirstLeg && isTurnaround)
            {
                skipped.Add((id, "first-leg only (this is a turnaround)"));
                settled++;
                continue;
            }

            if (step.Constraint == GsxServiceConstraint.TurnAround && !isTurnaround)
            {
                skipped.Add((id, "turnaround only (this is the first leg)"));
                settled++;
                continue;
            }

            if (step.Constraint == GsxServiceConstraint.CompanyHub && !isCompanyHub)
            {
                skipped.Add((id, "company-hub only (this airport is not a configured hub)"));
                settled++;
                continue;
            }

            if (step.Constraint == GsxServiceConstraint.NonCompanyHub && isCompanyHub)
            {
                skipped.Add((id, "non-hub only (this airport is a configured hub)"));
                settled++;
                continue;
            }

            // Per-service minimum flight time (Prosim2GSX parity): a short hop skips the
            // service. Unknown duration never skips — no data, no skip.
            if (step.MinimumFlightMinutes > 0
                && plannedFlightDuration is { } duration
                && duration < TimeSpan.FromMinutes(step.MinimumFlightMinutes))
            {
                skipped.Add((id, $"planned flight {(int)duration.TotalMinutes} min is under the {step.MinimumFlightMinutes} min minimum"));
                settled++;
                continue;
            }

            if (!services.TryGetValue(id, out var info))
            {
                skipped.Add((id, "not offered by GSX for this aircraft/gate"));
                settled++;
                continue;
            }

            if (info.State == GsxServiceState.NotAvailable)
            {
                skipped.Add((id, "unavailable"));
                settled++;
                continue;
            }

            if (info.State == GsxServiceState.Bypassed)
            {
                skipped.Add((id, "bypassed"));
                settled++;
                continue;
            }

            // "Skip <service>" (rc.20, CD): the pilot's own note, for a step that GSX never
            // got going (stuck on its way) or that was aborted. Settled like every skip; an
            // ACTIVE service is really being done and is never skipped this way.
            if (info.State != GsxServiceState.Active && pilotSkip?.Invoke(id) == true)
            {
                skipped.Add((id, PilotSkipReason));
                settled++;
                continue;
            }

            var view = cycle(id);
            var mirrorRunning = info.State is GsxServiceState.Requested or GsxServiceState.Active or GsxServiceState.Completed;
            if (view.Completed)
            {
                // Completed for GSX, but not for the aircraft (rc.20, CC: Refueling ended short
                // of the block fuel). The step stays open like a pre-held one: transparent to
                // the activation rules, not settled, never called again by the sequencer.
                if (info.State is not (GsxServiceState.Requested or GsxServiceState.Active)
                    && incomplete?.Invoke(id) is { } incompleteReason)
                {
                    holds.Add((id, incompleteReason));
                    allEarlierSettled = false;
                    continue;
                }

                settled++;
                prev = Previous.Done;
                continue;
            }

            // GSX shows the boarding complete with nobody on board (rc.21, DH): not done, and
            // the sequencer does not call it again. Held like an aborted step; the crew
            // requests boarding again or skips it. Before the "running" test: GSX keeps the
            // state completed, and a step that only "runs" has no row with a Skip button.
            if (view.NoPassengers && info.State is not (GsxServiceState.Requested or GsxServiceState.Active))
            {
                holds.Add((id, NoPassengersHoldReason));
                allEarlierSettled = false;
                continue;
            }

            // Running or confirmed-called (by us, or externally via the GSX menu/EFB): the
            // cursor moves past it — its cycle finishes on its own; later steps gate on it.
            if (mirrorRunning || (view.Called && !view.Completed))
            {
                prev = new Previous(
                    ReachedRequested: view.ReachedRequested || mirrorRunning,
                    ReachedActive: view.ReachedActive || info.State is GsxServiceState.Active or GsxServiceState.Completed,
                    Completed: false);
                allEarlierSettled = false;
                continue;
            }

            // Situational skip decided by the shell from live aircraft data (issue #117:
            // Refueling when the FOB already covers the plan — tankering). Only a step that
            // is NOT already running can be skipped this way; a skipped step is transparent
            // to the activation predicates like every other skip, so the cursor moves on.
            if (preSkip?.Invoke(id) is { } preSkipReason)
            {
                skipped.Add((id, preSkipReason));
                settled++;
                continue;
            }

            // Aborted by the pilot in GSX (rc.20, CC): the sequencer does not call it again.
            // Transparent and unsettled like a pre-hold; the crew's call (or a skip the shell
            // decides above, e.g. tankering) ends the wait.
            if (view.Aborted)
            {
                holds.Add((id, AbortedHoldReason));
                allEarlierSettled = false;
                continue;
            }


            // Situational hold decided by the shell (2026-09-19: Refueling waits for the
            // crew's fuel confirmation). Transparent to the activation predicates — the
            // next step takes the turn as if this one were absent — but NOT settled, so an
            // AfterAllCompleted barrier (boarding) still waits for it. Force-next does not
            // bypass it: the confirmation is an explicit crew action with its own phrases.
            if (preHold?.Invoke(id) is { } preHoldReason)
            {
                holds.Add((id, preHoldReason));

                // Its turn has come when nothing earlier owns the cursor and the plan gate and
                // activation rule would let it trigger (issue #166: the de-icing policy runs
                // here, not on the cycle-started edge). Still transparent and unsettled.
                if (!cursorSeen
                    && !(requireOfp && !flightPlanAvailable)
                    && EvaluateActivation(step.Activation, prev, allEarlierSettled, forceNext) is null)
                {
                    heldAtTurn.Add(id);
                }

                allEarlierSettled = false;
                continue;
            }

            if (cursorSeen)
            {
                continue; // a step already owns the turn; the rest wait behind it
            }
            cursorSeen = true;

            // A trigger for this service is in flight and GSX has not visibly picked it up yet
            // — hold here; the dispatcher confirms or times out and retries.
            if (awaitingConfirmation is not null && awaitingConfirmation.Equals(id, StringComparison.OrdinalIgnoreCase))
            {
                holds.Add((id, "trigger sent — waiting for GSX to confirm"));
                continue;
            }

            if (requireOfp && !flightPlanAvailable)
            {
                holds.Add((id, PlanHoldReason));
                continue;
            }

            var gate = EvaluateActivation(step.Activation, prev, allEarlierSettled, forceNext);
            if (gate is not null)
            {
                holds.Add((id, gate));
                continue;
            }

            if (info.State != GsxServiceState.Callable)
            {
                holds.Add((id, $"state {info.State} — waiting"));
                continue;
            }

            if (!info.CanTrigger)
            {
                holds.Add((id, "callable but not triggerable yet"));
                continue;
            }

            trigger = id;
            triggerReason = forceNext
                ? "forced ahead of its activation rule (INT/RAD / web)"
                : $"next in departure order ({step.Activation})";
        }

        // A cycle never closes behind a closed flight-plan gate: seeded completions with no
        // plan loaded (a restart at the gate before the next SimBrief import, EHAM 2026-11-01)
        // would otherwise report "all departure services completed" for a leg that has not begun.
        var allDone = settled == ordered.Count && !(requireOfp && !flightPlanAvailable);
        return new DeparturePlan(trigger, triggerReason, holds, skipped, allDone, heldAtTurn);
    }

    /// <summary>Null = the activation rule is satisfied; otherwise the hold reason. The first
    /// called step has no previous service and is always satisfied (except Manual).</summary>
    private static string? EvaluateActivation(
        GsxServiceActivation activation,
        Previous? prev,
        bool allEarlierSettled,
        bool forceNext)
    {
        if (forceNext)
        {
            return null;
        }

        return activation switch
        {
            GsxServiceActivation.Manual => "waiting for a manual call (INT/RAD, web button, or the GSX menu)",
            GsxServiceActivation.Voice => "awaiting your call — say 'request …' (INT/RAD or the web button also work)",
            GsxServiceActivation.AfterRequested when prev is { ReachedRequested: false, Completed: false }
                => "waiting for the previous service to be requested",
            GsxServiceActivation.AfterActive when prev is { ReachedActive: false, Completed: false }
                => "waiting for the previous service to become active",
            GsxServiceActivation.AfterPrevCompleted when prev is { Completed: false }
                => "waiting for the previous service to complete",
            GsxServiceActivation.AfterAllCompleted when !allEarlierSettled
                => "waiting for all earlier services to complete",
            _ => null,
        };
    }

    private readonly record struct Previous(bool ReachedRequested, bool ReachedActive, bool Completed)
    {
        public static Previous Done { get; } = new(true, true, true);
    }
}
