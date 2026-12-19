using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;
using ProsimCompanion.Gsx.Mirror;
using ProsimCompanion.Gsx.Protocol;

namespace ProsimCompanion.Gsx.Automation;

/// <summary>
/// The departure pump's decision function, pure (campaign #78): every gate, in the exact
/// owner-specified order, with no I/O — the shell (<see cref="GsxAutomationService"/>) only
/// gathers inputs and performs the outcome's effects. The gate ORDER is the safety-critical
/// part (resync before sequencing #30, prep before services, plan gate never bypassed by
/// force), so it lives here where a table test can pin it.
/// </summary>
internal static class DepartureAutomationCore
{
    /// <summary>Start source recorded when the Preparation-phase auto-start fires.</summary>
    internal const string AutoStartSource = "auto";

    /// <summary>Start source recorded when a turnaround starts itself (issue #169).</summary>
    internal const string TurnaroundAutoStartSource = "auto-turnaround";

    internal sealed record PumpInputs(
        bool AutomationEnabled,
        bool GsxReady,
        bool ResyncAssessed,
        bool AutoStartOption,
        GsxAutomationPhase Phase,
        bool CycleStarted,
        bool CycleComplete,
        bool PrepComplete,
        bool RequireOfp,
        bool FmsPlanPresent,
        bool OfpImported,
        bool FlightPlanAvailable,
        string? FmsOrigin,
        string? FmsDestination,
        bool Forced,
        string? InFlightServiceId,
        bool IsTurnaround,
        bool IsCompanyHub,
        TimeSpan? EstimatedEnroute,
        IReadOnlyList<DepartureServiceStep> Steps,
        IReadOnlyDictionary<string, GsxServiceInfo> MirrorServices,
        Func<string, DepartureCycleView> Cycle,
        Func<string, string?>? PreSkip = null,
        bool VoiceActivationMode = false,
        Func<string, string?>? PreHold = null,
        TurnaroundStartInputs? Turnaround = null,
        Func<string, string?>? Incomplete = null,
        Func<string, bool>? PilotSkip = null);

    /// <summary>The voiceThenAuto turnaround start (issue #169). All times UTC.</summary>
    /// <param name="Enabled"><c>gsx.groundPrepActivation = voiceThenAuto</c>.</param>
    /// <param name="NextLegOfpLoaded">An OFP other than the one flown in is loaded (new
    /// SimBrief request id, or any OFP after a resync-recovered turnaround).</param>
    /// <param name="ReadySinceUtc">When the conditions first held, as the previous evaluation
    /// reported it (null = they did not hold).</param>
    /// <param name="Now">The evaluation instant.</param>
    /// <param name="Delay"><c>gsx.turnaroundAutoStartDelaySeconds</c>.</param>
    /// <param name="AskFirst"><c>gsx.turnaroundAskFirst</c>.</param>
    /// <param name="QuestionAsked">The FO's question was raised this cycle (ask-first only).</param>
    /// <param name="Declined">The captain declined (or nobody answered) — stay on the voice gate.</param>
    internal sealed record TurnaroundStartInputs(
        bool Enabled,
        bool NextLegOfpLoaded,
        DateTimeOffset? ReadySinceUtc,
        DateTimeOffset Now,
        TimeSpan Delay,
        bool AskFirst,
        bool QuestionAsked,
        bool Declined);

    /// <summary>What one evaluation decided. Effects run in the shell, in this order:
    /// auto-start decision → waiting board (stop) → hold decision → import/diagnostic/pax →
    /// board publish + skip/hold decisions → trigger dispatch → all-done.</summary>
    /// <param name="AutoStartSource">Non-null when this evaluation starts the cycle itself:
    /// <see cref="DepartureAutomationCore.AutoStartSource"/> or
    /// <see cref="TurnaroundAutoStartSource"/>.</param>
    /// <param name="AskTurnaroundStart">Raise the FO's "commence ground services?" question
    /// (ask-first turnaround, conditions settled, not asked yet).</param>
    /// <param name="TurnaroundReadySinceUtc">The settle stamp the shell must remember for the
    /// next evaluation (null = conditions do not hold).</param>
    internal sealed record PumpOutcome(
        bool AutoStarted,
        string? WaitingBoard,
        string? HoldReason,
        bool StartSimbriefImport,
        string? PlanDiagnostic,
        bool ArmPaxTarget,
        DeparturePlan? Plan,
        bool ConsumedForce,
        string? Trigger,
        bool AllDone,
        string? AutoStartSource = null,
        bool AskTurnaroundStart = false,
        DateTimeOffset? TurnaroundReadySinceUtc = null)
    {
        internal static readonly PumpOutcome Idle = new(
            false, null, null, false, null, false, null, false, null, false);
    }

    internal static PumpOutcome Evaluate(PumpInputs inputs)
    {
        if (!inputs.AutomationEnabled || !inputs.GsxReady)
        {
            return PumpOutcome.Idle;
        }

        // Never sequence before the startup resync has assessed prior progress (#30) — the
        // assessment is terminal (it times out if GSX/ProSim never come up), so the hold is
        // bounded.
        if (!inputs.ResyncAssessed)
        {
            return PumpOutcome.Idle with { WaitingBoard = "waiting for the startup state resync" };
        }

        // Voice activation mode (ADR-0006) owns the start: an auto-start here marked the
        // cycle Started, which silently released the prep chain's "commence ground
        // services" hold (2026-08-29 ESSA turnaround — prep and services ran unasked).
        var autoStartSource = !inputs.CycleStarted
            && inputs.AutoStartOption
            && !inputs.VoiceActivationMode
            && inputs.Phase == GsxAutomationPhase.Preparation
                ? AutoStartSource
                : null;

        // voiceThenAuto (issue #169, 2026-10-11 EGCC turnaround): the voice gate is for the
        // cold start; a turnaround with the next leg's plan loaded at the stand starts itself
        // once the conditions have stood for the settle delay — or asks the captain once.
        var turnaround = inputs.Turnaround;
        var turnaroundEligible = turnaround is { Enabled: true, NextLegOfpLoaded: true, Declined: false }
            && !inputs.CycleStarted
            && inputs.IsTurnaround
            && inputs.Phase == GsxAutomationPhase.Preparation;
        var readySince = turnaroundEligible ? (turnaround!.ReadySinceUtc ?? turnaround.Now) : (DateTimeOffset?)null;
        var settled = turnaroundEligible && turnaround!.Now - readySince!.Value >= turnaround.Delay;
        var askTurnaround = false;
        if (settled && autoStartSource is null)
        {
            if (!turnaround!.AskFirst)
            {
                autoStartSource = TurnaroundAutoStartSource;
            }
            else if (!turnaround.QuestionAsked)
            {
                askTurnaround = true;
            }
        }

        var autoStarted = autoStartSource is not null;
        var started = inputs.CycleStarted || autoStarted;

        if (!started || inputs.CycleComplete
            || inputs.Phase is not (GsxAutomationPhase.Preparation or GsxAutomationPhase.SessionStart))
        {
            return PumpOutcome.Idle with
            {
                AutoStarted = autoStarted,
                AutoStartSource = autoStartSource,
                AskTurnaroundStart = askTurnaround,
                TurnaroundReadySinceUtc = readySince,
                WaitingBoard = inputs.CycleComplete ? null : "departure sequence not started",
            };
        }

        // Order (owner-specified): reposition → GPU/chocks → jetway/stairs must all finish
        // before any departure service is called.
        if (!inputs.PrepComplete)
        {
            return PumpOutcome.Idle with
            {
                AutoStarted = autoStarted,
                AutoStartSource = autoStartSource,
                WaitingBoard = "ground preparation running",
                HoldReason = "waiting for ground preparation to complete",
            };
        }

        // Flight plan = SimBrief OFP imported into the EFB, OR a plan the PILOT loaded in the
        // MCDU. The SimBrief importer only runs AFTER the MCDU plan is detected — never on its
        // own (round-5 smoke test: the auto-import satisfied the plan gate two seconds after
        // ground prep, before the pilot had loaded anything).
        var startImport = inputs.FmsPlanPresent && !inputs.OfpImported && inputs.RequireOfp;
        var planDiagnostic = !inputs.FlightPlanAvailable && inputs.RequireOfp
            ? "none detected — simbriefImported=" + inputs.OfpImported
                + $", fmsOrigin='{inputs.FmsOrigin ?? ""}', fmsDestination='{inputs.FmsDestination ?? ""}'"
            : null;

        var plan = DepartureSequencer.Next(
            inputs.Steps,
            inputs.MirrorServices,
            inputs.Cycle,
            inputs.InFlightServiceId,
            inputs.FlightPlanAvailable,
            inputs.RequireOfp,
            inputs.IsTurnaround,
            inputs.Forced,
            inputs.IsCompanyHub,
            inputs.EstimatedEnroute,
            inputs.PreSkip,
            inputs.PreHold,
            inputs.Incomplete,
            inputs.PilotSkip);

        return new PumpOutcome(
            AutoStarted: autoStarted,
            WaitingBoard: null,
            HoldReason: null,
            StartSimbriefImport: startImport,
            PlanDiagnostic: planDiagnostic,
            // Arm, and keep asserting, only while Boarding has not been called (2026-12-09):
            // once GSX is boarding, the count in its LVAR is GSX's own to keep.
            ArmPaxTarget: inputs.FlightPlanAvailable && !BoardingCalled(inputs.MirrorServices),
            Plan: plan,
            ConsumedForce: inputs.Forced,
            Trigger: inputs.InFlightServiceId is null ? plan.Trigger : null,
            AllDone: plan.AllDone,
            AutoStartSource: autoStartSource);
    }

    /// <summary>True once GSX shows Boarding as requested, running or done this cycle.</summary>
    internal static bool BoardingCalled(IReadOnlyDictionary<string, GsxServiceInfo> services)
        => services.TryGetValue(GsxServiceIds.Boarding, out var boarding)
            && boarding.State is GsxServiceState.Requested or GsxServiceState.Active or GsxServiceState.Completed;
}
