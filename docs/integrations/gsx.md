# GSX Pro integration reference

From Prosim2GSX (branch `GsxRemoteApiImplementation`). Primary upstream references:
`Prosim2GSX\docs\00-shared-context.md` (locked Remote API decisions — carry over verbatim) and
`Prosim2GSX\GSX\GsxConstants.cs` (full LVAR catalog). Requires GSX Pro ≥ 4.0.0.

**Checked against GSX manual 4.1.2 (2026-12-05) on 2026-12-08** (manual audit; citations are
`GSX manual 4.1.2 p.NNN`; the LVAR reference is pp. 106–109). The first text came from the
predecessor and the July 2026 manual (4.0.9). What only the predecessor or the rig knows is
marked as such — the manual does not list it, so a GSX update can change it without notice.

## 1. Couatl Remote API v2 (primary control path)

- Transport: WebSocket JSON at `ws://127.0.0.1:{port}`. Port read from
  `%APPDATA%\Virtuali\CouatlAddons.ini`, `[gsx] remote_server_port`, default **8744**.
  **Do not make the ini key configurable in-app** — a configurable key once caused a
  silent-degradation bug.
- Handshake: hello frame carrying `protocol: 1` + capabilities exchange.
- Verbs this client sends: `gate.select`, `service.trigger`, `menu.pick`, `menu.open`,
  `menu.close`, `menu.search`, `handler.set` (incl. `autoSelectOperator`). `state.get` exists
  (p.280 §10) and is not used; `menu.toggle` exists (p.280) and is deliberately not used
  (flight-verified race). The full verb list and what is unused: gsx-remote-api.md §3 and §8.
- Keep a client-side state cache updated by patches; mirror per-service state
  (`GsxServiceStateMirror` pattern) backing each service's `State`.
- Gate selection retry ladder: plain `gate.select` → disambiguation → service-revoke → force.
  Confirm via `SetGate_*` LVAR readback within a ~60 s window.
- Menu interaction is an **intent framework**: match live menu text (string/regex), verify the
  outcome by polling, and on any uncertainty *leave the menu open for the user* — never a wrong
  click.

## 2. LVARs that deliberately remain (timing-critical / no API equivalent)

State values for per-service `_STATE` LVARs (manual p.106): `1` Callable (can be called), `2` not
available, `3` bypassed, `4` Requested, `5` Active (being performed), `6` Completed. The Remote
API's `stateRaw` adds `7` completing (p.291 App. A). **Refuel completes back at `1`** — rig and
predecessor knowledge, not in the manual. ProsimCompanion reads none of the six service state
LVARs the manual lists (the API's `services[].state` replaced them); it reads the de-icing one
for diagnostics.

| LVAR | Notes |
|---|---|
| `L:FSDT_GSX_COUATL_STARTED[_{5,6,7}_PROGRESS]` | Couatl engine alive/progress. **Predecessor knowledge — not in the manual, and not read by ProsimCompanion** (readiness comes from the Remote API hello / engine event) |
| `L:FSDT_GSX_MENU_OPEN` / `MENU_CHOICE` | legacy menu; choice is 0-based. `MENU_OPEN = 1` is written as the second rung of every menu open, when the Remote API's `menu.open` shows nothing (issue #141, gsx-remote-api.md §3); `MENU_CHOICE` is not used. Both belong to the v1 remote method (manual p.265); the manual gives no value rules for either — "0-based" is predecessor knowledge |
| `L:FSDT_GSX_..._STATE` per service | see state values above |
| `L:FSDT_GSX_FUELHOSE_CONNECTED` | drives refuel sync start/stop for **every** refuel. The manual describes it for the hydrant hose only (p.108: "Returns 1 if the Hydrant Fuel hose is connected"); that it also rises with a tanker truck is rig knowledge |
| `L:FSDT_GSX_NUMPASSENGERS[_BOARDING_TOTAL\|_DEBOARDING_TOTAL]` | live pax counters → ProSim sync |
| `L:FSDT_GSX_BOARDING_CARGO_PERCENT` / `DEBOARDING_CARGO_PERCENT` | cargo progress |
| `L:FSDT_GSX_BOARDING_CARGO_EXIT_0` / `_EXIT_1` | 1 while GSX loads through cargo exit 1 (forward hold) / exit 2 (aft) — manual p.106. The falling edge is "that hold is done": its cargo door closes after `cargoDoorCloseDelaySec`. Does not move during deboarding (39 per-hold close lines in the saved logs 2026-10-05 … 2026-11-14, all while Boarding was active, none in ten deboardings) |
| `L:FSDT_GSX_DEBOARDING_CARGO_EXIT_0` / `_EXIT_1` | the same for UNLOADING (manual p.106: "1 if GSX is unloading Luggage/Cargo from Exit 1" / "… Exit 2"). Read since 2026-12-08 for `gsx.doorCargoPerHoldOnDeboarding` (off by default): with it on, each hold's door closes once per deboarding on its own falling edge, else both close when deboarding completes. **Unverified live** — no flight has read them yet (probe `gsx-deboard-cargo-door-per-hold`). The main-deck row (the manual prints `DEDEBOARDING_CARGO_EXIT_2`, a typo) and `LOADER_EXIT_n` are not read |
| `L:FSDT_GSX_PUSHBACK_STATUS` | 3/4 = tug connected. Not in the manual (rig / predecessor), like `VEHICLE_PUSHBACK_STATE`, `JETWAY`, `STAIRS` and the `OPERATE*_STATE` pair below |
| `L:FSDT_GSX_VEHICLE_PUSHBACK_STATE` | 8 pushing, 11 wait-shutdown, **12 awaiting engine start**, 13 disconnecting, 14 clear |
| `L:FSDT_GSX_BYPASS_PIN` | pin inserted/removed |
| `L:FSDT_VAR_Frozen` | 1 while the tug holds the aircraft (note the `FSDT_VAR_` prefix). **ProSim mirrors it into `groundservice.pushback`** (0 = push in progress → nose wheel steering disconnected, NW STRG DISC); writes to that dataref do not stick. **GSX Pro 4.0.23 leaves it at 1 after the tug has gone** (rig 2026-11-14, `tools/NwsProbe`): pin out, vehicle state 1, MSFS `PUSHBACK STATE` 3 and every freeze variable clean, yet the tiller dead. The pushback tick clears it (the one allowed write, 0 only) 8 s after pin-out with the tug in state 0 / 1 / 4 / 14 — `gsx.releaseSteeringAfterPushback`, probe `gsx-steering-release-after-push`. |
| `L:FSDT_GSX_DEICING_TYPE` | the fluid GSX sprays, read as a **zero-based index: 0 = Type I … 3 = Type IV** while the de-icing state is 5 / 6 (Active / Completed). **Inferred from two flights, not from GSX's documentation** (note of 2026-11-14, issue #166): EFHK 2026-10-10 — GSX sprayed Type I (its own choice, the fluid menus unanswered) and the LVAR read 0 through the whole treatment; EGLL 2026-11-14 — the app picked `Fluid Type IV` at 04:42:06Z and the LVAR read 3 from 04:42:07Z (the app then read it as 1–4 and armed the holdover card as "Type III"). Consistent with it, fluid not seen: EGLL 2026-11-13 22:48Z, no fluid menu shown, LVAR 0 throughout. At rest it reads 0 — or still holds the last treatment's value (3 after state went back to 0 at 04:44:59Z) — so outside states 5 / 6 it names nothing. A Type II or III treatment, or GSX's own documentation, would settle it. `DeiceAppliedFluid` (Core): the fluid-menu entry the app itself answered outranks the LVAR, a disagreement is logged once with both values (`gsx-deice-fluid-applied`) |
| `L:FSDT_GSX_DEICING_STATE` | per-service state of the de-icing crew (`GsxDeiceStateMonitor`, every transition logged as `gsx-deice-state`). **Observed on the first de-iced departure** (see the de-icing section below): 0 → 4 when the offer is answered → 5 about 25 s AFTER the Remote API Active edge → 6 about 43 s BEFORE the API Completed edge → 0. So 4/5/6 follow the generic Requested/Active/Completed convention but lead or lag the API; 6 is logged as an early-completed signal only and the holdover card arms once, on the API Completed edge. 1/2/3 were not seen. **The manual prints the name as `L:FSDT_GSX_DEICE_STATE`** (p.106, values 1–6, no 0): since 2026-12-08 the monitor reads that name too, for evidence only (`deiceStateManualName` on every `gsx-deice-state` event, probe `gsx-deice-state-both-names`) |
| `L:FSDT_GSX_OPERATEJETWAYS_STATE` / `OPERATESTAIRS_STATE` | **unreliable/sticky — apply a 30 s grace window** |
| `L:FSDT_GSX_JETWAY` | 2 = no jetway at this position (rig, 2026-08-02). **Can be stale**: 2026-12-08 EGLL 546R read 2 at a stand with a jetway (544L read 1). The app asks the Remote API service state of `OperateJetways` first (not available = no jetway; manual 4.1.2 p.106, App. A p.291) and reads this LVAR only when the API gives no state (`GsxJetwayPresence`). **The list can be wrong too**: 2026-12-11 LGTS Gate 10B listed `OperateJetways` as available at a stand whose menu reads "No Jetways here" (LVAR 2 was right). Order since 2026-12-12: list "not available" → GSX's menu at the stand → the scenery's jetway list (a jetway at the stand wins over LVAR 2; no jetway counts only with LVAR 2) → list → LVAR. It also changes after an `OperateJetways` trigger at a no-jetway stand, so the answer is kept per gate session (`GsxJetwayEvidence`) |
| `L:FSDT_GSX_SetGate_Name/Number/Suffix` | gate readback (manual p.109): Name is the SDK parking enum — 0 NONE, 1 PARKING, 2–9 the compass PARKING names, 10 GATE, 11 DOCK, 12=A…37=Z; Suffix uses the same enum, 0 = none; all three are −1 before a gate is selected. Rules: gsx-remote-api.md §6 |
| `L:FSDT_GSX_DISABLE_DOORS_MSG` | suppress GSX door prompts while we drive doors |
| `L:FSDT_GSX_SET_REMOTECONTROL` | headless/remote-control mode (manual p.108-109: 1 disables the GSX menu for the user). **Listed from the predecessor — no ProsimCompanion code writes it** (audit 2026-12-08). The manual's other `SET_*` / `SETTINGS_*` LVARs (auto mode, progressive refuel, detect custom refuel, good engine start, full freeze; p.108) are not used either |
| crew/pilot/cabin question suppression flags, door toggles | see GsxConstants |

**Working hypothesis for issue #44 at stands with MARS sub-positions — unverified (2026-12-09).**
GSX recognises the stand by comparing the aircraft's position with each parking's coordinates
within a **Distance Threshold**, 25 m by default; "if two parking positions are closer than this
value, GSX might fail to identify the parking spot" (GSX manual 4.1.2 p.50, Airport
Customization). At EGLL Terminal 5 each 5xx stand exists three ways — centre, L and R — a few
metres apart, and GSX knows such sub-positions as `gate.activeMarsId` ("L", "R" or None; p.207;
`selectGate(…, marsPosition=…)` in handler scripts, p.193), while the Remote API's `gate.select`
has no MARS argument (p.276-277). That would explain "GSX doesn't recognise our parking
position" there: the position menu raised while parked. Nothing of this is recorded yet —
`tools/GsxProbe` captures the evidence (the `parking` entry, the menu title, the gate's lat /
lon / heading / `activeMarsId`, the aircraft's own position and the distance between the two).

GSX binaries to detect (predecessor knowledge, not in the manual): `Couatl64_MSFS` (2020) / `Couatl64_MSFS2024`. Menu title anchors:
`"Activate Services at"`, `"Additional Services"`.

## 3. Ground automation state machine

Phases: SessionStart → Preparation → Departure → PushBack → TaxiOut → Flight → TaxiIn → Arrival →
TurnAround, evaluated on a tick loop. Per-service `GsxServiceState`
(Callable/Requested/Active/Completed/…) with activation policies and constraints (company-hub vs
non-hub, turnaround-only services). Departure service order is user-configurable
(refuel/catering/water/lavatory/cleaning/boarding).

Behaviours that must survive the port:
- **Session gating**: nothing is driven (above all the reposition) until the pilot is actually
  in the MSFS flight session — camera state + Sim/Pause_EX1 events, NOT the SimConnect
  connection, which succeeds from the main menu. See docs/integrations/msfs-session.md.
- **OFP gating**: refuel/boarding hard-rejected until the SimBrief OFP is imported (30 s wait loop).
- **Beacon-orchestrated pushback**: doors → jetway → ground equipment removal with randomized
  delays; INT/RAD skip; pause/resume on beacon toggles.
- **Safety interlocks**: chocks removal requires park brake set; GPU removal blocked while external
  power is connected (unless forced); GPU & chocks auto-removed when beacon comes on.
- **Arrival**: stable-parked detection before services; optional GSX restart on taxi-in; gate
  assignment auto-fired at cruise (to GSX via `gate.select` and to ATC via SayIntentions).
  The confirmed gate is persisted (`%LOCALAPPDATA%\ProsimCompanion\arrival-gate.json`) and
  restored at startup, so an in-flight app restart does not land without it (2026-09-20).
- **INT/RAD ACP switch** doubles as a universal service trigger/advance input ("smart button").
  Configurable since 2026-10-17: `gsx.smartButtonEnabled` turns it off (a panel or audio bridge
  that keys the interphone mic on INT cannot use the rocker), `gsx.smartButtonDataRef` binds it
  to any other ProSim switch dataref read as a number, `gsx.smartButtonTriggerValue` picks the
  value (0 = INT). The decision log reads `requested by INT/RAD` on the default rocker and
  `requested by smart-button` on a custom switch; the ground-prep-only guard is not configurable.
  The settings page offers the switch as a grouped list (`SwitchCatalogStore`): the shipped
  `Prosim_A322_Dataref.csv` (embedded in Core) until ProSim connects, then the SDK's
  `getDataRefDescriptions()` read once per connect off the callback thread (both SDK shapes
  have it); value positions are parsed from the "[0:INT, 1:Off, 2:RAD]" description suffix.
- **Voice gating (ADR-0006, issues #50/#51)**: `gsx.groundPrepActivation = "voice"` holds the
  whole prep chain (reposition → gate anchor → GPU/chocks → jetway) until departure services
  are started ("commence ground services" / web Start / API — voice is never the only
  trigger); per-step `activation: "voice"` parks a departure service until its spoken request
  (Manual semantics, distinct hold reason). The on-demand path (`GsxServiceControl`) applies
  the same flight-plan gate as the sequencer (refuel/catering/boarding, prep phases only) and
  refuses while the sim session is definitively NotInSession/Walkaround — `Unknown` never
  blocks (degrade, not fail). One flight-plan rule for both paths: `GsxFlightPlanMonitor`.
- Cargo doors: open on boarding start, timed close after GSX loaders finish; keep-open options.
  On arrival both close when deboarding completes, or — `gsx.doorCargoPerHoldOnDeboarding`
  (2026-12-08, off) — each when GSX's unloading flag for its hold falls, once per deboarding.
  **Caveat, multiple trips:** with GSX's "Multiple Trips" setting (manual p.38; for cargo the
  trains per hold, `detail.cargo.trip` / `trips` and the `multiple_trips_trains` toggle, p.272
  §8.1) a hold can need several trains, and its flag may fall between two of them. The door then
  closes early, GSX asks for it again (`AIRCRAFT_CARGO_n_TOGGLE` → the app reopens it), and the
  once-per-deboarding rule keeps it open until deboarding completes. Not seen live; the probe
  watches for it. The same can happen on boarding with the long-standing per-hold close.
- Refuel: GSX hose connect starts ProSim dataref stepping (fixed kg/s or time-target rate);
  FOB save/restore per aircraft registration; round-up-to-100 kg option; variance-tolerant
  completion correction.
- **Block fuel = one rule** (2026-09-19, user report via Prosim2GSX: the INIT FUEL RAMP entry
  only wrote `aircraft.fms.init.block` and the truck still fueled the OFP): `EffectiveBlockFuel`
  = INIT override → OFP block → `efb.plannedfuel`, rounded up to 100 kg, used by the refuel
  target, the tankering pre-check, the loadsheet, FMS INIT B sync and the Fuel page. The
  override now writes `aircraft.refuel.fuelTarget` + `efb.plannedfuel` too (the importer's
  trio). The refuel sync still latches its target at GSX Active — enter the figure BEFORE the
  truck, or order a top-up afterwards.
- **Tankering pre-skip covers every caller** (2026-09-30, ticket t-20260929-1933, EDDN rc.9:
  "confirm fuel" on 9,576 kg against a 4,800 kg plan ordered the truck, the sync moved nothing,
  and the crew called "refueling complete, 9.6 tonnes"): `RefuelCore.TankeringSkipReason` is
  consulted by the sequencer (`preSkip`, #117) AND by `GsxServiceControl.RequestAsync` for every
  on-demand Refueling request, `ConfirmFuel` included. The command path answers
  `AlreadySatisfied`, records the same two decisions, raises `RefuelServiceActive` for the
  prelim loadsheet and confirms the figure. It has no settle window to observe, so the EFB
  planned-fuel fallback counts only once the OFP import has landed — an unsettled figure
  orders the truck, never a wrong skip. The in-service skip (GSX called from its own menu)
  now raises `GroundOpsSignals.RefuelSkippedForTankering`, which mutes the refuel-complete
  upcall for that cycle.
- **State key `prompt`** (singular; first seen 2026-09-28 next to the hello capability
  `prompts`): GSX's pending **text-input request** (manual p.274 §8.10) — `null`, or `{kind:
  "text", gen, title, description, default, maxLength}`, answered with `input.submit {gen, text}`
  / `input.cancel {gen}` (p.281 §10). It is for "name this saved position" questions, not the
  door action prompt `DISABLE_DOORS_MSG` hides (#144). Known, still not consumed.
- **Refuel call mode** `gsx.refuelCall`: `automatic` (legacy) or `onFuelConfirmed` (real-world
  SOP): the sequencer's `preHold` parks ONLY the Refueling step (transparent to the activation
  chain — catering etc. continue — but unsettled, so `AfterAllCompleted` boarding waits) until
  `FuelConfirmationStore` says confirmed: INIT page CONFIRM FUEL / Flight Status "Confirm fuel"
  button, voice "fuel confirmed", `gsx.confirmFuel`, or a direct `gsx.requestRefuel`. Force-next
  does not bypass it. Resets on the flight-cycle reset and on a NEW OFP request id.
- **Top-up**: a completed Refueling is re-callable when FOB is > 25 kg short of the effective
  figure — `GsxServiceLifecycleTracker.RearmCycle("Refueling")` before the trigger so the second
  run fires its own Active (refuel sync latches the new target) and Completed (crew upcall)
  edges; the prelim loadsheet's once-per-cycle guard keeps it from re-firing.
- Boarding: GSX counters → ProSim zone amounts + seat map, seat-level reconciliation at complete,
  optional no-show/extra randomization with cargo-weight adjustment.
- **De-icing auto-request policy** (2026-10-09, `gsx.deice.*`, default off): when the
  DeIce step's turn comes on the departure sequence (`gsx.deice.askWhen = whenStepIsNext`,
  default — or on the Boarding Completed edge with `afterBoardingComplete`; issue #166:
  the first flight asked 1 ms after the cycle-started edge, before the OFP and 16 min before
  boarding), `DeiceRequestPolicy` (pure) reads ProSim's `aircraft.temperature.oat` (else the
  METAR temperature) and the departure METAR the Flight Status local card holds (no second
  fetch): at or below `oatThresholdC` (3) with snow / freezing precipitation / ice pellets /
  rain / freezing fog (`FZFG|FZBR`, which the precipitation classifier reads as none) / a
  dew-point spread ≤ 3 °C — or on the temperature alone with `requirePrecipitation` off —
  the verdict is **Ask** (captain's question on the `DeiceRequestStore`: FO dialogue +
  Status board buttons + `gsx.declineDeice` voice phrases; **silence never declines** — only
  the TTL sweep does, source `timeout`, `questionTimeoutMinutes` 5) or **Request** (auto).
  The sequencer shapes its step list per cycle (`EffectiveSteps`): a `DeIce` step configured
  Skip is lifted to the END as AfterAllCompleted, a missing one is appended there, a
  pilot-configured step stays as is; while the policy is undecided or the question is open
  that last step is pre-held (like the fuel confirmation — it never holds boarding) and the
  sequencer reports it in `DeparturePlan.HeldAtTurn` once every earlier step has settled —
  the shell then calls `DeiceRequestStore.MarkStepNext()` AFTER releasing the pump lock
  (a nested pump bounces off the semaphore), which arms the policy and re-asks an open
  question once; a declined question skips the step. No METAR for the departure ⇒ NoData,
  no call. Verdicts: `gsx-decision` "de-ice policy" + `gsx-deice-policy` events (with
  `askWhen`, `stepNext`). The GSX "Ice warning" offer (`gsx.autoDeIce`) obeys the verdict:
  No after a decline, left open while the question stands, Yes when requested or when the
  policy never asked. A direct call while the question stands counts as "yes".
  **The answer survives an app restart** (issue #166, EGLL 2026-11-14: declined by voice at
  04:20:45Z, app restarted at the stand at 04:32:42Z, the offer answered Yes at 04:40:51Z on
  "policy verdict Pending"): the flight-state snapshot part `deiceVerdict`
  (`DeiceVerdictSnapshotPart`, Core, restore order 55) keeps the settled answer — the
  captain's yes / no, the timeout's no, the `auto` request — with the plan id it was given
  for, and puts it back into the `DeiceRequestStore` without a second Answered edge
  (`gsx-deice-verdict-restored`). An open question or a verdict without an answer is not
  kept: the policy decides again when the step's turn comes. The answer goes with its
  departure — the flight-cycle reset (arrival, a different plan), the end of duty, and never
  under another plan id.
- **De-icing fluid menus** (issue #166, EFHK 2026-10-10): GSX asks the fluid and the
  concentration as TWO menus — `Select fluid type` 62 s after the DeIce Active edge, then
  `Select concentration` 11 s later (entry wording not yet captured; the `gsx-deice-fluid`
  event records it). The predecessor's combined `Select de-icing type` title is kept for
  older builds. `GsxQuestionCatalog` answers both from `deIceFluidType` / `deIceConcentration`
  (roman numeral on a word boundary, figure not inside a longer number, re-found exactly) when
  `autoDeIce` is on or the app requested de-icing, and records the picks on the Core
  `DeiceActivityStore`. `L:FSDT_GSX_DEICING_TYPE` read **0 throughout** that treatment (GSX
  sprayed Type I: the LVAR is a zero-based index as far as the flights show — see the LVAR
  table). Since 2026-11-14 (EGLL: `Fluid Type IV` picked, LVAR 3, card "Type III") the fluid
  is resolved once, on the Completed edge, by the relay (`DeiceAppliedFluid.Resolve`): the
  menu entry the app answered → the LVAR as a zero-based index → unknown; the
  `DeiceCompleted` signal carries that fluid (1–4, 0 = unknown), never the raw LVAR, so the
  holdover card (menu answer → signal → settings with a "fluid type unconfirmed" warning;
  it shows the source) and the ground crew's "de-icing complete, Type …" call agree.
  Entries captured 2026-11-14: `Fluid Type I [GSX choice]` / `Fluid Type II` / `Fluid Type III`
  / `Fluid Type IV`, then `50%   [GSX choice, based on temperature]` / `75% ` / `100% `; the
  fluid menu came 2 s after the Active edge. `L:FSDT_GSX_DEICING_STATE` went 0→4 (offer answered) →5 (25 s
  AFTER the API Active) →6 (43 s BEFORE the API Completed) →0: state 6 is logged as an
  early-completed signal only; the card arms once, on the API edge. The crew's lifecycle
  edges are relayed to the `DeiceActivityStore` (`GsxDeiceActivityRelay`): the Speech
  pillar holds the pack-fault abnormals while the trucks spray (`holdDuringDeice`) and runs
  the opt-in packs-off / ditching-on calls (`gsx.deice.packsProcedure`, read-only).

## 4. In-sim handler / VDGS

A Stackless-Python handler (`gsx_handler.py`) deployed with GSX aircraft profiles to
`%APPDATA%\Virtuali\Airplanes` calls back into the companion's web server (loopback,
**token-exempt** — Stackless Python can't carry a bearer header): `GET /api/gsxmenu/events`,
`GET /api/gsxmenu/flight-info`. The deployer rewrites `PROSIM2GSX_PORT = <port>` inside the handler.
Still the VDGS event source even after the Remote API migration.

**GSX SimBrief reload** (2026-10-09, `GsxSimbriefReloadService` — the Prosim2GSX
`ReloadSimbrief` port, which was a `menu.open` + keyword match on the gate menu, itself the
replacement for v1's fixed `Select(15)`): a keyword intent that walks the "Activate Services
at …" menu, then "Additional Services ▶" and its "Next Page ▶" pages
(`gsx.simbriefReloadMenuPages`, default 4) and picks the first row matching
`sim-?brief|flight\s*plan|reload.*plan`, so GSX re-reads the plan and the VDGS shows the right
flight number / destination / ETD. Runs once per new OFP request id behind
`gsx.reloadSimbriefOnNewOfp` (off; armed on the OFP edge and fired when GSX is Ready and the
aircraft is parked at the gate with engines off — never in flight, re-armed on a Couatl
`sid` change) and on demand (Status button, `gsx.reloadSimbrief`). Verify = `handlerData`
patched (the integration guide §8.13 promises it on a SimBrief reload) or the menu
closed/moved; a pick acknowledged with no signal in 10 s is reported "sent, unconfirmed"
(the predecessor never verified). A menu this service opened is closed again after, pages
walked or not; one the pilot had open stays where the walk left it. Events:
`gsx-simbrief-reload` {trigger, outcome, detail, ofpRequestId, pagesSeen, rowMissing}.

**The menu can be moved during the walk (2026-12-15, rc.19).** EFRO 2026-12-14 20:29:38Z, wire
trace: the service sequencer sent `service.trigger Catering` 15 ms before the walk sent `menu.pick`
for "Next Page ▶". GSX answered with one `/menu` patch: the gate menu ("Activate Services at ..."),
not page 2. `GsxMenuPaging.TurnPageAsync` checks only "the rows changed", so the walk read the gate
menu as page 2 and reported `rowMissing` - which is final for that OFP. A `service.trigger` moves
GSX's own menu (the 20:29:37 trigger for Lavatory shows the same: gate menu, then Additional
Services, then closed). The walk now treats a page after "Additional Services ▶" with another
title as *displaced*: it starts again after `WalkRetryDelay` (3 s), `WalkAttempts` (3) times, and a
displaced end is `NotPerformed` with `rowMissing` false - the OFP stays pending. Event fields added:
`attempts`, `displaced`, `displacedPages` ("try 1: 'title' p2: [...]").

**Follow-up (2026-12-19, rc.19, commit BI).** The check is now in `GsxMenuPaging.TurnPageAsync`
itself: new rows under another title end the turn at once with `MenuTitleMismatch`
("another GSX action replaced the menu with '...' during the page turn";
`GsxMenuPaging.MenuWasReplaced`). Both callers use it. The SimBrief walk goes back to the top of
its loop, which reads the shown menu and ends the try as *displaced* (same event values as
before). The in-flight airport pick stops with that outcome in `gsx-gate-airport-pick` and closes
a menu it opened; before, it read the other menu as the next page and could report "no row for
the airport" or pick a row of the wrong menu. Its next attempt comes from the gate dispatch
planner. A displaced end of an automatic SimBrief reload now arms **one** more try
(`IdleRetryQuiet`, 20 s without a `menu` / `menuShown` change and with the menu closed, checked up
to `IdleRetryChecks` = 30 times; trigger `new OFP (menu idle)`; new event field `idleRetryArmed`).
One try per plan: a displaced idle try arms nothing, and the readiness / phase / OFP edges work
as before. **Unverified live.**

**By command instead of by menu (2026-12-08, `gsx.simbriefReloadViaCommand`, off by default;
GSX manual audit finding GSX-A04).** The manual documents a direct way: `command.run
{"command":"RELOAD_SIMBRIEF"}` (GSX manual 4.1.2 p.280 §10, p.291 App. C) and a state key
`simbrief` = `{status, error, gen}` whose `gen` goes up when a reload completes (p.273 §8.4).
With the option on, the service sends that command in place of the menu walk — same triggers,
same once-per-OFP latch, same #223 rule, same Status button and `gsx.reloadSimbrief` — and
reports Reloaded when `gen` rose within 10 s, "sent, unconfirmed" when it did not, and GSX's
own text when `status` is `error`. `unknown_verb` / `bad_args` (a GSX without the command)
switches that GSX session back to the menu walk, logged once. Event `gsx-simbrief-reload` gains
`method` (`command` | `menu`) and, for a command, `genBefore` / `genAfter`; probe
`gsx-simbrief-reload-command`. **Unverified live** — the first flight with both options on
settles whether this closes #174. In both manual editions we hold (4.0.9, 4.1.2).

**Where the row is (issue #174, 2026-10-11 EGCC/EFHK, 0.7.0-rc.3/rc.4).** Two reloads failed
`ItemNotAvailable: no entry matches sim-?brief on 'Activate Services at …'` (19:35:19Z EFHK,
23:25:22Z EGCC). The recorded gate menu: Request Deboarding, Request Catering service, Request
Refueling, Request Boarding, Prepare for Push-back and Departure, No Jetways here, Operate
Stairs, Additional Services ▶, Customize this Parking position, Reposition Aircraft. Page 1 of
"Additional Services": Request GPU, Request DeIce, Request Lavatory service, Request Water
service, Request Cleaning service, Cameras ▶, Show EGCC airport diagram, Spawn vehicle
(debug) ▶, Next Page ▶, ↑ Back — **page 2 was never opened**, so the row's real page is still
unseen. The GSX manual (text dump `Prosim2GSX\gsx_manual.txt`, PMDG integration section)
calls it the **"Reload Simbrief" button on GSX menu** ("press the 'Reload Simbrief' button on
GSX menu. This will trigger a VGDS reset") and ties the whole SimBrief integration to the
**SimBrief username** field in GSX's own Settings → Simulation page; the predecessor's
`(?i)simbrief` keyword was never confirmed live either. Working assumption: the row exists only
with the username set in GSX, on a page the walk now reads (Additional Services p2+); if the
walk reads every page and finds nothing, the Status card says "this GSX version shows no
SimBrief row" once per app session and the OFP is not retried. Knock-on of the miss: GSX's
`[PLANNED]` airport in the in-flight "Select airport" list stayed the previous leg's (EGCC on
leg 2), which is why the airport pick had to page (#75).

## 5. MSFS-version specifics

- Walkaround skip is MSFS 2024 only.
- **LVAR access (RESOLVED 2026-08-01)**: native SimConnect handles LVARs directly on both MSFS
  2020 (SU12+) and 2024 — pass the full `"L:Name"` into `AddToDataDefinition` with unit
  `"number"` (FLOAT64), request with `SIM_FRAME` + `CHANGED`, write via `SetDataOnSimObject`.
  No WASM module, no MobiFlight, no version branching (verified from CFIT.SimConnectLib source —
  this is why Prosim2GSX's installer *removes* MobiFlight). Caveats: the sim silently
  auto-creates unknown LVAR names as 0 (typos fail invisibly — keep names centralized in
  `ProsimDataRefNames.Lvars`); after a write, the sim echoes the value on the next frame —
  treat the echo as authoritative, don't suppress it.
- Full Remote API wire protocol: see [gsx-remote-api.md](gsx-remote-api.md).
- GSX airport profiles (`.ini` stands, `.py` name templates, where they live, the `#`/`§`
  template rule that renamed EFHK's W40 to "Gate 40"), the sim's facility-data parking list and
  the pushback-direction advisor: see [gsx-profiles.md](gsx-profiles.md).

## 6. Companion tracking LVARs (issue #30 — startup resync)

ProsimCompanion writes its OWN LVARs (prefix `L:PROSIMCOMPANION_`, names centralized in
`Core.Aircraft.CompanionLvarNames`, allow-listed in `SimWriteGate`) to make turnaround progress
survive an app restart. Chosen over a progress file deliberately: LVAR lifetime matches GSX's
own state — they survive an app restart but vanish with the sim session, exactly when GSX's
ground state resets too, so the resync can never consume stale carried-over state.

| LVAR | Meaning | Written by |
|---|---|---|
| `..._SVC_DONE_<ID>` | one-shot service completed this cycle | lifecycle Completed edge |
| `..._TURNAROUND` | an arrival happened this sim session | FlightCycleReset (set 1) |
| `..._PREP_DONE` | ground-prep chain completed | resync tick latch |
| `..._LOADSHEET_PRELIM_EDNO` | prelim edition sent (0 = none) | LoadsheetService |
| `..._LOADSHEET_FINAL_SENT` | final sent | LoadsheetService |

All service/loadsheet/prep LVARs reset to 0 (and TURNAROUND to 1) at the arrival
FlightCycleReset. At startup `GsxStartupResyncService` assesses ONCE (Ready + populated mirror,
90 s timeout): dataref evidence first (FOB vs `aircraft.refuel.fuelTarget[.kg]` within 100 kg,
booked vs occupied seat strings, `efb.efb.boardingStatus`), then the LVARs. Policy: **never
re-call** — once departure progress is proven, unproven one-shots are assumed done (manual
calls stay available). Deboarding and GPU proofs are exempt from that trigger (arrival/prep
flow — they must not skip a fresh leg 2). The departure sequencer holds until the assessment
lands; the loadsheet service restores the prelim/final from the EFB datarefs
(`LoadsheetEnvelope.TryParse`) instead of wiping them on reconnect.
