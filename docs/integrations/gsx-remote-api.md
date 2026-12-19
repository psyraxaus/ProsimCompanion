# GSX Couatl Remote API v2 — wire-protocol specification

Extracted 2026-08-01 from Prosim2GSX's flight-tested implementation (`GSX\RemoteApi\*`,
`docs\00-shared-context.md`, phase docs). This is the contract ProsimCompanion's clean-room
client is written against. Transport: **WebSocket, text frames, JSON, localhost only**; one
long-lived socket; state is push-only (snapshot + patches) after an explicit subscribe.
Protocol version **1** is the only supported version.

**Checked against GSX manual 4.1.2 (2026-12-05) on 2026-12-08** (manual audit; citations are
`GSX manual 4.1.2 p.NNN §N`, the Remote API guide is pp. 265–292). The first text came from the
July 2026 edition (4.0.9). Where the rig and the manual disagree, the rig observation stays and
the manual is named beside it.

## 1. Connection

**URL**: `ws://127.0.0.1:{port}` (no path). Port from `%APPDATA%\Virtuali\CouatlAddons.ini`,
section `[gsx]`, key `remote_server_port` (case-insensitive section/key, key only inside
`[gsx]`, `;`/`#` comments and inline comments stripped, last-wins duplicates). **Default 8744**
on any failure. Re-read the ini on **every** connection attempt (never cache — a stale cached
port silently degraded once; the key is deliberately not configurable in-app).

**Reconnect**: single background loop; on loss → state Disconnected, pending commands completed
with synthetic `not_connected`, wait, retry. The wait is a backoff (`GsxReconnectBackoff`, issue
#76): `gsx.reconnectIntervalMs` (5000) for the first retry, doubled per further failure up to
`gsx.reconnectMaxIntervalMs` (60000). After a restart GSX itself announced (engine event
`restarting`) the first retry waits about 2 s (manual p.269 §4 "a 2-second retry is reasonable";
p.290 §24: the listener is back within about a second). First consecutive failure logs Warning,
subsequent Debug only. Reset the protocol-mismatch latch per session. Accumulate WS frames until
`EndOfMessage` (messages span frames).

**Readiness is three states** (server listens while GSX itself boots):
`Disconnected` → `ConnectedGsxNotRunning` (socket open but `gsxRunning` false / missing required
capability / protocol ≠ 1) → `Ready`. Required capabilities for Ready: `gate` **and**
`handlerData` (case-insensitive). `handlerSet` is optional, feature-detected per call.

**Handshake**: the **server speaks first** with an unsolicited hello:
```json
{ "type": "hello", "protocol": 1, "gsxRunning": true,
  "capabilities": ["gate", "handlerData", "handlerSet"] }
```
The hello also carries `engine`, `sim` and `authRequired` (p.270 §6); `authRequired` is always
false on localhost (p.282 §12) and the client warns when it is true. Client then subscribes: `{ "type": "subscribe", "channels": ["state"] }` → server acks (result
without id — ignore) and sends a full `snapshot`. If the subscribe send fails, abort the socket
and reconnect clean (no re-subscribe path; a connected-but-unsubscribed client is silently
starved). A new hello on a live session = fresh session (clear restart latches).

## 2. Envelope

Every server frame carries `"v": 1` — guard like `hello.protocol` (≠1 → warn once, hold
non-Ready). Parse everything field-by-field and leniently: every field is optional; unknown
frame types/topics/codes are ignored or round-tripped, never thrown on.

**Commands (client → server)**:
```json
{ "type": "command", "id": "g-1", "verb": "gate.select", "args": { } }
```
`id` = unique client string echoed in the result (per-verb prefixed counter). **Omit `args`
entirely** for arg-less verbs (`menu.open`, `menu.close`) — not `{}`.

**Results**: `{ "v":1, "type":"result", "id":"g-1", "ok":true, "payload":{ "code":"ok", … } }`
or `"ok":false, "error":{ "code":"ambiguous", … }`. Correlate by id; result without string id is
unsolicited. Codes are strings. Client-side timeout ~10 s → synthetic `timeout`; other synthetic
codes: `not_connected`, `gsx_not_running`. (`bad_args` and `unknown_verb` are SERVER codes, p.282
§11 — the client never makes them; one of our own verbs answered with either is logged as a
Warning once per verb per GSX session.)

**Snapshot**: `{ "v":1, "type":"snapshot", "ts":…, "services":[…], "menu":{…}, … }` — the state
keys are **inline beside the envelope** (p.270-271 §8). A top-level `state` is an **integer**:
GSX's overall phase from the status page, with `stateText` (p.273 §8.6) — not a container. The
parser still accepts a `state` object (the predecessor's reading) and otherwise iterates the
top-level keys skipping `v`/`type`/`ts`/`id`/`state`.

**Patch** (coarse — whole top-level key replaced):
`{ "v":1, "type":"patch", "path":"/services", "value":[…] }`. Trim leading `/`;
`value: null`/absent **removes** the key. No deep patching exists.

**Events**: `{ "v":1, "type":"event", "topic":"engine", "gsxRunning":false, "restarting":true }`.
Only `engine` is consumed. `restarting:true` arrives **before** the socket drops — latch it to
suppress the reconnect warning and expect a new `startup.sid`.

## 3. Verbs

`state.get` **exists** (p.280 §10: a meta verb, replies ok and re-sends a full snapshot, works even
while GSX is not running) — this client does not send it: state arrives by push after the
subscribe.

### gate.select
`args: { "gate": 29, "revokeServices": false, "force": false }` — `gate` is any ONE identity of a
parking in `handlerData.airport.parkings`: `number` (an integer), `bglName`, `uiGateName` or
`uiName` (p.276 §8.14; details and the rig history in §6). Success is `ok: true` with payload
`{ code: "ok", status: "prepared", gate: {uiName, gate, number, bglName}, warnings: [] }`
(`warnings` e.g. `["too_small"]`; not read by this client). Everything else is `ok: false` with
`error.code` (p.277): `not_found`; `ambiguous` (with `error.candidates[]` of
`{uiName, gate, number, bglName}`); `already_parked` / `already_selected` (nothing to do — this
client treats both as assigned); `services_active` (retry with `revokeServices:true`);
`assigned_to_other` (retry with `force:true`; `error.gate` echoes the gate); `no_airport` (wait
for the airport) and `bad_args` (gate missing/empty). `no_airport` and `gsx_not_running` are not
failures here — stay armed. Prepares/assigns arrival gate only; it does not
move the aircraft.

### service.trigger
`args: { "service": "Refueling" }`. Canonical ids (exact casing, matched case-insensitively):
`Boarding`, `Deboarding`, `Refueling`, `Catering`, `Departure` (pushback request), `GPU`,
`DeIce`, `Water`, `Lavatory`, `Cleaning`, `OperateJetways`, `OperateStairs`. Response is a plain
ack — the real outcome is observed via the state mirror. Pre-flight before sending: Ready;
service present in mirror; skip if already requested/performing/completing/completed
(idempotent); require `canTrigger == true`. Jetway/stairs trigger is a **toggle**; retract via
trigger when `canTrigger`, else via the gate-menu `^operate jetway|stairs` intent.

**The jetway toggle can open a submenu (EGLL 545L, 2026-12-10).** At some stands
`service.trigger OperateJetways` does not toggle: GSX shows the menu `Operate Jetways` with one
entry per door (`Undock Door Front Left`, `Back`) and closes it after about 30 s when nobody
picks — the jetway then stays. The app picks the `Undock …` entries after its own removal
trigger and the `Dock …` entries after its own connect (`GsxJetwayMenuPicker`, 20 s window);
a submenu the pilot opened is left alone. Arrival at EFHK W46 needed no submenu.

**One trigger in flight at a time — confirm before the next.** GSX silently drops rapid-fire
triggers: five sent in the same instant left only the LAST one running while every ack came
back ok (round-7 smoke test, 2026-08-02 — only Cleaning ran of
Refueling/Catering/Water/Lavatory/Cleaning). A call counts as taken only when the mirror (or a
latched lifecycle edge — quick services can bounce straight back to `available`) shows the
service requested/active/completed; until then no further trigger goes out, and an unconfirmed
call times out (~10 s) and is re-sent. Concurrency is GSX's job, not the sender's: request one
at a time and GSX runs the accepted services side by side (legacy Prosim2GSX called at most one
service per 500 ms tick and verified `IsCalled` from state before advancing).

### menu.pick
`args: { "index": 2 }` — **0-based** into the mirrored `menu.entries`; always re-resolve against
the latest menu immediately before picking (TOCTOU). Refusal code `disabled` = greyed entry —
map to unavailable, **never retry**.

### menu.open / menu.close
No args (`menu.home` is the same verb as `menu.open`, p.280 §10). **Never use `menu.toggle`**: it
exists and the manual calls it the authoritative open/close for a toggle button (p.280, p.292
App. F), but toggling an already-shown menu closes it and races the re-raise (flight-verified)
— this client needs a plain open and deliberately does not send it. Skip `menu.open` when the target menu is already shown
with a matching title. `menu.close` explicitly dismisses answered question prompts (GSX doesn't
reliably do it) — no-op when `menuShown` is already false.

**`menu.open` can be acknowledged and show nothing (issue #141).** 2026-09-27 EKCH→EGLL: three
in-flight opens answered ok and `menuShown` stayed false for the whole wait, in a session where
the in-sim GSX panel had not been opened yet. Every open therefore goes through
`GsxMenuOpener`: `menu.open`, wait for the caller's effect, and when nothing came, write
`L:FSDT_GSX_MENU_OPEN = 1` (the toolbar's own request, the predecessor's only menu path — a
plain open, never a toggle) and wait again. First live pass (2026-10-05, LKPR, new MSFS
session): `menu.open` alone worked at the gate; the LVAR rung has not been exercised yet
(probe `gsx-parking-wake` reports which rung ran).

**GSX evaluates the parking only when its menu is requested (2026-10-05, LKPR, rc.17 wire
trace).** After a session loads GSX patches `/state` 3 ("Our airplane is taxing on ground")
and `/airport`, then nothing: no `/parking`, no `handlerData.gate`, for as long as nobody asks
for the menu (2 min 10 s on that flight). The pilot's toolbar click produced `/state` 5 ("Our
airplane is Parked") and `/parking` "Gate C 28" 0.7 s later, and the menu 3 s later. Same edge
on the arrival before it (menu shown 21:44:05.98Z, `/parking` "Gate C 29" 21:44:06.37Z). So
"the mirror names no parking" means *GSX has not looked*, not *GSX does not know the stand* —
the ground-prep hold asks for the menu itself (`GsxParkingWakeService`), closes the root
"Activate Services at …" menu it opened once the parking is named, and treats only what
survives that as a parking conflict: a menu that comes up while GSX still names no parking
(left for the pilot, never picked), or no menu on either rung (the FO asks for one toolbar
click). `/state` and `/stateText` stay unconsumed — the parking key is the signal.

### handler.set
`args: { "target": "gate", "name": "autoSelectOperator", "value": true }` — feature-detect via
the `handlerSet` capability. Used once per gate session (key = gate-context key + `|` +
`startup.sid`; re-arm on gate change or Couatl restart) so the operator popup never surfaces;
on absence/failure, the operator-picker menu intent answers instead.

## 4. State mirror

Top-level keys consumed:

- **`handlerData`**: `{ airport: { icao, parkings: [{uiName, uiGateName, bglName, number,
  terminal, type, lat|latitude, lon|longitude}] }, gate: {uiName, bglName, number},
  simbrief: {callsign, icao_airline, flight_number, originICAO, destinationICAO, passengers} }`
  — every field optional (blacklist-mirrored). `gate` present ⇒ gate context loaded; its
  `uiName ?? bglName ?? number` is the stable gate-context key (`HasHandlerGate` says whether
  the object itself is there — `handler.set` needs it).
  - **`handlerData.simbrief` — used since 2026-12-08: the GSX plan check.** It is the handler
    proxy's view of the SimBrief plan GSX itself has loaded (manual p.275-276 §8.13; field
    names as `getSimbrief()` documents them, p.210 — the callsign falls back to `icao_airline`
    + `flight_number`). The mirror keeps the six fields above as `Plan` (null when GSX reports
    none); Core `GsxPlanCheck.Compare` sets it against our OFP — origin and destination by
    ICAO, the flight by callsign or airline + flight number (our `FlightNumber` carries the
    airline prefix, GSX's is the bare number), passengers when both are known → `Match` /
    `Mismatch(fields)` / `Unknown`. The GSX status card shows the plan always and, with
    `gsx.warnOnPlanMismatch`, a warning with the reload button; event `gsx-plan-check` on a
    change only. Display only. Not the top-level `simBrief` summary (p.273 §8.6) and not the
    lowercase `simbrief` reload status (§8.4). **What GSX really sends here is unrecorded** —
    `tools/GsxProbe` captures it. The other `handlerData` members (`aircraft`, `handler`) are
    still not read.
- **`startup`**: `{ "sid": 1718700000123 }` — changed non-empty sid ⇒ engine restarted: invalidate
  airport/gate/menu caches, re-arm pending gate request. The sid is a **number** in the manual
  (GSX manual 4.1.2 p.275 §8.12); the client accepts a number or a string and compares it as text.
- **`services`** (array, keyed case-insensitively by `id`):
  `{ id, displayName, state, stateRaw, stateText, canTrigger, waiting, operator,
  progress: {current,total,unit}, progressText }`. **Control flow keys ONLY on the semantic
  `state` string**: `available`→Callable, `unavailable`→NotAvailable, `bypassed`→Bypassed,
  `requested`→Requested, `performing`/`completing`→Active, `completed`→Completed, else Unknown.
  `stateRaw`/`stateText`/`progressText` are diagnostics only.
  - **Return-to-available = completed**: quick services (Water/Lavatory/Cleaning; refuel-adjacent)
    go `performing` → `available` with no `completed` edge — treat `available` after
    was-active as completed, or "after all services" gating never fires. (Descendant of the
    LVAR quirk where `*_STATE` completes back at value 1.)
  - Reconcile tick: if mirror already reads completed (or available-after-active) but the model
    hasn't fired completion, re-fire (missed-edge catch-up).
  - **Jetway/Stairs state stays LVAR-authoritative** (mirror can read a docked jetway as
    `completed`): `IsConnected = Active && OPERATE*_STATE idle`, with the 30 s stale-Active
    grace for the GSX Pro v4 stuck-operation-LVAR defect.
- **`menu`**: `{ title, header, subtitle, layout, entries: [string], disabled: [bool] }` —
  entry index = pick index; parallel `disabled` array. "No menu" is an **empty `entries`** list with
  `menuShown` false (p.272 §8.2) — the key is not nulled; a null patch is still handled as "gone".
- **`menuShown`** (bool): **authoritative** open/closed flag. Quirk: after `menu.open` the
  cached `menu.title` stays stale for a beat while `menuShown` is false — always gate waits on
  `menuShown && title` (picking in that window is silently dropped and the parent reappears).
- **`message`**: `{ text, visible }` — on-screen GSX tooltip. Not mirror state (no `Updated`),
  but the text of a visible message goes out as `MessageSeen` since rc.20: it is the only
  sign of an abort.
  - **An abort is NOT reported as a state** (wire log ESSA 2026-12-18, GSX stuck with the
    vehicles never arriving, the pilot aborted both services in the GSX menu): `message`
    `{"text": "Catering aborted", "visible": true}` at 23:19:17.227, then `/services` with
    Catering `requested` (stateRaw 4) → `available` (stateRaw 1) at 23:19:17.293; the same for
    "Refueling aborted" (23:19:29.192 → .318). No `performing` (5), no `completed` (6). The
    message is cleared (`text` empty, `visible` false) 6 s later. A real run of the same
    refuelling 14 s later read 4 → 5 → 6 → 1. Before rc.20 the tracker's "called, requested,
    available again = completed" rule (made for Water) reported both aborts as Completed.
    Now: requested, never active, back to available within 15 s of "<id or display name>
    aborted" = lifecycle event `Aborted`, the cycle opens again and the sequencer waits for
    the crew's own call. The message is English; another wording falls back to the old rule.
    An abort of an ACTIVE service has not been seen on the wire and keeps the old rule.
  - **A second run** (Requested / Active after a completion that was seen settled) starts a
    new cycle and fires its edges again (toggles excluded). Before rc.20 only the Active
    edge of such a run could fire, and its completion was silent.

## 5. Menu intent framework

An intent = expected title prefix(es) + text/regex line matcher — **never a bare ordinal**.
Pipeline: preconditions (phase/state/Ready — Ready failure ⇒ leave-for-user, no fallback) →
navigation (recurse parent menus; `menu.open` only if not already shown with matching title;
poll ≤5 s for `menuShown && title StartsWith prefix`) → title check → resolve (regex over
entries; 0 matches → ItemNotAvailable, >1 → AmbiguousMatch — both no-pick) → TOCTOU re-resolve →
disabled guard → `menu.pick` → verify (poll ≤5 s, per-intent overridable — reposition submenu
can exceed 5 s; verify = title moved off/onto expected prefix, against the mirror) → on any
failure: **menu left open for the user, logged — never a wrong click**.

**A parent whose open lands on the child's page picks nothing (2026-10-05, issue #157).** When
the parent intent opens the menu and the shown title is already the child's, the child runs
directly. After our own `menu.open` the title must hold for 300 ms first — the cached title is
the previous menu's for a beat, and a stale title must never send the child's pick to another
menu. Evidence: in flight GSX's root page is itself "Select airport" (§6).

**Manual picks (issue #135, 2026-09-27)** ride the same pipeline: the web menu card sends
`IGsxMenuControl.PickAsync(index, expectedEntry)`, which becomes a positional intent
(`TitlePrefixes = [live title]`, `EntryIndex`) only after the live line at that index still
reads `expectedEntry` — a menu GSX re-raised under the pilot's click sends nothing. Verify is
"anything changed" (closed, submenu, or same title with other lines); an accepted pick with
an unchanged mirror is reported as sent-no-change, not as a failure. The card refuses while
the executor is driving the shown title (our own pick excluded via its in-flight latch), and
`menu.open` is sent only when `menuShown == false` (never a toggle). Decisions land as
`web menu pick|open|close`; session events as `gsx-menu-card`.

GSX-raised questions dispatch on the **rising edge of the menu title** (dispatch once per title
appearance; clear the edge when the menu hides), serialized off the WS receive thread. The
question/answer catalogue (title prefix → regex/choice) is in the Prosim2GSX report — port the
table verbatim when building the dispatcher; notable: de-icing fluid/concentration token match,
operator-preference matching (incl. the `[GSX choice]` token), pushback direction by text with
meta-line-guarded positional fallback.

**The pushback invariant**: *intents answer menus; LVARs decide when.* Timing gates (e.g.
engine-start confirm requires brakes set + both engines running +
`VEHICLE_PUSHBACK_STATE == 12`) live outside intents — an intent firing on appearance alone
would answer a menu raised for a different reason.

## 6. Gate selection — retry ladder + confirmation

**Contract (GSX Pro integration guide §8.14 + Handler Scripts Developer Guide `selectGate`,
read 2026-09-21).** `gate` is any ONE identity of a parking in `handlerData.airport.parkings`:
`number` (an integer), `bglName`, `uiGateName` or `uiName`. A string resolves the way the
in-game gate search does: exact BGL name (`"Gate A1"`, `"Parking2"`) → exact uiGateName →
exact full uiName (`"Terminal 1 | Gate A5"`) → **suffix on uiGateName** (`"A5"` finds
`"Gate A5"`). So the token as the pilot typed it (`"545R"`) is already enough — no name
mapping needed. `*`/`?` make it a wildcard search that always answers `ambiguous`. It assigns
and prepares only; it never moves the aircraft. **It refuses while the aircraft is parked
with services engaged, and after a user "Revoke parking services" until the user picks a gate
from the menu or leaves the airport** — the Python returns False, the same value as "no
match", so the refusal surfaces as `not_found`. Every send from 2026-08-09 to 2026-09-20 went
out on the ground, most of them at the stand; that, not the token shape, is why they failed.

**Timing is the design.** GSX loads the DESTINATION airport context only when the aircraft
reaches it on the ground (and asks "Select Position" the same second) — unless the airport is
picked from the in-flight **"Select airport"** menu first (the handler guide's
`onSelectGateInFlight` moment, when the request is processed immediately). Dispatch therefore
runs as (`GateDispatchPlanner`, pure):

- Ready ∧ destination known, loaded airport ≠ destination, phase Cruise/Descent/Approach →
  **pick the airport in flight**: GSX menu → entry `^select airport` → page titled
  `Select airport` → the row containing the destination ICAO (text match, never an
  ordinal; Prosim2GSX's row-2 fallback is deliberately not carried) → verify the mirror's
  loaded airport becomes the destination (≤20 s). Backoff 2 min between attempts, max 12
  (the destination joins GSX's nearby list only within range). A menu we opened is closed
  again on failure; after the gate.select on success.
  **SETTLED 2026-10-04 (EFHK→LKPR):** in flight the GSX ROOT page is itself titled
  `Select airport` and lists `LKPR Ruzyne at 592.70 nm [PLANNED]` — there is no
  `^select airport` entry to pick first. The root intent failed ItemNotAvailable three times
  (20:03:09Z, 21:08:23Z, 21:31:44Z) with the right page on screen; the executor now runs the
  row pick on that page directly (§5). The root intent stays for a GSX that shows a root menu.
- loaded airport == destination ∧ not parked → **send now** (in the air, or on the ground
  while still rolling when GSX loaded the airport itself after landing).
- loaded airport == destination ∧ parked (on ground, ≤1 kt, engines off) → **too late**:
  `gsx-gate-too-late` event + Failed "pick the gate in the GSX menu"; never sent.
- Re-evaluated on readiness, mirror `airport`/`handlerData` patches (the top-level
  `/airport` key is what live GSX 4 pushes — listening to handlerData alone missed it), FMS
  destination and phase changes; re-arm on `sid` change. **At most one auto-retry total.**

**Resolved first (2026-10-04, see `gsx-profiles.md`).** Before the typed token goes out, the
airport parking catalogue (GSX `.ini`/`.py` profile + the sim's facility data) resolves the
token by SCENERY IDENTITY — "W40" = GATE_W number 40 — and the ladder sends the **number as an
integer**, then GSX's own gate name, then its full name, then the default name, and only then
the typed text. That is the fix for the EFHK W40 refusals: the profile template prints GATE_W
40 as "Gate 40", so no display text ever contained the W. Event `gsx-gate-resolved` records the
identity, GSX name, confidence and the token list. With no catalogue answer the old ladder runs:

1. Plain: `{gate: "<as typed>", revokeServices:false, force:false}`
2. `not_found` → resend `gate` = the parking **number as an integer** when exactly one
   mirrored parking's uiGateName/uiName/bglName equals or ends with the token
   (`GsxGateResolver.NumberFallback`) — the one identity never tried before 2026-09-21.
3. `ambiguous` → pick unique candidate (exact normalized `uiName`/`gate` match, else unique
   normalized suffix match); resend `gate` = candidate's `bglName ?? uiName ?? gate`.
   Normalization = strip non-alphanumerics, uppercase.
4. `services_active` → resend with `revokeServices:true`
5. `assigned_to_other` → resend with `force:true`

`not_found` → fail with nearest-name suggestions from the parkings cache (exact → suffix →
contains, max 3). Success is only **provisional**: confirm via readback LVARs
`L:FSDT_GSX_SetGate_Name/Number/Suffix` within a **60 s window** (check immediately too —
re-assigning the same gate may already match). Name is the SDK parking enum (p.109): 0 = NONE,
1 = PARKING, 2..9 = N/NE/E/SE/S/SW/W/NW PARKING, 10 = GATE, 11 = DOCK, 12..37 = GATE_A..Z (the
manual prints "18 = GATE_H"; H is 19). `FormatReadback` reads GATE_A..Z as "{Letter}{Number}" and
the others as "{Name} {Number}" ("Gate 7", "Parking 546", "Dock 3"); Suffix follows the same enum
(12..37 append the letter, 0 = none); −1 on ANY of the three is GSX's "no gate selected yet"
default and Name 0 names nothing. `MatchReadback` confirms when the normalized readback equals
the requested token, or the request is a plain number equal to the readback's number, or the
request is the readback's number plus its suffix letter ("546R"), or GSX's own name from the
gate.select payload ends with the readback (2026-12-08; event `gsx-gate-confirmed` carries the
`rule`). Window expiry → "Assigned (unconfirmed)", never a failure; the log line then carries
the three raw values.

**SETTLED (2026-10-04, from the shipped manual + Couatl.log):** GSX's names for the stand are
exactly what the profile template prints; EFHK W40 = "Apron 1W (Gates W34-W48) | Gate 40",
EGLL 313 = "Terminal 3 | Gate  313" (two spaces). The spec is in the shipped
`GSX_manual_MSFS.pdf` ("Couatl Remote API v2 — Developer Guide", §8.14), not only online.
The 2026-10-04 flight also showed `NumberFallback` never fired — the mirror's
`handlerData.airport.parkings` was most likely empty/stale for the destination (§8.13: handlerData
is patched on aircraft swap / arriving at a gate / SimBrief reload — not promised on airport
load); the `gsx-gate-not-found` event's `parkings` count is the proof to read next flight.

**FIRST ACCEPTED TOKEN (2026-10-04 21:34:52Z, EFHK→LKPR, build 0.6.0-rc.15, ticket
t-20261004-2147):** `gate.select {"gate":29}` — the parking **number as an integer**, sent
**airborne** with LKPR loaded — answered `ok`/`prepared` with uiName `"Gate C 29"`. This is the
first `ok` in any recorded flight and it confirms both halves of the contract above: the
integer identity, and the not-parked timing. The SetGate_* readback did NOT match inside the
60 s window (status went to Assigned (unconfirmed) at 21:35:52Z) — why is not established;
read the SetGate LVAR frames in a wire trace before changing the readback map.

**SECOND ACCEPTED TOKEN (2026-10-10 07:09:09Z, EFHK→EGCC, build 0.7.0-rc.1, ticket
t-20261010-0726):** `gate.select {"gate":43}` — the parking **number as an integer** again, sent
**airborne** on the approach the moment the mirror reported EGCC loaded — answered `ok`/`prepared`
with uiName `"Gate 43"` (`{"code":"ok","status":"prepared","gate":{"uiName":"Gate 43","gate":"Gate
43","number":43,"bglName":"Gate 43"},"warnings":[]}`). The same flight's departure anchor sends
(`"Gate 46"`, `"Apron 1W (Gates W34-W48) | Gate 46"`, `"46"` — strings, parked) were all refused
`not_found`, as the rule above predicts. Two flights, two airports, same shape: the contract is
settled. **In-flight airport pick, same flight:** three attempts. #1 failed because the mirror
showed the opened menu with an EMPTY title for a beat while its rows were already the airport
list (the executor now waits the open timeout for a title before judging whose page it is). #2 and
#3 picked the `EGCC Manchester at … nm [PLANNED]` row and GSX answered at once with its own
**"Select Position at EGCC/Manchester"** page — yet the `airport` patch naming EGCC arrived only
7 minutes after #3, so both were logged `GsxNoResponse` after the 20 s wait. From this fix on that
page, naming the destination, counts as the pick having worked and the gate.select ladder runs
immediately; **whether GSX accepts the integer while still loading the airport is unproven** — a
`not_found` right after a Select-Position success means the ladder must wait for the patch.

**The in-flight list is PAGED and `no_airport` means "still loading" (2026-10-11, EGCC→EFHK,
issues #75/#174).** The "Select airport" page is `Moving Map`, the `[PLANNED]` airport (which
is whatever SimBrief plan GSX last read — the previous leg's EGCC when the reload of #174
failed), the nearest fields within ~13 nm, and `Next Page ▶`; EFHK was never on page 1
(00:30:11Z, 02:18:15Z, 02:39:41Z, three `ItemNotAvailable`). The pick now walks the pages
(`gsx.airportPickMenuPages`, default 4; `GsxMenuPaging` turns "Next Page" as a keyword
intent verified by "rows changed, title same") and, when the page offers a `Search…` row,
sends `menu.search {"text": "<ICAO>"}` first. The verb is documented (p.275 §8.11, p.288 §23.3,
p.281 §10): the top-level `search` key `{active, session}` says when GSX's "Search parking…" box is
open, and `menu.search` is a no-op when it is not. The manual describes the GATE list only; this
client does not read `search.active` yet and sends on the row text — unverified on the airport
list.
Only a walk that reached the list counts as an attempt: **3 walks per flight, 10 min apart**
(`GateDispatchPlanner.AirportWalkBackoff`); a try whose menu never appeared keeps the 2 min
pacing for the #141 toolbar case. On leg 1 the pick reported Success five times (22:32:30Z …
23:01:54Z) because GSX answered the row with its own "Select Position at EGCC/Manchester"
page, and every gate.select in between was refused
`{"code":"no_airport","message":"no airport loaded"}` — GSX had EGCC only at 23:07:23Z. So:
that page is still the pick having worked, a **`no_airport` answer is "armed, airport
pending"** (no failure, no attempt counted, one send per minute at most, the `/airport` patch
ends the wait) and a request already on that page picks nothing again.

**`ambiguous` with suffix variants (2026-10-11, EFHK, issue #156).** Pilot gate W36 → the
MKStudios `.py` names `GATE_W 36` ("Gate 36", Exact) but the scenery has only 36A and 36B:
`gate.select {"gate":36}` → `{"code":"ambiguous","message":"multiple parkings match '36'",
"candidates":[{"uiName":"Apron 1W (Gates W34-W48) | Gate 36A","gate":" Gate 36A","number":36,
"bglName":"Gate W 36A"},{… 36B …}]}` (02:45:03Z); "Gate 36", the full name, "Gate W36" and
"W36" were then all `not_found`, `gsx-gate-not-found` listed `nearest []`, and GSX anchored on
36B itself ("Change Facility [Apron 1W (Gates W34-W48)   Gate 36B with Safedock©]") while the
FO announced an unrecognised parking. Rules since: (a) when every candidate is the request's
number plus a trailing letter (`GsxGateResolver.SuffixVariants`) the ladder stops and decides
there — the pilot's/ATC's suffix wins ("36A"); else the one variant with a jetway/Safedock in
the catalogue (logged Likely); else the pilot is asked once (`GateChoiceStore`: OFP page and
Status card buttons, the FO's "W36 is 36 Alpha or 36 Bravo in this scenery — which?") and the
first variant goes out at TaxiIn without an answer (`gsx.askPilotOnAmbiguousGate`, off = first
variant at once); the resend is the candidate's `bglName`. Event `gsx-gate-suffix-choice`
{gate, candidates, decision pilotSuffix|jetway|asked|default|web|voice|"default at taxi-in",
chosen}. (b) `NearestNames` compares the NUMBER as a whole word, so " Gate 36A"/" Gate 36B"
surface for "W36". (c) A parking-change facility naming the request's number with another
suffix is **adopted** (`IGsxAssignedGateSource.TryAdoptFacility`, event `gsx-gate-adopted`,
log "GSX picked Gate 36B for our W36") — same number, different suffix = not a conflict. (d) A
stand the GSX profile names that the scenery does not list resolves **Likely** with the
scenery's variants as alternatives and the caveat on the OFP page ("known to the GSX profile
only — the scenery lists W36A, W36B"); a scenery stand the profile does not name stays Exact
(GSX reads the same facility data).

**The parking-change menu after an assignment is not a conflict (2026-10-05, issue #157).**
Right after the accepted gate.select GSX's menu is "Change parking or service" with
`Change Facility [Gate C 29]` (seen 21:36:29Z, still airborne) while the mirror's `parking`
stays empty until the aircraft is at the stand (GSX named Gate C 29 at 21:44:06Z and
deboarded). The question catalogue therefore compares the facility with the assigned gate
(`GsxGateResolver.FacilityNamesGate`: GSX's own name from the gate.select payload as whole
words, else the typed token) and publishes no parking conflict when they agree. A facility
that names another stand is still the #44 conflict.

**ARCHAEOLOGY (2026-09-21 review): the `gate` token contract was unproven then.** Every
`gate.select` in every recorded flight from 2026-08-09 to 2026-09-20 was refused `not_found`,
whatever shape was sent: `" Gate D27"`, `"D27"`, `"D5"` (EHAM); `"Stand 313"`, `"313"`,
`"Stand 546"`, `"Terminal 5B (531-548)|Stand 546"`, `"546"` (EGLL); `"Stand 829"` (LIRF);
`"Stand 835"`, `"Remote Stands 8XX/9XX | Stand 835"`, `"835"` (LIRF). Prosim2GSX never proved
it either (its Phase-1 doc marks the matched field UNVERIFIED). Until 0.4.0-rc.3 the client
logged only the result code and the wire trace was off on every flight, so the server's error
object was never seen. The client now logs `error`/`payload` for every refused command and the
payload of every `gate.select`; the next refusal is the evidence — read it before changing the
anchor ladder or the arrival resolver again. Turn `logging.wireTrace` on for that flight too.

Two "Select Position at <airport>" menus are NOT GSX asking where the aircraft is: the one our
own **Reposition Aircraft** pick opens (the executor is driving it — `GsxMenuIntentExecutor.
IsDriving`), and the one GSX raises on the landing roll when no arrival gate was pre-selected
(normal; a conflict only if still unanswered once parked with engines off).

The departure "gate anchor" (`gsx.anchorDepartureGate`, issue #44) sends gate.select right
after the reposition — i.e. while parked — and so can never succeed by the rule above. It is
kept only because the owner loads the sim at the gate and does not set a departure gate; it
fails soft and costs one refused command per session. Remove or retarget it, never "fix" its
token.

## 7. Locked decisions (carry verbatim)

1. Remote API is the only path — no menu-file walker, no handler script for control.
2. No v1 fallback: not Ready ⇒ leave for the user, logged.
3. Off-loop dispatch — the WS receive thread drives actions; no tick-loop command queue.
4. The mirror backs service state at the source; consumers keep the service-state model.
   (Exception: jetway/stairs stay LVAR-authoritative + 30 s grace.)
5. `detail`/`stateText`/`stateRaw` are diagnostics only — control flow keys on the semantic
   `state` string.
6. Safe-fail matching — text-resolved picks; a miss is ItemNotAvailable, never a wrong click.
7. `handler.set autoSelectOperator` once per gate session; operator intent as fallback.
9. External-control write LVARs unchanged (`SET_REMOTECONTROL`, `DISABLE_DOORS_MSG`) — both
   reset to 0 on Couatl restart/aircraft change, re-assert periodically. **As built (audit
   2026-12-08): only `DISABLE_DOORS_MSG` is written.** No ProsimCompanion code writes
   `L:FSDT_GSX_SET_REMOTECONTROL` (manual p.108-109: 1 disables the GSX menu for the user); the
   decision text is the predecessor's.

## 8. LVAR ↔ API boundary

**The API drives the answer; LVARs drive the timing.** Stays on LVARs: pushback fine-state
(`PUSHBACK_STATUS`, `VEHICLE_PUSHBACK_STATE` 8/11/12/13/14, `BYPASS_PIN`),
`FUELHOSE_CONNECTED`, pax/cargo counters, `DEICING_TYPE`, jetway/stairs
`OPERATE*_STATE`, `SetGate_*` readback, external-control writes, `COUATL_STARTED` liveness
(+ registry install path `HKCU\SOFTWARE\FSDreamTeam\root`). Everything else on the API.
`PUSHBACK_STATUS`, `VEHICLE_PUSHBACK_STATE`, `OPERATE*_STATE`, `JETWAY` / `STAIRS` and
`COUATL_STARTED` are **not in the manual** (predecessor and rig knowledge); `COUATL_STARTED` and the
registry path are not read by ProsimCompanion's code.

GSX Pro **4.0.0** is the hard-targeted version (renamed submenu "Additional Services";
no 3.9.x fallback). `gate.select` identity (settled empirically, 2026-09-05 EPWA flight):
it matches **GSX's own facility display name** — `{"gate":"Parking 14R"}` (the name from
GSX's menu) returned `ok`, while at a stand GSX did not recognize, every ProSim-derived
identity (`'Stand 311'`, `'Terminal 3 (301-365)|Stand 311'`, bare `'311'`) returned
`not_found` (2026-09-05 EGLL, issue #75). Prefer names GSX itself has shown (menu entries,
`Change Facility [...]`) over ProSim gate keys when anchoring.

**Available in GSX 4.1.2, not used by this client** (new since the July 2026 manual unless noted):

- `services[].detail.cargo` — per hold `{hold, unit, done, total, trip, trips, train}` (p.272 §8.1).
- `services[].progress.unit` is not always `pax`: `ULDs` or `bags` for a planned cargo load, since
  GSX 4.0.19 (p.272 §8.1, p.282 §13). The client reads no `progress` at all (pax counts come from
  the LVARs), so nothing mislabels a count.
- `handler.set` target `"handler"` (the aircraft handler's own plain attributes, e.g.
  `waterTruckSkew`) with the capability `handlerAttributes`, and `handlerData.handler` (p.276 §8.13,
  p.279 §8.15, p.270 §6). We write target `gate` only.
- The invoice (`receipt.html`) carries the cargo manifest per hold (p.273 §8.8).
- Older, also unused: `state.get`, `menu.home`, `prompt.answer`, `invoice.seen`, `settings.*`,
  `input.submit` / `input.cancel` (p.280-281 §10); of `command.run` only `RELOAD_SIMBRIEF` is sent
  (below), never `RESTART_COUATL` or the two CUSTOMIZE commands; the `prompt` key (text-input
  request `{kind, gen, title, description, default, maxLength}`, p.274 §8.10); the `search` key
  (p.275 §8.11); `startup.active` / `bars` and the `startup` event (p.275 §8.12, p.280 §9).

**`command.run` + the `simbrief` key (2026-12-08, `gsx.simbriefReloadViaCommand`, off by default).**
`command.run { "command": "RELOAD_SIMBRIEF" }` (p.280 §10; allowed ids in App. C p.291, anything else
→ `bad_args`) makes GSX re-read the SimBrief plan; the state key `simbrief` = `{ status: "loaded" |
"error", error, gen }` reports it, and `gen` goes up each time a reload completes (p.273 §8.4). The
mirror reads that key by its EXACT lowercase name: `simBrief` (camelCase) is another object, the
flight-plan summary (p.273 §8.7), and stays unconsumed. The reload service sends the command,
waits 10 s for a higher `gen`, and falls back to the menu walk for the rest of the GSX session
when GSX answers `unknown_verb` / `bad_args`. Unverified live.

**Client config defaults**: reconnect 5000 ms base, backing off to 60 000 ms (about 2 s once after
an announced restart), command timeout 10 000 ms, intent verify 5000 ms,
menu-open wait 5000 ms. All frames go through `IWireTrace` ("GsxRemoteApi" channel).
