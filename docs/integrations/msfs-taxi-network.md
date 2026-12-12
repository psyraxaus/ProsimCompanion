# MSFS taxi network (facility data)

The taxiways and runways of an airport, read from the simulator over SimConnect facility data
(2026-12-13). Source of the facts: the data spike of 2026-12-12 (`tools/TaxiProbe` on the local
branch `spike/taxi-data`) on MSFS 2024 "SunRise 12.2" (SimConnect 12.2) with EFHK, LGTS and EGLL.
Not tested: MSFS 2020, third-party sceneries.

## Code

| What | Where |
|---|---|
| Definitions and row structs | `src/ProsimCompanion.Sim/Facilities/TaxiFacilityRows.cs` |
| Requests, one per list | `src/ProsimCompanion.Sim/Facilities/TaxiFacilityService.cs` (+ `SimConnectService.RequestTaxiFacility`) |
| The network (pure) | `src/ProsimCompanion.Core/Airports/Taxi/AirportTaxiNetwork.cs` |
| Cache per ICAO, event | `src/ProsimCompanion.Core/Airports/Taxi/TaxiNetworkCatalog.cs` |
| When it loads | `src/ProsimCompanion.Core/Airports/Taxi/TaxiNetworkLoader.cs` |
| Test fixtures | `tests/ProsimCompanion.Core.Tests/Airports/Fixtures/taxi-{EFHK,LGTS,EGLL}.json` |

## When the simulator is asked

Only while a registered `ITaxiNetworkNeed` is true (an option that uses the network is on).
Then: the origin on the ground before departure, the destination from the top-of-descent call.
With no need, nothing is sent: the definitions too are registered with the first request, not at
connect. One airport is asked once per app run (cache); a miss is not kept.

## Definitions: one per list

`runways` (with PRIMARY_THRESHOLD / SECONDARY_THRESHOLD), `runwaysPlain` (the fallback when the
simulator refuses the nesting), `taxiPoints`, `taxiPaths`, `taxiNames`. A field name the
simulator refuses costs that one list for the session; the others load. Every definition opens
with the AIRPORT header of the parking definition (`LATITUDE, LONGITUDE, ALTITUDE,
N_TAXI_PARKINGS, N_JETWAYS`) because the managed wrapper maps one struct per facility data type.
Only fields that are on the MSFS 2020 and the MSFS 2024 "SimConnect_AddToFacilityDefinition"
page, and that the probe used.

Request and definition ids start at `0x5000_0000` (parkings: `0x4000_0000`).

## What the simulator showed (the SDK page does not say this)

- List items are **0-based**. `START` / `END` of a path are indexes into the TAXI_POINT list.
  `END` of a type 3 (PARKING) path is an index into the TAXI_PARKING list.
- `NAME_INDEX` is an index into TAXI_NAME. Index 0 is the empty name.
- **MSFS 2024 sceneries store taxiways as path type 4 (PATH), not type 1 (TAXI).** EFHK: 2394
  PATH, 1 TAXI. EGLL: 5453 PATH, 17 TAXI. LGTS: 581 TAXI, no PATH. Both types are taxiways.
- `RUNWAY_NUMBER` / `RUNWAY_DESIGNATOR` are good on type 2 (RUNWAY) paths only. Other types
  hold rubbish (EFHK PATH rows say "16" and "34"; an EGLL CLOSED row says 959447040).
- Type 5 (CLOSED) paths exist (EGLL: 36). They are skipped. A taxiway closed by NOTAM is not in
  the data.
- A hold-short point is TAXI_POINT type 5 (HOLD_SHORT_NO_DRAW) only: EFHK 36, LGTS 17, EGLL 44.
- `BIAS_X` is metres east and `BIAS_Z` metres north of the airport reference point (the rule of
  the parking reader).
- RUNWAY `LATITUDE` / `LONGITUDE` are the centre. The primary end is half a `LENGTH` behind the
  centre along `HEADING` (true). `LENGTH` includes the displaced thresholds.
- Threshold rows follow their runway row, primary first. Displaced: EFHK 04R 309 m, EFHK 22R
  60 m, EGLL 09R 308 m.

## Counts (the tests hold these)

| Airport | Runways | Taxi points | Taxi paths | Taxiway edges | Runway edges | Taxiway names | Hold-shorts |
|---|---|---|---|---|---|---|---|
| EFHK | 3 | 2284 | 2674 | 2395 | 43 | 69 | 36 |
| LGTS | 2 | 562 | 667 | 581 | 36 | 18 | 17 |
| EGLL | 2 | 5399 | 6043 | 5470 | 44 | 91 | 44 |

## Limits

- The scenery's names are what SayIntentions' ATC uses, with exceptions: SayIntentions said
  "PG" at EFHK on 2026-12-12 and the scenery has no taxiway of that name.
- Near a runway crossing the exit list can be incomplete (LGTS A4 is not joined to runway 16).

## Event

`taxi.network-loaded` `{icao, runways, points, paths, names, ms, refusedLists}` - once per
airport load. `paths` and `names` are the rows received (every path type; the empty name too).

## A taxi route on the network

SayIntentions writes the route ATC gives into `flight.json` as `current_flight.taxi_route` (text,
not documented by SayIntentions; see `sayintentions.md`) and `taxi_path` (points). The
SayIntentions service puts each change into `TaxiRouteStore` (Core) at the moment it records
`sayintentions.taxi-route`. A route with no points is "no route".

| What | Where |
|---|---|
| Text → parts | `TaxiRouteParser` (`RWYnn[LRC]` is a runway part, the rest are taxiway names) |
| Parts → path | `TaxiRouteTracer` (a port of `search()` in the spike's `analyze.mjs`) |
| Both ends of a runway, runways in an ATC line | `TaxiRunwayNames` |
| The current route, the check event | `TaxiRouteStore`, `TaxiRouteChecker` |

- The path is the cheapest one from the start (the first path point; on the runway being vacated
  when the route starts with a runway part on arrival) to the last path point that uses the named
  taxiways in order. Unnamed taxiway: 3 times its length. Runway: 5 times; 1.5 times when the
  route names that runway. A taxiway with another name: 25 times ("borrowed", reported).
- A runway part inside the route is a **crossing** when the path is on that runway for less than
  150 m, else a **backtrack**. The first part on arrival is the runway vacated; the last part on
  departure is the target ("holding point 34").
- **Both ends are one runway.** On 2026-12-12 SayIntentions wrote `RWY22L` and Helsinki Ground
  said "hold short of runway 04R". When the ATC line names an end of the same runway, the app
  says ATC's designator.
- The five real routes (LGTS and EFHK, 2026-12-11/12) trace within 5 % of SayIntentions' length.
  A short piece of another taxiway is normal where the scenery joins two named ones (LGTS: 59 m
  of C between D and A4; EFHK: 59 m of AG between VG and AC).

Event `taxi.route-check` `{route, found, missing, borrowed[{name, lengthM}], lengthM,
crossings[{runway, route, kind, onRunwayM, why}], target, vacated, holdShortPoints, source}` -
for each new route, **only when the airport's network is already loaded**. The checker never
asks the simulator.

## The First Officer's taxi lines

Option `speech.taxiRouteReadout` (off by default). `TaxiRouteReadoutService` (Speech/Taxi) says
the route at three moments; `TaxiRouteLine` composes the text; event `taxi.route-readout`
`{trigger, outcome, text, route, onNetwork, missing, atc, waitReason, waitedMs}`.

| Trigger | When | Text |
|---|---|---|
| `briefing` | The departure briefing, last sentence (`IBriefingEpilogue`: fixed text, never the language model) | "SayIntentions expects taxi via ... to holding point three four - Ground will confirm." |
| `clearance` | An ATC line with a taxi instruction and a route change within 15 s of each other; once; after the FO's read-back went out (`FoRadiosService.ReadbackTransmitted`) | What comes after the hold-short, a crossing ATC did not name, the length |
| `request` | "what's our taxi route", "say the taxi route", "taxi route" - the whole utterance | The whole route, or "No taxi route from SayIntentions yet." |

- The two lines the FO starts wait at `FoLineGate` (Speech/Arbiter): a running checklist, a
  dialogue with the microphone, the walkaround, COM1 busy. Takeoff roll, landing rollout and
  below 1,000 ft radio altitude: a request is dropped, the clearance line waits (60 s at most).
- While the option is on, `TaxiRouteReadoutNeed` makes `TaxiNetworkLoader` ask for the network.
  Without the network the lines still work: a runway inside the route is then a crossing.
- Not seen on the flight of 2026-12-12: a clearance where SayIntentions did not change the
  route. By the rule of the pair it gives no line.

## The runway notice

Option `speech.runwayChangeOffer` (off by default). Owner rule: the First Officer offers to
change the runway only when the FMS has not already been changed.

| In use against FMS | FMS against planned | What |
|---|---|---|
| same | any | nothing (one log line) |
| different | same | offer - in this version as advice: "..., you'll want to change it in the MCDU." |
| different | different | one statement: "Runway in use is three four, the FMS has two eight." |
| different | no planned runway | the statement (nobody can tell whether the FMS was changed) |
| FMS not readable, or no runway in use | | nothing |

- `RunwayChangeRule` (Core/Airports/Taxi) is the table. `RunwayChangeOfferService` (Speech/Taxi)
  looks at the end of the departure briefing, at a weather change, an ATC line, a route change
  and a phase change. Events `runway.change-offered`, `runway.change-result`.
- Runway in use, first available: "holding point runway X" of Ground's taxi clearance; the last
  runway part of SayIntentions' route (or `flight_plan_departing_runway`); the ATIS
  `active_runway` of the origin (`WeatherStore`).
- The FMS runway is `ProcedureSource.Resolve` **with provenance "fms" only** (ProSim's
  `aircraft.fms.flightPlanXml`, then the configured FMS dataref). The lower tiers of that
  source (flight.json, the manual setting) are not the FMS and are not used. The OFP is never
  read as the FMS.
- Arrival: one notice in Descent or Approach when the destination ATIS runway is not the FMS
  arrival runway and the FMS still has the OFP's planned landing runway. No MCDU write.

### The MCDU change is not built

What the repository knows (2026-12-13):

| Page | Known | From |
|---|---|---|
| F-PLN | Yes. Real capture; the cleaned title is "FROM ... <flight>", the origin with its runway is row 1 at LSK 1L when the page is at the top | `tests/.../Speech/Fixtures/mcdu-egll-lppt-2026-11-15.txt` |
| LAT REV | Partly. The title has "LAT REV"; LSK 1R opens ARRIVAL (at the destination) | `McduArrivalChanger` |
| Temporary plan | In code only, never captured: LSK 6R INSERT, LSK 6L ERASE | `McduArrivalChanger` |
| DEPARTURE | **No.** No title, no row layout, no LSK, no fixture | - |

`IDepartureRunwayChanger` (Speech/Taxi) is the seam; nothing is registered, so the offer is
always advice. To build it, capture the pages first (read only; the pilot presses the buttons):
ProSim running at the gate with a flight plan loaded. On MCDU 2 press F-PLN and scroll to the
top; LSK 1L (lateral revision at the origin); the DEPARTURE prompt; one runway row (the
temporary plan appears); the page after it; then ERASE. At each step read
`aircraft.mcdu2.display` from the ProSim gateway (`http://{prosimHost}:5000/graphql`) and save
the text as a fixture beside the F-PLN one.
