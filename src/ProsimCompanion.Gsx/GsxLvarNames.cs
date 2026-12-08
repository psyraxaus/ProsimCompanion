using ProsimCompanion.Core.Aircraft;

namespace ProsimCompanion.Gsx;

/// <summary>
/// GSX LVAR catalog used alongside the Remote API (docs/integrations/gsx-remote-api.md §8 —
/// "the API drives the answer; LVARs drive the timing"). Every LVAR the app subscribes is a
/// typed <see cref="SimVarRef{T}"/> (#83); names only ever written stay string constants.
/// The sim auto-creates unknown LVARs as 0, so fallbacks are the only "GSX absent" defence —
/// non-zero ones below are deliberate.
/// </summary>
public static class GsxLvarNames
{
    // Gate-assignment readback (confirmation of gate.select; letter map in GsxGateResolver).
    // All three fall back to −1 = "no readback yet": GSX itself defaults them to −1 before a
    // gate is selected, because 0 is a valid value (NONE name / no suffix) — GSX manual 4.1.2
    // p.109. Until 2026-12-08 Name/Number fell back to 0; the only reader is FormatReadback.
    public static readonly SimVarRef<int> SetGateName = new("L:FSDT_GSX_SetGate_Name", "number", DataRefTier.Normal, -1);
    public static readonly SimVarRef<int> SetGateNumber = new("L:FSDT_GSX_SetGate_Number", "number", DataRefTier.Normal, -1);
    public static readonly SimVarRef<int> SetGateSuffix = new("L:FSDT_GSX_SetGate_Suffix", "number", DataRefTier.Normal, -1);

    // Jetway/stairs raw state (semantics under live observation; the OPERATE* pair is the
    // known-unreliable one with the 30 s grace rule).
    /// <summary>Fallback 2 = "no jetway" (fail-closed, #83): with GSX or SimConnect absent
    /// the equipment logic must behave as if no jetway exists, never wait on one.</summary>
    public static readonly SimVarRef<double> Jetway = new("L:FSDT_GSX_JETWAY", "number", DataRefTier.Normal, 2.0);
    public static readonly SimVarRef<double> Stairs = new("L:FSDT_GSX_STAIRS", "number", DataRefTier.Normal, 0.0);
    public static readonly SimVarRef<double> OperateJetwaysState = new("L:FSDT_GSX_OPERATEJETWAYS_STATE", "number", DataRefTier.Normal, 0.0);
    public static readonly SimVarRef<double> OperateStairsState = new("L:FSDT_GSX_OPERATESTAIRS_STATE", "number", DataRefTier.Normal, 0.0);

    // Refuel: physical hose state drives the fuel transfer start/stop.
    public static readonly SimVarRef<double> FuelHoseConnected = new("L:FSDT_GSX_FUELHOSE_CONNECTED", "number", DataRefTier.Normal, 0.0);

    // Boarding/deboarding live counters (the API progress rollup is coarser than these).
    public static readonly SimVarRef<double> NumPassengers = new("L:FSDT_GSX_NUMPASSENGERS", "number", DataRefTier.Normal, 0.0);
    public static readonly SimVarRef<double> NumPassengersBoardingTotal = new("L:FSDT_GSX_NUMPASSENGERS_BOARDING_TOTAL", "number", DataRefTier.Normal, 0.0);
    public static readonly SimVarRef<double> NumPassengersDeboardingTotal = new("L:FSDT_GSX_NUMPASSENGERS_DEBOARDING_TOTAL", "number", DataRefTier.Normal, 0.0);
    public static readonly SimVarRef<double> BoardingCargoPercent = new("L:FSDT_GSX_BOARDING_CARGO_PERCENT", "number", DataRefTier.Normal, 0.0);
    public static readonly SimVarRef<double> DeboardingCargoPercent = new("L:FSDT_GSX_DEBOARDING_CARGO_PERCENT", "number", DataRefTier.Normal, 0.0);

    // Legacy menu request (write 1 = "show the GSX menu", the toolbar click's twin; the
    // predecessor's only menu path and never a toggle — it re-wrote 1 as its retry). Kept as
    // the fallback for a menu.open the Remote API acknowledges without showing anything
    // (issue #141). Write-only: no descriptor.
    public const string MenuOpen = "L:FSDT_GSX_MENU_OPEN";

    // Crew/pilot boarding-question suppression (write 1 = "not boarding" — GSX then never
    // asks). Write-only: no descriptors.
    public const string CrewNotBoarding = "L:FSDT_GSX_CREW_NOT_BOARDING";
    public const string PilotsNotBoarding = "L:FSDT_GSX_PILOTS_NOT_BOARDING";
    public const string CrewNotDeboarding = "L:FSDT_GSX_CREW_NOT_DEBOARDING";
    public const string PilotsNotDeboarding = "L:FSDT_GSX_PILOTS_NOT_DEBOARDING";

    // Doors: GSX requests aircraft doors through these toggles (rising to nonzero = "operate
    // this door now"); DISABLE_DOORS_MSG=1 silences GSX's "waiting for your action" prompts
    // while we drive the doors. Both reset to 0 on a Couatl restart — re-assert.
    // DisableDoorsMsg reads use GetValueOr(desired) — the re-assert loop compares against the
    // value it intends, so no static fallback is meaningful; 0 = "not asserted".
    public static readonly SimVarRef<double> DisableDoorsMsg = new("L:FSDT_GSX_DISABLE_DOORS_MSG", "number", DataRefTier.Infrequent, 0.0);
    public static readonly SimVarRef<double> DoorToggleCargo1 = new("L:FSDT_GSX_AIRCRAFT_CARGO_1_TOGGLE", "number", DataRefTier.Normal, 0.0);
    public static readonly SimVarRef<double> DoorToggleCargo2 = new("L:FSDT_GSX_AIRCRAFT_CARGO_2_TOGGLE", "number", DataRefTier.Normal, 0.0);
    public static readonly SimVarRef<double> DoorToggleService1 = new("L:FSDT_GSX_AIRCRAFT_SERVICE_1_TOGGLE", "number", DataRefTier.Normal, 0.0);
    public static readonly SimVarRef<double> DoorToggleService2 = new("L:FSDT_GSX_AIRCRAFT_SERVICE_2_TOGGLE", "number", DataRefTier.Normal, 0.0);

    // Cargo loader progress per exit (nonzero while that loader works; drops to 0 when done —
    // triggers the delayed cargo-door close, predecessor OnCargoLoadingChange).
    public static readonly SimVarRef<double> BoardingCargoExit0 = new("L:FSDT_GSX_BOARDING_CARGO_EXIT_0", "number", DataRefTier.Normal, 0.0);
    public static readonly SimVarRef<double> BoardingCargoExit1 = new("L:FSDT_GSX_BOARDING_CARGO_EXIT_1", "number", DataRefTier.Normal, 0.0);

    // The same per exit for UNLOADING (GSX manual 4.1.2 p.106: "1 if GSX is unloading
    // Luggage/Cargo from Exit 1" / "… Exit 2"; EXIT_0 = forward hold, EXIT_1 = aft). The
    // boarding pair above does not move during deboarding — 39 per-hold close lines in the
    // saved flight logs of 2026-10-05 … 2026-11-14, every one while Boarding was active, none in
    // ten deboardings. Read for gsx.doorCargoPerHoldOnDeboarding (2026-12-08, off by default;
    // unverified live). The main-deck row (the manual prints DEDEBOARDING_CARGO_EXIT_2, a typo)
    // is not read: the A320 has no main deck.
    public static readonly SimVarRef<double> DeboardingCargoExit0 = new("L:FSDT_GSX_DEBOARDING_CARGO_EXIT_0", "number", DataRefTier.Normal, 0.0);
    public static readonly SimVarRef<double> DeboardingCargoExit1 = new("L:FSDT_GSX_DEBOARDING_CARGO_EXIT_1", "number", DataRefTier.Normal, 0.0);

    // Pushback: coarse status (3/4 = tug connected) + per-vehicle state (8 pushing,
    // 11 wait-engine-shutdown, 12 awaiting good-engine-start confirmation, 13 disconnecting,
    // 14 clear to start) + the nosewheel bypass pin.
    public static readonly SimVarRef<double> PushbackStatus = new("L:FSDT_GSX_PUSHBACK_STATUS", "number", DataRefTier.Normal, 0.0);
    public static readonly SimVarRef<double> VehiclePushbackState = new("L:FSDT_GSX_VEHICLE_PUSHBACK_STATE", "number", DataRefTier.Normal, 0.0);
    public static readonly SimVarRef<double> BypassPin = new("L:FSDT_GSX_BYPASS_PIN", "number", DataRefTier.Normal, 0.0);

    /// <summary>GSX's "the aircraft is held by us" flag: 1 while the tug has the aircraft.
    /// ProSim's own GSX pushback support mirrors it into <c>groundservice.pushback</c> (0 = push
    /// in progress, nose wheel steering disconnected, NW STRG DISC). Proven on the rig
    /// 2026-11-14 (GSX Pro 4.0.23, ProSim 1.76b5, probe <c>tools/NwsProbe</c>): GSX left it at 1
    /// after the tug had gone — pin out, vehicle state back to 1, every MSFS pushback / freeze
    /// variable clean — so ProSim kept the steering disconnected for the whole taxi; writing 0
    /// returned <c>groundservice.pushback</c> to 3 at once and the tiller steered. Writes to the
    /// ProSim dataref itself do not stick (it is recomputed from this LVAR). Note the prefix:
    /// FSDT_VAR_, not FSDT_GSX_.</summary>
    public static readonly SimVarRef<double> Frozen = new("L:FSDT_VAR_Frozen", "number", DataRefTier.Normal, 0.0);

    // Deicing fluid type readout for the ground-ops signal relay.
    public static readonly SimVarRef<double> DeicingType = new("L:FSDT_GSX_DEICING_TYPE", "number", DataRefTier.Infrequent, 0.0);

    // De-icing service state (2026-10-09, first read here; Prosim2GSX subscribed it as its
    // GsxServiceDeice state LVAR and never consumed it beyond the generic per-service state
    // machine). Seen on the first de-iced departures (EFHK 2026-10-10, EGLL 2026-11-14;
    // docs/integrations/gsx.md §2): 0 → 4 when the offer is answered → 5 about 25 s AFTER the
    // Remote API Active edge → 6 about 43 s BEFORE the API Completed edge → 0. So 4 / 5 / 6
    // follow the per-service convention but lead or lag the API; 1 / 2 / 3 were not seen.
    // Diagnostics only: the holdover card arms on the API Completed edge.
    public static readonly SimVarRef<double> DeicingState = new("L:FSDT_GSX_DEICING_STATE", "number", DataRefTier.Normal, 0.0);

    // The name the manual prints for the same state (GSX manual 4.1.2 p.106, in the list of
    // per-service state LVARs: L:FSDT_GSX_DEICE_STATE, values 1–6). The rig has only ever
    // logged transitions on DEICING_STATE above; whether this name is a manual typo, an alias
    // or the one GSX 4.1.2 drives is not known. Read beside it and logged, nothing more —
    // NO behaviour may depend on it (audit 2026-12-08, finding GSX-B06). The sim creates an
    // unknown LVAR as 0, so a constant 0 here means "GSX does not write this name".
    public static readonly SimVarRef<double> DeiceStateManual = new("L:FSDT_GSX_DEICE_STATE", "number", DataRefTier.Normal, 0.0);
}
