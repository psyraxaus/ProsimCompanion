# HTTP command API

The single command seam for remote surfaces (web page buttons, Stream Deck, scripts): named
commands in a `CommandRegistry` (`src/ProsimCompanion.Core/Commands/`), exposed over two
minimal-API routes mapped in `src/ProsimCompanion.App/Hosting/CommandApiEndpoints.cs`.

Ported (clean re-implementation, not a copy) from Prosim2GSX's `Commands\CommandRegistry` +
the `StreamDeckIntegration` branch's `CommandController`/`GsxCommandOutcome` model. Deltas from
the predecessor: no WPF dispatcher marshalling (this app's stores are UI-agnostic), one generic
`POST /api/command/{name}` route instead of one controller action per command, and a stricter
loopback policy (below).

## Routes

| Route | Purpose |
|---|---|
| `GET /api/commands` | `{ "commands": ["checklists.advanceNext", ...] }` — registered names, sorted. |
| `POST /api/command/{name}` | Execute. Optional JSON body (per-command request DTO); an empty body means an empty request — per-command validation decides which fields were required. |

JSON is camelCase with string enums (`"outcome": "alreadySatisfied"`). Every command response
body is `{ "outcome": ..., "reason": ... }` (plus extra fields for richer results such as
`fms.syncInit`) — never a bare ack. Error responses (400/401/404) carry `{ "reason": ... }`.

Naming convention: dotted lowercase area + camelCase verb — `gsx.forceNextService`,
`minima.set`.

## Command inventory (this slice)

| Command | Body | Notes |
|---|---|---|
| `gsx.startDepartureServices` | — | Idempotent; `alreadySatisfied` once started. The start is recorded with its source — `web`, `voice`, `hail`, `command`, `api`, `streamdeck`, `auto`, `auto-turnaround` — on the decision and the `gsx-departure-started` session event (issue #169). HTTP callers may name themselves with an `X-Source` header (letters/digits/dashes); a Stream Deck User-Agent reads as `streamdeck`, anything else as `api`. |
| `gsx.forceNextService` | — | The INT/RAD "smart button": bypasses the next service's activation rule. |
| `gsx.requestGate` | `{"gate":"B12"}` | Arms an arrival gate request. |
| `gsx.cancelGate` | — | |
| `gsx.reloadSimbrief` | — | Picks GSX's own "SimBrief" gate-menu line so its VDGS / marshaller boards re-read the flight plan (2026-10-09, the Prosim2GSX `ReloadSimbrief` port). Keyword intent through the safe-fail menu pipeline — never an ordinal. Success = GSX patched `handlerData` or the menu closed/moved; a pick GSX acknowledged with no signal in 10 s is still `success` with "sent, unconfirmed" (the predecessor had no verify at all). `preconditionFailed` when GSX is not Ready, no OFP is loaded, the aircraft is not parked at the gate with engines off, no "SimBrief" line is on the menu (left for the user), or a reload is already running. The automatic once-per-OFP reload is `gsx.reloadSimbriefOnNewOfp` (off by default). |
| `gsx.requestRefuel` | — | Per-service calls (this row and the next ten) go through the `IGsxServiceControl` seam — the SAME serialized single-slot `service.trigger` path the departure automation uses, mirror-checked first, never a second writer and never raw menu ordinals. Outcomes: already requested/active/completed (or already called and awaiting GSX) → `alreadySatisfied`; GSX absent/not running → `unavailable`; not offered / not callable / slot busy with another service → `preconditionFailed` with the reason; GSX rejection → `failed`. |
| `gsx.confirmFuel` | — | Real-world SOP (2026-09-19): confirms the block fuel — the INIT page FUEL RAMP override, else the OFP block fuel, else `efb.plannedfuel` — and orders the truck on it. The confirmation is recorded FIRST (it releases the `gsx.refuelCall = "onFuelConfirmed"` departure hold even when the call itself is refused by the plan gate or a busy slot), then the request runs as `gsx.requestRefuel`. After a completed refuel it orders a **top-up** when the fuel on board is more than 25 kg short of the figure (the Refueling lifecycle cycle is re-armed so the refuel sync latches the new target and the crew upcall fires again); FOB already at the figure → `alreadySatisfied` "no top-up needed". A plain `gsx.requestRefuel` implies the confirmation and also takes the top-up path. |
| `gsx.requestCatering` | — | |
| `gsx.requestBoarding` | — | Before the departure sequence has started, this call (and `gsx.requestRefuel` / `gsx.confirmFuel`) first arms GSX's pax target from the current plan and marks the cycle started under the caller's source — the sequencer then runs the remaining steps (issue #169: a hail boarded the previous leg's stale GSX count). With no plan loaded, or no booked manifest for Boarding, it answers `preconditionFailed` "No flight plan loaded yet — load the OFP first". |
| `gsx.requestDeboarding` | — | Normally auto-called on stable-parked arrival (`gsx.autoCallDeboardOnArrival`); this is the manual path. |
| `gsx.requestJetway` | — | The operate trigger is a **toggle**: connected (Active/Completed) answers `alreadySatisfied`, never re-fires. `preconditionFailed` at jetway-less stands: GSX lists `OperateJetways` as not available, or — only when GSX gives no state for it — the jetway LVAR reads 2 (use `gsx.requestStairs`). Since 2026-12-09 GSX's service list decides before the LVAR: at EGLL 546R the LVAR read 2 at a stand whose jetway connected at once, and while ground preparation is still connecting jetway/stairs itself (single-writer rule; only during the Preflight/ColdAndDark prep window). |
| `gsx.retractJetway` | — | Triggers the toggle only when connected; otherwise `alreadySatisfied` ("nothing to retract"). `preconditionFailed` when GSX reports it cannot trigger (fall back to the gate menu). |
| `gsx.requestStairs` | — | Same toggle semantics as the jetway. |
| `gsx.retractStairs` | — | |
| `gsx.requestGpu` | — | Triggers GSX's `GPU` service (the visual truck). When GSX offers no GPU at the stand (service absent, `unavailable` or `bypassed`) the ProSim ground-power unit is connected instead and the reason says so (issue #170). ProSim-side ground power/chocks are otherwise placed by the ground-equipment automation independently of this. |
| `gsx.disconnectGpu` | — | Takes the ProSim ground power unit away (the same dataref the beacon-edge equipment removal writes). `preconditionFailed` while external power still feeds the buses — switch EXT PWR off first. GSX's GPU service is never re-triggered (issue #170). |
| `gsx.requestDeice` | — | Triggers the `DeIce` service when GSX offers it; fluid/concentration questions are answered per `gsx.autoDeIce`/`deIceFluidType`. While the de-icing policy's question stands (`gsx.deice.autoRequest = ask`), a call observed on the mirror counts as the captain's "yes". |
| `gsx.requestPushback` | — | **Handed to the beacon sequence, never triggered directly** (2026-11-14; before that it always answered `preconditionFailed`). Pushback is beacon-orchestrated (`GsxPushbackSequenceService`): departure services complete + beacon on + APU running → the steps that are switched on (doors, jetway, equipment, ATC clearance) on crew-realism delays → ready-for-push. The command latches "the pilot asked for the pushback" (`PushbackTickLatches`, cleared with the flight segment) and answers `success`; the sequence calls the GSX tug at ready-for-push even with `gsx.callPushbackOnBeacon` off. A request made early is kept until then — a direct trigger would race the sequence or push with the jetway attached. `alreadySatisfied` once the pushback is called; `preconditionFailed` only with the beacon sequence disabled (the reason points at the GSX menu). |
| `checklists.select` | `{"name":"Before Start"}` | Case-insensitive; unknown name → 400. |
| `checklists.check` | `{"index":0}` | Must be the active line; auto items refuse (409) — skip instead. |
| `checklists.skip` | `{"index":0}` | Auto items may be skipped. |
| `checklists.restart` | — | |
| `checklists.deselect` | — | |
| `checklists.advanceNext` | — | Checks the active line whatever its index — the one-button flow. |
| `loadsheet.generatePreliminary` | — | |
| `loadsheet.generateFinal` | — | Needs a prior prelim (failure reports it). |
| `loadsheet.resetCycle` | — | |
| `fms.syncInit` | — | Success payload adds `source`, `zfwTonnes`, `zfwCgPercent`, `blockTonnes`. |
| `flight.divert` | `{ "icao": "LIRN", "reason": "weather" }` | Issue #184. `icao` blank = the OFP alternate; `reason` weather / technical / medical / fuel / other (free words are classified). Unavailable while `flight.diversionEnabled` is off. |
| `flight.cancelDiversion` | — | Back to the planned destination. |
| `ofp.fetch` | — | Forced SimBrief re-fetch/re-import. |
| `efb.resetFlight` | — | The INIT page's **RESET FLIGHT (SOFT)**: restart the leg on the same OFP — INIT overrides cleared (OFP values restored), loadsheet cycle back to edition 1. Nothing else is written. `failed` names what ProSim refused. |
| `efb.unloadOfp` | — | The INIT page's **UNLOAD OFP (FULL)**: the OFP is unloaded from the ProSim EFB — exactly the SimBrief import's write set cleared (`efb.passengers.booked.string` all-false, `efb.passengerStatistics` zeros, `aircraft.refuel.fuelTarget` / `efb.plannedfuel` / `efb.plannedCargoKg` 0, `efb.simbriefPlanImported` false) plus both loadsheet slots blanked — then the OFP store is emptied and the turnaround path (`FlightCycleReset`) raised, so loadsheets, overrides, pushback choice, gate monitor, flight times and fuel confirmation reset and no GSX service is called until a new OFP arrives (an MCDU plan still loaded keeps the plan gate open, ADR-0006). `failed` names any refused dataref; the app-side part has still run. |
| `minima.set` | `{"kind":"da","altitudeFt":740}` | `kind`: `da`/`dh`/`mda` (or enum names). 0–20000 ft. With `briefing.minimaHeightCheckEnabled` on and the arrival runway known, a DA/MDA less than 200 ft or more than 1,500 ft above the runway is still stored and the result text ends "Check the value: 263 ft is 100 ft above the runway (elevation 163 ft)." |
| `minima.clear` | — | |
| `speech.speakTest` | `{"text":"Radio check"}` | ≤ 300 chars (routes into real, possibly paid, TTS). |
| `speech.pauseListening` | — | Pilot "ear off" latch: stops speech recognition (the FO still speaks) so the pilot can talk to a real person. Sits below every other listen input (window, PTT, mic borrow) in the recognition controller. Silent — no FO acknowledgement. Runtime state only: cleared by an app restart. `alreadySatisfied` when already paused. |
| `speech.resumeListening` | — | Clears the latch; `alreadySatisfied` when not paused. |
| `speech.toggleListening` | — | The one-key Stream Deck flow (Voice Pause action); the reason text names the NEW state. |
| `speech.resetListening` | — | "Reset voice" (2026-12-12, after the LGTS lock-out on rc.16): drops a mic borrow that never came back (`MicOwnership.ResetBorrow`), clears the pause latch, opens the window that should be open now (`UtteranceRouter.ReestablishWindow`: a borrowed listen's, else the checklist's, else the idle grammar) and reconciles the engine. Always `success` when the speech pillar runs - never `alreadySatisfied`; event `voice.reset {by, window, droppedBorrow, wasPaused}`. |
| `input.pressView` | `{"name":"wing"}` | vJoy relay (2026-10-24, `inputRelay` section, off by default): press-and-release the vJoy button a view row on Settings → Setup → vJoy relay maps to this name (case-insensitive), on THIS PC, so ChasePlane views bound to vJoy buttons can be changed from a second PC (the plugin's Camera View key → this command). The hold is `inputRelay.holdMs`. Unknown name → `preconditionFailed` listing the known names; `unavailable` while the relay is off or the Sim pillar absent; `preconditionFailed` with the cause when the driver/DLL is missing, the device does not exist or is owned by another program, or the button is beyond the device's count. A remote key never names a raw button number (the raw `input.vjoyPress` was removed 2026-10-25). Session event `input.vjoy`. |
| `cockpit.press` | `{"id":"oh_hyd_lmv_blue","long":false}` | Cockpit switches (2026-10-24, ADR-0015, `cockpitSwitches` rows on Settings → Cockpit Switches): one key press on the row's `system.switches.S_*` dataref over the ProSim SDK — Toggle writes the other of the first two catalogue values, Momentary runs the serialised press worker, Cycle steps to the next catalogue value (`long: true` → previous). The id refers to a configured row, never to a dataref; the write gate admits only configured, catalogued `S_*` names. `preconditionFailed` for an unknown id (lists the known ones) or an uncatalogued dataref; `unavailable` with the feature off, the ProSim pillar absent, or no live value yet; `failed` when the gate or the backend refused. Session event `cockpit.press`. |
| `cockpit.set` | `{"id":"oh_adirs_1","value":1}` | Writes a catalogue value of the row's switch (a knob position); a value outside the catalogue list → `preconditionFailed` naming the choices; already there → `alreadySatisfied`. |
| `day.discard` | — | Issue #239 (2026-11-14): discards the open duty day as **abandoned** — the Duty Day page's **Discard this day**. Not an end of duty: no debrief, the unfinished leg is not recorded, legs completed before are recorded in the logbook as that day, `daystate.json` is removed; the departure cycle and the restart memory are cleared as at an end of duty. Session event `day.abandoned` with `reason: "pilot"`. `alreadySatisfied` when no day is open; `unavailable` without the Speech pillar. |
| `mcdu.checkBox` | — | Issue #247 (2026-11-15): starts the FO's MCDU check (D-I-F-S-R-I-P-P), the same run as the voice phrase "check the box" and the card's button. Returns at once; the FO reports by voice and the result is on the card and in the session event `mcdu.boxCheck`. `alreadySatisfied` while a check runs; `unavailable` with `mcdu.enabled` off, without the MCDU display from ProSim, or without the Speech pillar. Turns pages only — see `docs/integrations/mcdu-check.md`. |

## Outcome → HTTP status

Mapping lives in `CommandOutcomeHttp` (Core, pure, unit-tested):

| Condition | Status |
|---|---|
| `success` / `alreadySatisfied` | 200 |
| `phaseMismatch` / `preconditionFailed` | 409 |
| `unavailable` (pillar not running, or registry not wired) | 503 |
| `failed` | 500 |
| `CommandValidationException` (bad/missing field, unknown checklist) | 400 |
| Unknown command name | 404 |
| Malformed JSON body | 400 |

## Gate & auth

Settings section `commandApi` (`CommandApiOptions`):

- `enabled` — **false by default**. This is a write surface (it actuates ground services,
  checklists, the MCDU), so it is strictly opt-in; while disabled every `/api/command*` route
  answers 404 as if it did not exist.
- `requireTokenOnLoopback` — **true by default**. Deliberate delta from `LanTokenMiddleware`
  (where loopback always passes so the local UI can never be locked out): any local process can
  reach loopback, and "any local process may actuate the aircraft" is not an acceptable default.

Credentials (all fixed-time compared; the token is the `webUi.accessToken` and is never
logged):

- `Authorization: Bearer <token>` header — the Stream Deck/scripting path, or
- the `prosimcompanion-token` cookie an onboarded browser session already carries.

Never a token in a query string on an API route — a URL ends up in client logs and histories.

Non-loopback requests additionally pass through `LanTokenMiddleware` first, unchanged.

## Voice control over the same commands

`GsxVoiceService` (`src/ProsimCompanion.Speech/Gsx/`, gated by `gsx.voiceControlEnabled`,
default true) maps exact-match phrases (trimmed, case-insensitive) onto this registry, so voice
inherits every guard above and never grows a second write path. The phrase→command table lives
in `GsxVoicePhrases` — one catalog shared with the hail dialogues below (ADR-0006):

| Phrase(s) | Command |
|---|---|
| "commence ground services", "start ground services" | `gsx.startDepartureServices`, or `gsx.forceNextService` when the sequence is already started (falls back to force-next on `alreadySatisfied` when the departure seam is absent). Also releases the `gsx.groundPrepActivation = voice` prep gate. |
| "call the next service", "next service" | `gsx.forceNextService` |
| "request boarding" | `gsx.requestBoarding` |
| "start boarding", "cabin crew start boarding" | `gsx.requestBoarding` + a purser "Boarding underway." ack (tag `cabin.boarding.ack`) only on success/alreadySatisfied |
| "request refueling", "call the fuel truck" | `gsx.requestRefuel` |
| "connect ground power", "connect the gpu", "connect the ground power unit", "request ground power", "connect external power" | `gsx.requestGpu` — crew ack "Copied — ground power coming up." (issue #170) |
| "disconnect ground power", "remove the gpu" | `gsx.disconnectGpu` — crew ack "Copied — ground power coming off." |
| "cockpit to ground", "flight deck to ground", "ground from cockpit", "ground, cockpit", "ground crew" | The ground hail (not a command): opens the request window. A request nothing maps to earns "Say again — I can do boarding, fuel, catering, ground power, pushback or de-icing." and one more window; everything a hail dispatches carries source `hail`. |
| "fuel confirmed", "fuel figure confirmed", "confirm fuel figure" | `gsx.confirmFuel` — the SOP confirmation of the block fuel; the FO answers "Fuel figure confirmed — refueling requested.", a hail answers "Copied — fuel truck on the way with the confirmed figure." |
| "request catering" | `gsx.requestCatering` |
| "request pushback" | `gsx.requestPushback` |
| "request de-icing" | `gsx.requestDeice` |

Each outcome is spoken briefly (arbiter priority Normal, tag `gsx.voice`): success speaks a
short confirmation ("Boarding requested."), everything else speaks the command's reason.

### Hail dialogues (ADR-0006, issue #51)

**"Cockpit to ground" is no longer a command** — it (and "flight deck to ground") hails the
ground crew: `CrewHailService` borrows the mic, the ground crew answers in its own voice
("Ground here — go ahead, captain", after the ACP INT receive latch like the purser's CAB
rule), then a narrow listening window (~8 s) accepts any phrase from the table above plus
cancel words. "Cockpit/flight deck to crew/cabin" does the same with the purser (boarding
phrases only). Successful hail requests are acknowledged by the hailed crew ("Copied — fuel
truck on the way"); refusals are relayed by the FO. Options: `groundCrew.*`,
`cabin.hailReplyText`; the ground voice is `voices.ground` with `accents.*` localization.

## `GET /api/status` — read-only state for live key faces

Mapped in `src/ProsimCompanion.App/Hosting/StatusApiEndpoints.cs`, mirroring the command API's
gate exactly: 404 while `commandApi.enabled` is off, then the same token-even-on-loopback auth.
Cheap and read-only — every value comes from an in-memory store/cached subscription, no sim
round-trips. camelCase JSON, string enums:

```json
{
  "phase": "preflight",
  "connections": { "prosim": true, "msfs": true, "gsx": true },
  "gsx": {
    "automationActive": true,
    "nextService": "Boarding",
    "services": [
      { "type": "Refueling", "state": "active", "detail": "3200/5400 kg" }
    ],
    "refuelPercent": 59.3,
    "paxBoarded": null,
    "paxTotal": 180
  },
  "checklist": { "name": "Before Start", "item": "Beacon", "index": 4, "count": 9 }
}
```

- `phase`: the camelCased `FlightPhase` (`"unknown"` when the engine is absent).
- `connections`: `ConnectionStatusStore` states (`true` = Connected) for ProSim, SimConnect
  (reported as `msfs`) and GSX.
- `gsx`: `null` when the GSX pillar is absent. `services` is the departure status board in
  configured order (`state`: `notAvailable` (waiting) | `callable` (held — `detail` carries the
  reason) | `requested` (called or accepted) | `active` | `completed` | `skipped`), falling
  back to the raw mirror service list before the automation publishes a board. `nextService` is
  the first row still waiting/held — what force-next would go for. `refuelPercent` is non-null
  only while a fuel transfer runs; `paxBoarded`/`paxTotal` come from GSX's boarding counters
  (null until the pax target is armed).
- `checklist`: the active visual checklist (`item` = active line's label, `""` once complete),
  `null` when none is selected or the pillar is absent.

## Stream Deck client (next slice)

The predecessor plugin lives in `C:\Users\johncarlo\git\Prosim2GSX`, branch
`StreamDeckIntegration`, folder `StreamDeckPlugin/` (`com.prosim2gsx.streamdeck.sdPlugin`) —
consult it for action design, runtime SVG key rendering, and the connection manager, but do not
copy code.

Pairing model to keep: Host/Port/Token entered in a key's Property Inspector, or parsed from
the onboarding URL/QR (`http://{host}:{port}/?token={token}` in this app); stored as Stream
Deck **global** settings so all keys share one connection; a rotated token surfaces as a
"re-pair" state (REST 401).

The intended client is a **Node-based Elgato plugin**, not Stream Deck's built-in "Website"
action: the built-in action can only fire tokenless GETs, while this API needs POSTs with an
`Authorization: Bearer` header (and live key faces need state reads). Until that plugin exists,
anything that can set a header works, e.g.:

```
curl -X POST http://localhost:5320/api/command/checklists.advanceNext ^
     -H "Authorization: Bearer <token>"
```
