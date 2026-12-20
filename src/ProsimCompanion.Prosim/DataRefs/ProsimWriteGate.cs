using System.Collections.Frozen;
using ProsimCompanion.Core.Aircraft;
using ProsimCompanion.Core.Aircraft.Setup;

namespace ProsimCompanion.Prosim.DataRefs;

/// <summary>
/// Code-level allow-list for aircraft writes — the write-safety rule from
/// docs/ARCHITECTURE.md made executable. Every dataref the application may write is listed here
/// explicitly, so widening the write surface is always a deliberate, reviewable code change.
/// Seeded with the ground-operations surface Phase 2 needs; extend alongside each feature.
/// </summary>
public static class ProsimWriteGate
{
    private static readonly FrozenSet<string> AllowedNames = new[]
    {
        // Voice FO flight control check (rc.19): the ECAM F/CTL page button only, as a
        // momentary press. No other ECAM page button is listed.
        ProsimDataRefNames.EcamFctl,

        // Refuel
        ProsimDataRefNames.RefuelFuelTarget.Name,
        ProsimDataRefNames.RefuelFuelTargetKg.Name,
        ProsimDataRefNames.RefuelActive,
        ProsimDataRefNames.RefuelPower,
        ProsimDataRefNames.RefuelRate,
        ProsimDataRefNames.FuelTotal.Name,

        // Ground equipment
        ProsimDataRefNames.GroundPower.Name,
        ProsimDataRefNames.GroundPreconditionedAir.Name,
        ProsimDataRefNames.Chocks.Name,
        ProsimDataRefNames.EfbFwdStairs,
        ProsimDataRefNames.EfbAftStairs,

        // ProSim native-integration flags we own while running
        ProsimDataRefNames.EfbAutoJetway,
        ProsimDataRefNames.EfbAutoDoor,

        // Boarding state (EFB UI tracks it; double "efb." is the real path)
        ProsimDataRefNames.EfbBoardingStatus.Name,

        // SimBrief import flag (written by the OFP importer)
        ProsimDataRefNames.EfbSimbriefPlanImported.Name,

        // Ground-crew upcalls (ADR-0006): momentary MECH call press so the ACP lamp flashes
        // when ground initiates an interphone call. Press-only via PressMomentaryAsync.
        ProsimDataRefNames.OhCallsMech,

        // ProSim's own cabin chime (2026-12-19, option cabin.useProsimChime, off by default):
        // momentary CALLS FWD or AFT press so ProSim's pipeline plays the cabin call chime
        // through ProSim audio. Press-only via PressMomentaryAsync, like the MECH call.
        ProsimDataRefNames.OhCallsFwd,
        ProsimDataRefNames.OhCallsAft,

        // Planning / pax
        ProsimDataRefNames.EfbPlannedFuel.Name,
        ProsimDataRefNames.EfbPlannedCargoKg.Name,
        ProsimDataRefNames.PaxBookedString.Name,
        ProsimDataRefNames.EfbPassengerStatistics,
        ProsimDataRefNames.PaxSeatOccupationString.Name,

        // Loadsheet pipeline (Phase 3): the EFB display slots + the ACARS uplink envelope
        ProsimDataRefNames.EfbPrelimLoadsheet,
        ProsimDataRefNames.EfbFinalLoadsheet.Name,
        ProsimDataRefNames.AocMessageUplink,

        // MCDU INIT B sync (values in TONNES for zfw/block; zfwcg is %MAC)
        ProsimDataRefNames.FmsInitBlock,
        ProsimDataRefNames.FmsInitZfw,
        ProsimDataRefNames.FmsInitZfwcg,

        // FMS PERF TO uplink (Phase 3 performance page)
        ProsimDataRefNames.FmsPerfTakeoffFlaps.Name,
        ProsimDataRefNames.FmsPerfTakeoffFlexTemp.Name,
        ProsimDataRefNames.FmsPerfTakeoffV1.Name,
        ProsimDataRefNames.FmsPerfTakeoffVr.Name,
        ProsimDataRefNames.FmsPerfTakeoffV2.Name,
        ProsimDataRefNames.FmsPerfTakeoffThs,
        ProsimDataRefNames.FmsPerfTakeoffShift,

        // Landing gear lever [0:Down, 1:Up] — the "gear up/down" PM voice command (issue
        // #43). The feature gates on airborne evidence before writing; dataref-first per
        // the write-safety rule (the lever IS the dataref, no cockpit switch actuation).
        ProsimDataRefNames.MipGear,

        // F/O clock chrono — momentary press on the pilot's "takeoff" call and again at
        // touchdown (issue #126). Press-only via PressMomentaryAsync, like the MECH call.
        ProsimDataRefNames.MipChronoFo,

        // ProSim setup check (2026-10-06): the five IOS options the Setup page card may set
        // on the pilot's "Apply recommended" click — exact names, never the system.config.
        // prefix (that family also holds engine type, failures and the cockpit-setup loader).
        ProsimSetupRecommendations.DoorLogic,
        ProsimSetupRecommendations.AutomaticGroundPower,
        ProsimSetupRecommendations.DatalinkLoadCargo,
        ProsimSetupRecommendations.DatalinkLoadFuel,
        ProsimSetupRecommendations.RefuelRate,

        // Cabin-call auto-answer (issue #11, 2026-10-09, off by default): the FO's CAB
        // reception latch — the ONE dataref the cabin feature may write. Latch, not press:
        // "CAB selected on a panel" is the exact condition the purser report waits for, so
        // writing the latch to 1 answers the call idempotently (a momentary S_ASP*_CAB_REC
        // press would toggle, and the predecessor's CAB_SEND + RESET press chain changes the
        // transmit channel). Written back to 0 after the report. Both panels are listed
        // because the FO's panel is seat-relative (speech.pilotSeat): ASP2 with the human on
        // the left, ASP1 with the human on the right — CabinAutoAnswer.LatchFor picks one; the
        // observer panel (ASP3) and every other ACP key stay unwritable.
        ProsimDataRefNames.Acp1CabLatch.Name,
        ProsimDataRefNames.Acp2CabLatch.Name,

        // Steering lab, stage 1 (rc.21, DD; diagnostics.steeringLab, off by default): ProSim's
        // ground rudder sensitivity factor, written by Core's SteeringLabService only (1.0 /
        // 1.5 / 2.0 and the original value), on the ground below 30 kt with no tug on the
        // aircraft, and restored on each stop path. A factor of ProSim's own steering model:
        // NOT a rudder or steering axis - those stay ProSim's (two writers = the RudderFix fault).
        ProsimDataRefNames.FbwGroundRudderSensitivity.Name,
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly string[] AllowedPrefixes =
    [
        "aircraft.passengers.zone",   // zone1-4 amounts during boarding sync
        "aircraft.cargo.",            // forward/aft amounts (bulk is not settable in ProSim)
        "doors.",                     // door automation
        "efb.gsx.",                   // disable ProSim's native GSX integration

        // Audio pillar: clear ProSim's native per-window volume bindings while this app
        // drives the Windows sessions (ProsimNativeAudioGuard). PA is deliberately never
        // written — the guard's own exclusion, not the gate's job to enforce.
        "aircraft.communication.windows.",

        // Voice FO flight-control check: the FO-side sidestick/rudder analogs ONLY
        // (0..512..1024). The captain-side A_FC_CAPT_* refs are deliberately NOT listed —
        // the FO must never move the captain's controls.
        "system.analog.A_FC_FO_",

        // File-driven voice commands (commands.json): MCDU key presses. The commands
        // engine's own VoiceCommandWriteGate narrows further to S_CDU1_KEY_/S_CDU2_KEY_.
        "system.switches.S_CDU",

        // Pilot-seat flip (speech.pilotSeat = "right"): the virtual pilot then flies the
        // LEFT side, so its control sweep writes the captain-side analogs. ControlSweepService
        // enforces the seat check — with the default left seat these are never written.
        "system.analog.A_FC_CAPT_",

        // Voice FCU actions: value analogs (A_FCU_HEADING/ALTITUDE/SPEED/VS) + push/pull and
        // engagement switches. FcuControls further narrows to its fixed 15-entry list.
        "system.analog.A_FCU_",
        "system.switches.S_FCU_",

        // Voice radio management: COM1/COM2 active+standby kHz analogs. RadioControls
        // enforces the standby-then-swap rule (active only ever written during a swap).
        "system.analog.R_COM",
    ];

    /// <summary>
    /// The cockpit-switch relay's hook (2026-10-24, ADR-0015): the ONE place the list widens at
    /// runtime. A <c>system.switches.S_*</c> name passes when the installed predicate says it is
    /// a configured row AND a catalogued switch; the predicate is set by
    /// <c>CockpitSwitchService</c> at start and cleared on dispose. Null = no widening. The
    /// family check here is deliberate belt-and-braces: even a buggy predicate cannot open
    /// anything outside <c>system.switches.S_</c>. Internal on purpose (review 2026-10-25):
    /// only this assembly — and the test project through InternalsVisibleTo — can install a
    /// predicate, so "one implementer" is enforced by the compiler, not by convention.
    /// </summary>
    internal static Func<string, bool>? ConfiguredSwitchAllowed { get; set; }

    private const string ConfiguredSwitchFamily = "system.switches.S_";

    /// <summary>True when the dataref may be written by this application.</summary>
    public static bool IsAllowed(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (AllowedNames.Contains(name))
        {
            return true;
        }

        foreach (var prefix in AllowedPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        if (name.StartsWith(ConfiguredSwitchFamily, StringComparison.Ordinal)
            && ConfiguredSwitchAllowed is { } configured
            && configured(name))
        {
            return true;
        }

        return false;
    }

    /// <summary>Throws when the dataref is not allow-listed for writing.</summary>
    public static void EnsureAllowed(string name)
    {
        if (!IsAllowed(name))
        {
            throw new InvalidOperationException(
                $"Dataref '{name}' is not on the write allow-list. Writes are gated by design — " +
                "add the name to ProsimWriteGate deliberately if this write is intended.");
        }
    }
}
